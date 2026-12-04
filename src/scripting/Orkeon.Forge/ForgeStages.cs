using System.Text.Json.Serialization;
using Orkeon.Constants.Protocol;

namespace Orkeon.Forge;

/// <summary>The pending validation errors a repair must address, persisted with the session.</summary>
internal sealed record ForgeRepairState
{
    /// <summary>Validator output, verbatim — the repair prompt carries it untranslated.</summary>
    [JsonPropertyName("errors")]
    public IReadOnlyList<string> Errors { get; init; } = [];
}

/// <summary>
/// The interview (SPEC-ORKEON-FORGE §7.2): the assistant converses until it submits a brief
/// through <c>brief_submit</c>; the engine validates the submission against the schema and
/// never trusts the format. A closed user channel is an interruption, not an answer.
/// </summary>
internal sealed class BriefStage : IForgeStageRunner
{
    /// <summary>Schema-invalid submissions tolerated before the stage gives up.</summary>
    public const int MaxSubmissionAttempts = 3;

    /// <summary>Assistant turns tolerated in one stage run — the backstop against a chat loop.</summary>
    public const int MaxTurns = 24;

    private readonly IForgeAssistant _assistant;
    private readonly IForgeUserChannel _channel;
    private readonly string? _initialNeed;
    private readonly bool _autoConfirmFolders;
    private readonly Orkeon.Domain.Tools.Security.IPathValidator? _trialPathValidator;
    private readonly ForgeSystemOne _systemOne;

    /// <summary>
    /// Builds the stage; <paramref name="initialNeed"/> is the need typed on the command line,
    /// when any; <paramref name="autoConfirmFolders"/> takes the proposed folders as they are
    /// (<c>--auto</c>) instead of asking. <paramref name="trialPathValidator"/> is the path
    /// validator of the engine host, passed when this run tries the team in the same process
    /// (no <c>--dry</c>): a confirmed input folder bound to a directory it refuses is refused at
    /// the confirmation (GAP-27) — mounted for the trial, it would be refused on every read.
    /// <paramref name="systemOne"/> is the forge's own circuit (#435): on, it rates the brief's coverage of the
    /// request for the user; null asks nothing.
    /// </summary>
    public BriefStage(
        IForgeAssistant assistant,
        IForgeUserChannel channel,
        string? initialNeed = null,
        bool autoConfirmFolders = false,
        Orkeon.Domain.Tools.Security.IPathValidator? trialPathValidator = null,
        ForgeSystemOne? systemOne = null)
    {
        _systemOne = systemOne ?? ForgeSystemOne.None;
        _assistant = assistant ?? throw new ArgumentNullException(nameof(assistant));
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _initialNeed = initialNeed;
        _autoConfirmFolders = autoConfirmFolders;
        _trialPathValidator = trialPathValidator;
    }

    /// <inheritdoc />
    public ForgeState Stage => ForgeState.Brief;

    /// <inheritdoc />
    public async Task<ForgeStageOutcome> RunAsync(
        ForgeSession session, ForgeEventWriter events, CancellationToken cancellationToken)
    {
        // A resumed session that already interviewed does not re-interview — but a brief whose
        // folders were never confirmed (the run stopped at the question) asks that one again,
        // and so does one stopped while the user filled the folders kept inside the team.
        if (session.TryLoadArtifact<ForgeBrief>(ForgeSession.BriefFileName) is { } saved)
        {
            if (ForgeFolders.ListOf(session) is not { } list)
                await ConfirmFoldersAsync(session, events, saved, cancellationToken).ConfigureAwait(false);
            else if (!list.Filled)
                await ResumeFillAsync(session, events, saved, list, cancellationToken).ConfigureAwait(false);
            return new ForgeStageOutcome { Trigger = ForgeTrigger.BriefSubmitted };
        }

        var usage = default(ForgeUsageSnapshot);
        var submissionAttempts = 0;
        var userMessage = _initialNeed;
        IReadOnlyList<string>? errors = null;

        for (var turn = 0; turn < MaxTurns; turn++)
        {
            // Live, per model call, not at the stage boundary. The interview is ONE stage
            // of up to twenty-four turns, and one turn is several calls — the meter used to
            // stand at zero for the whole conversation and then jump. `charged` is what the
            // budget already holds; the engine charges this stage once, at the end.
            var charged = usage;
            var reply = await _assistant.NextAsync(
                new ForgeAssistantRequest { Phase = ForgeAssistantPhase.Brief, UserMessage = userMessage, Errors = errors },
                partial => ForgeCost.Emit(events, session.Document.Budget, charged.Plus(partial)),
                cancellationToken).ConfigureAwait(false);
            usage = usage.Plus(reply.Usage);

            if (reply.BriefJson is { } json)
            {
                var outcome = HandleSubmission(session, events, json, usage, lastTurn: turn == MaxTurns - 1, ref submissionAttempts, ref errors);
                if (outcome is not null)
                    return await SettleAsync(session, events, outcome, cancellationToken).ConfigureAwait(false);

                // The errors go back into the next turn, verbatim; no user round-trip needed.
                userMessage = null;
                continue;
            }

            if (reply.Message is { Length: > 0 } message)
            {
                userMessage = await AskUserAsync(events, message, cancellationToken).ConfigureAwait(false);
                errors = null;
                continue;
            }

            // Neither a message nor a submission: a broken turn.
            userMessage = null;
            errors = ["The turn produced neither a message nor a submission."];
            submissionAttempts++;
            if (submissionAttempts >= MaxSubmissionAttempts)
                return Abandon(usage, "The assistant produced empty turns.");
        }

        return Abandon(usage, $"The interview did not converge within {MaxTurns} turns.");
    }

    /// <summary>
    /// The stage's outcome once a submission settled it: an accepted brief goes through the
    /// folders step first — between the brief and the plan, the user confirms the
    /// folders the request named, or the defaults —; a failure is returned as it is.
    /// </summary>
    private async Task<ForgeStageOutcome> SettleAsync(
        ForgeSession session, ForgeEventWriter events, ForgeStageOutcome outcome, CancellationToken cancellationToken)
    {
        if (outcome.Trigger != ForgeTrigger.BriefSubmitted)
            return outcome;

        var brief = session.TryLoadArtifact<ForgeBrief>(ForgeSession.BriefFileName)!;

        // System One's reading of the brief (#435): for the user only, it never reopens the interview.
        var advice = await _systemOne.RateCoverageAsync(events, brief, RequestOf(session), session.Document.Budget, outcome.Usage, cancellationToken).ConfigureAwait(false);
        await ConfirmFoldersAsync(session, events, brief, cancellationToken).ConfigureAwait(false);
        return advice.TotalTokens > 0 ? outcome with { Usage = outcome.Usage.Plus(advice) } : outcome;
    }

    /// <summary>The need as the user stated it: the need typed on the command line, then every answer of the interview.</summary>
    private List<string> RequestOf(ForgeSession session)
    {
        var request = session.LoadTranscript()
            .Where(static turn => string.Equals(turn.Role, "user", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(turn.Text))
            .Select(static turn => turn.Text!)
            .ToList();
        if (_initialNeed is { Length: > 0 } need && (request.Count == 0 || !string.Equals(request[0], need, StringComparison.Ordinal)))
            request.Insert(0, need);
        return request;
    }

    /// <summary>
    /// One <c>brief_submit</c>: the accepted brief becomes the stage's outcome, an exhausted
    /// repair budget becomes a failure, and anything else returns <see langword="null"/> —
    /// the interview takes another turn carrying <paramref name="errors"/>. A refusal on the
    /// interview's <paramref name="lastTurn"/> is final like one at the cap: no turn is left to
    /// ask again, so its <c>error</c> event says so (#453).
    /// </summary>
    private static ForgeStageOutcome? HandleSubmission(
        ForgeSession session,
        ForgeEventWriter events,
        string json,
        ForgeUsageSnapshot usage,
        bool lastTurn,
        ref int submissionAttempts,
        ref IReadOnlyList<string>? errors)
    {
        if (ForgeBrief.TryParse(json, out var brief, out var briefErrors))
        {
            // Saved before the folders are confirmed, so a run stopped at that question resumes
            // there instead of re-interviewing; brief.ready waits for the confirmed list.
            session.SaveArtifact(ForgeSession.BriefFileName, brief!);
            session.Document.Title ??= Truncate(brief!.Goal!, 60);
            return new ForgeStageOutcome { Trigger = ForgeTrigger.BriefSubmitted, Usage = usage };
        }

        submissionAttempts++;
        var atCap = submissionAttempts >= MaxSubmissionAttempts;
        var final = atCap || lastTurn;
        events.Error(
            ForgeErrorCodes.BriefIncomplete,
            string.Join(" ", briefErrors),
            recoverable: !final,
            // At the cap, or on the last turn, the stage fails: the engine's own error and
            // session.finished follow (#453).
            terminal: final);

        if (atCap)
            return Abandon(usage, $"No schema-valid brief after {MaxSubmissionAttempts} submissions.");
        if (lastTurn)
            return Abandon(usage, $"The interview did not converge within {MaxTurns} turns.");

        errors = briefErrors;
        return null;
    }

    /// <summary>
    /// The folders step: proposes the brief's folders — or the defaults when the
    /// request named none — as <c>folders.proposed</c>, and waits for <c>folders.confirmed</c>.
    /// A list that breaks the rules, binds a directory that is not there, or — when this run
    /// tries the team in this process — binds an input to a directory the trial could not read
    /// (GAP-27), is a recoverable <c>FORGE-FOLDERS-INVALID</c> and the proposal is made again.
    /// The confirmed list is kept in <c>folders.json</c> (with the directories bound) and in the
    /// brief (without them — a physical path never reaches a prompt), then announced by
    /// <c>brief.ready</c>, whose <c>heldFolders</c> are the folders the session holds for the
    /// team — kept «inside the team», each created now under the session's <c>folders/</c> so
    /// the user can drop files in it before the trial. The proposal says whether it
    /// is the defaults (<c>defaults</c>): the request named no folder.
    /// </summary>
    private async Task ConfirmFoldersAsync(
        ForgeSession session, ForgeEventWriter events, ForgeBrief brief, CancellationToken cancellationToken)
    {
        var proposal = ForgeFolders.ProposalOf(brief);
        var defaults = ForgeFolders.IsDefaultProposal(brief);
        while (true)
        {
            events.Emit(ForgeEventKinds.FoldersProposed, new { folders = proposal, defaults });

            var answer = _autoConfirmFolders
                ? proposal
                : ForgeFolders.WithProposedExamples(
                    await _channel.ReadFoldersAsync(proposal, cancellationToken).ConfigureAwait(false)
                    ?? throw new OperationCanceledException("The user channel closed at the folders step."),
                    proposal);

            var errors = FolderErrors(session, answer);

            if (errors.Count > 0)
            {
                events.Error(ForgeErrorCodes.FoldersInvalid, string.Join(" ", errors), recoverable: true, terminal: false);
                continue;
            }

            var confirmed = brief with { Folders = [.. answer.Select(ForgeFolders.WithoutDirectory)] };
            session.SaveArtifact(ForgeSession.BriefFileName, confirmed);
            var held = ForgeFolders.Hold(session, answer);
            var list = new ForgeFolderList { Folders = answer, Filled = held.Count == 0 || _autoConfirmFolders };
            session.SaveArtifact(ForgeFolders.FileName, list);
            EmitBriefReady(events, confirmed, held);
            if (!list.Filled)
                await FillFoldersAsync(session, events, confirmed, list, held, cancellationToken).ConfigureAwait(false);
            return;
        }
    }

    /// <summary>The rule breaks of a confirmed folder list, then the bound directories that are missing or that the trial could not read.</summary>
    private List<string> FolderErrors(ForgeSession session, IReadOnlyList<ForgeFolder> answer)
    {
        var errors = new List<string>(ForgeFolders.Validate(answer));
        foreach (var folder in answer)
        {
            if (folder.Directory is not { Length: > 0 } directory || !Path.IsPathFullyQualified(directory))
                continue;

            if (session.Files.TryVirtual(directory) is null)
                errors.Add($"'{folder.Path}' is bound to a directory outside the folders the forge's host gave it.");
            else if (!session.Files.DirectoryExists(directory))
                errors.Add($"'{folder.Path}' is bound to a directory that does not exist.");
            else if (TrialCannotRead(folder, directory))
                errors.Add(OutsideTheTrialMessage(folder, session));
        }

        return errors;
    }

    private static void EmitBriefReady(ForgeEventWriter events, ForgeBrief brief, IReadOnlyList<ForgeFolder> held) =>
        events.Emit(ForgeEventKinds.BriefReady, new
        {
            brief,
            heldFolders = held.Select(f => new { path = f.Path, role = f.Role, dir = f.Directory }),
        });

    /// <summary>A session stopped at the fill step: the folders are announced again, and the wait resumes.</summary>
    private async Task ResumeFillAsync(
        ForgeSession session, ForgeEventWriter events, ForgeBrief brief, ForgeFolderList list, CancellationToken cancellationToken)
    {
        var held = ForgeFolders.Hold(session, list.Folders);
        if (held.Count == 0 || _autoConfirmFolders)
        {
            session.SaveArtifact(ForgeFolders.FileName, list with { Filled = true });
            return;
        }

        EmitBriefReady(events, brief, held);
        await FillFoldersAsync(session, events, brief, list, held, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The fill step: once <c>brief.ready</c> named folders kept inside the team,
    /// the engine waits for <c>folders.filled</c> — the user dropped files or sub-folders in
    /// them, or there is nothing to drop — and only then designs the team. What each folder
    /// holds then goes into the brief (<see cref="ForgeFolder.Contents"/>, names relative to the
    /// folder, never a physical path), so the plan is made for the files that are there — or,
    /// for a folder whose contents change (<see cref="ForgeFolder.Examples"/>), for files like them;
    /// <c>folders.filled</c> on the stream says how many entries each folder holds.
    /// </summary>
    private async Task FillFoldersAsync(
        ForgeSession session,
        ForgeEventWriter events,
        ForgeBrief brief,
        ForgeFolderList list,
        IReadOnlyList<ForgeFolder> held,
        CancellationToken cancellationToken)
    {
        if (!await _channel.ReadFolderFillAsync(held, cancellationToken).ConfigureAwait(false))
            throw new OperationCanceledException("The user channel closed at the fill step.");

        var contents = held.ToDictionary(
            folder => folder.Path!,
            folder => ForgeFolders.Inventory(folder.Directory!, session.Files),
            StringComparer.Ordinal);
        var surveys = held.Concat(list.Folders.Where(static f => f.Directory is { Length: > 0 }))
            .Where(static f => f.Path is not null)
            .DistinctBy(static f => f.Path, StringComparer.Ordinal)
            .ToDictionary(folder => folder.Path!, folder => ForgeFolders.Survey(folder.Directory!, session.Files), StringComparer.Ordinal);
        var filled = brief with
        {
            Folders = [.. (brief.Folders ?? []).Select(folder =>
            {
                var withContents = folder.Path is { } path && contents.TryGetValue(path, out var entries) && entries.Count > 0
                    ? folder with { Contents = entries }
                    : folder with { Contents = null };
                if (folder.Path is not { } surveyed || !surveys.TryGetValue(surveyed, out var survey))
                    return withContents with { Large = null, Existing = [] };
                return withContents with { Large = survey.Large.Count > 0 ? survey.Large : null, Existing = survey.Existing };
            })],
        };
        session.SaveArtifact(ForgeSession.BriefFileName, filled);
        session.SaveArtifact(ForgeFolders.FileName, list with { Filled = true });
        events.Emit(ForgeEventKinds.FoldersFilled, new
        {
            folders = held.Select(folder => new { path = folder.Path, entries = contents[folder.Path!].Count }),
        });
    }

    /// <summary>
    /// Whether this run's trial, held in this process, could not read <paramref name="directory"/>:
    /// an input folder is mounted from the directory bound behind it (an output always lands in
    /// the session), and the engine host's path validator — fixed when the host was built, before
    /// the folders were confirmed — refuses it. Never asked when the trial runs later, in a
    /// <c>forge resume</c> whose host mounts and allows the confirmed folders from its start.
    /// </summary>
    private bool TrialCannotRead(ForgeFolder folder, string directory) =>
        folder.IsInput
        && _trialPathValidator is { } validator
        && !validator.ValidatePath(directory).IsAllowed;

    /// <summary>
    /// The refusal of a folder this run's trial could not read, with the way that works (GAP-27).
    /// The directory is not repeated: a physical path never reaches the stream.
    /// </summary>
    private static string OutsideTheTrialMessage(ForgeFolder folder, ForgeSession session) =>
        $"'{folder.Path}' is bound to a directory this run cannot read during its trial: the trial runs in this "
        + "process, whose file tools allow only the directories they started with — the working directory, not a "
        + "folder confirmed since. Bind a directory under the working directory, or confirm these folders in a run "
        + $"that stops before its trial (orkeon forge resume {session.Document.Slug} --dry), then try the team with "
        + $"orkeon forge resume {session.Document.Slug}, which mounts and allows them from its start.";

    /// <summary>
    /// Shows the assistant's message and waits for the answer. A closed channel is an
    /// interruption, never an answer.
    /// </summary>
    private async Task<string> AskUserAsync(
        ForgeEventWriter events, string message, CancellationToken cancellationToken)
    {
        events.Emit(ForgeEventKinds.AssistantMessage, new { text = message });
        return await _channel.ReadUserMessageAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new OperationCanceledException("The user channel closed during the interview.");
    }

    /// <summary>The stage gives up: same failure code whatever exhausted the interview.</summary>
    private static ForgeStageOutcome Abandon(ForgeUsageSnapshot usage, string detail) => new()
    {
        Trigger = ForgeTrigger.Fail,
        Usage = usage,
        FailureCode = ForgeErrorCodes.BriefIncomplete,
        Detail = detail,
    };

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max].TrimEnd() + "…";
}

/// <summary>
/// The construction (SPEC-ORKEON-FORGE §7.3): from the brief — and any pending validation
/// errors — to a structurally valid blueprint, submitted through <c>blueprint_submit</c>.
/// Engine-initiated: no user round-trip happens here.
/// </summary>
internal sealed class BlueprintStage : IForgeStageRunner
{
    /// <summary>Schema-invalid submissions tolerated before the stage gives up.</summary>
    public const int MaxSubmissionAttempts = 3;

    private readonly IForgeAssistant _assistant;
    private readonly ForgeSystemOne _systemOne;

    /// <summary>
    /// Builds the stage over the assistant seam. <paramref name="systemOne"/> is the forge's own circuit (#435): on,
    /// it suggests a process to the assistant before its turns; null asks nothing.
    /// </summary>
    public BlueprintStage(IForgeAssistant assistant, ForgeSystemOne? systemOne = null)
    {
        _assistant = assistant ?? throw new ArgumentNullException(nameof(assistant));
        _systemOne = systemOne ?? ForgeSystemOne.None;
    }

    /// <inheritdoc />
    public ForgeState Stage => ForgeState.Blueprint;

    /// <inheritdoc />
    public async Task<ForgeStageOutcome> RunAsync(
        ForgeSession session, ForgeEventWriter events, CancellationToken cancellationToken)
    {
        var brief = session.TryLoadArtifact<ForgeBrief>(ForgeSession.BriefFileName);
        if (brief is null)
        {
            return new ForgeStageOutcome
            {
                Trigger = ForgeTrigger.Fail,
                FailureCode = ForgeErrorCodes.SessionCorrupt,
                Detail = $"'{ForgeSession.BriefFileName}' is missing: the session cannot build a blueprint without its brief.",
            };
        }

        var previous = session.TryLoadArtifact<ForgeBlueprint>(ForgeSession.BlueprintFileName);
        var errors = session.TryLoadArtifact<ForgeRepairState>(ForgeSession.RepairFileName)?.Errors;

        // System One's suggestion of a process (#435), asked once before the turns: the assistant reads it as a
        // suggestion, and its own crew.process stands.
        var (processHint, usage) = await _systemOne.SuggestProcessAsync(events, brief, session.Document.CrewDecision, session.Document.Budget, default, cancellationToken)
            .ConfigureAwait(false);
        for (var attempt = 1; attempt <= MaxSubmissionAttempts; attempt++)
        {
            // Same live meter as the interview: this phase has no user to answer, so its
            // one attempt is the longest silence of the whole cycle.
            var charged = usage;
            var reply = await _assistant.NextAsync(
                new ForgeAssistantRequest
                {
                    Phase = ForgeAssistantPhase.Blueprint,
                    Brief = brief,
                    PreviousBlueprint = previous,
                    Errors = errors,
                    ProcessHint = processHint,
                },
                partial => ForgeCost.Emit(events, session.Document.Budget, charged.Plus(partial)),
                cancellationToken).ConfigureAwait(false);
            usage = usage.Plus(reply.Usage);

            if (reply.BlueprintJson is { } json)
            {
                if (ForgeBlueprint.TryParse(json, out var blueprint, out var blueprintErrors, ForgeFolders.ExistingPaths(brief.Folders), session.Document.CrewDecision))
                {
                    session.SaveArtifact(ForgeSession.BlueprintFileName, blueprint);
                    events.Emit(ForgeEventKinds.BlueprintReady, new { blueprint, iteration = session.Document.Iteration });
                    return new ForgeStageOutcome { Trigger = ForgeTrigger.BlueprintSubmitted, Usage = usage };
                }

                events.Error(
                    ForgeErrorCodes.BlueprintInvalid,
                    string.Join(" ", blueprintErrors),
                    recoverable: attempt < MaxSubmissionAttempts,
                    // At the cap the stage fails: the engine's own error and session.finished follow (#453).
                    terminal: attempt >= MaxSubmissionAttempts);
                errors = blueprintErrors;
                continue;
            }

            // Narration is passed through, but it costs an attempt: this phase has no user
            // to answer, so a chatty assistant must still converge on a submission.
            if (reply.Message is { Length: > 0 } message)
                events.Emit(ForgeEventKinds.AssistantMessage, new { text = message });
            errors = ["This phase expects a blueprint_submit call, not conversation."];
        }

        return new ForgeStageOutcome
        {
            Trigger = ForgeTrigger.Fail,
            Usage = usage,
            FailureCode = ForgeErrorCodes.BlueprintInvalid,
            Detail = $"No schema-valid blueprint after {MaxSubmissionAttempts} submissions.",
        };
    }
}

/// <summary>
/// The deterministic render (SPEC-ORKEON-FORGE §8.1): blueprint → per-entity YAML under the
/// session's <c>crew/</c>. No LLM anywhere.
/// </summary>
internal sealed class RenderStage : IForgeStageRunner
{
    /// <inheritdoc />
    public ForgeState Stage => ForgeState.Render;

    /// <inheritdoc />
    public Task<ForgeStageOutcome> RunAsync(
        ForgeSession session, ForgeEventWriter events, CancellationToken cancellationToken)
    {
        var blueprint = session.TryLoadArtifact<ForgeBlueprint>(ForgeSession.BlueprintFileName);
        if (blueprint is null)
        {
            return Task.FromResult(new ForgeStageOutcome
            {
                Trigger = ForgeTrigger.Fail,
                FailureCode = ForgeErrorCodes.SessionCorrupt,
                Detail = $"'{ForgeSession.BlueprintFileName}' is missing: nothing to render.",
            });
        }

        // One blueprint, two deterministic renders (SPEC §3.2) — the session's format
        // picks which one; nothing about the cycle changes around it.
        var crewDecision = session.Document.CrewDecision;
        IReadOnlyList<string> written;
        try
        {
            written = ForgeSession.IsScriptFormat(session.Document.Format)
                ? ForgeScriptRenderer.Render(blueprint, session.Directory, crewDecision, session.Files)
                : ForgeYamlRenderer.Render(
                    ForgeBlueprintCompiler.Compile(blueprint, ForgeFolders.Of(session), crewDecision), session.Directory, session.Files);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // A plan saved before its mode's rules (a legacy session's): the engine refuses it, named.
            return Task.FromResult(new ForgeStageOutcome
            {
                Trigger = ForgeTrigger.Fail,
                FailureCode = ForgeErrorCodes.BlueprintInvalid,
                Detail = ex.Message,
            });
        }

        foreach (var path in written)
        {
            var bytes = session.Files.TryGetEntry(Path.Combine(session.Directory, path))?.SizeBytes ?? 0;
            events.Emit(ForgeEventKinds.FileWritten, new { path, bytes });
        }

        return Task.FromResult(new ForgeStageOutcome { Trigger = ForgeTrigger.Rendered });
    }
}

/// <summary>
/// The mechanical verdict (SPEC-ORKEON-FORGE §8.3-8.4): the shared validator plus the tool
/// check against the injected catalogue. Failure feeds the repair loop — two attempts, each
/// one evented, then the cycle surfaces the errors instead of burning budget silently.
/// </summary>
internal sealed class ValidateStage : IForgeStageRunner
{
    /// <summary>Repairs attempted before validation failure becomes final (SPEC §8.4).</summary>
    public const int MaxRepairAttempts = 2;

    private readonly IReadOnlyCollection<string> _knownTools;

    /// <summary>Builds the stage over the real tool catalogue, as <c>IToolRegistry</c> lists it.</summary>
    public ValidateStage(IReadOnlyCollection<string> knownTools) =>
        _knownTools = knownTools ?? throw new ArgumentNullException(nameof(knownTools));

    /// <inheritdoc />
    public ForgeState Stage => ForgeState.Validate;

    /// <inheritdoc />
    public Task<ForgeStageOutcome> RunAsync(
        ForgeSession session, ForgeEventWriter events, CancellationToken cancellationToken)
    {
        var blueprint = session.TryLoadArtifact<ForgeBlueprint>(ForgeSession.BlueprintFileName);
        if (blueprint is null)
        {
            return Task.FromResult(new ForgeStageOutcome
            {
                Trigger = ForgeTrigger.Fail,
                FailureCode = ForgeErrorCodes.SessionCorrupt,
                Detail = $"'{ForgeSession.BlueprintFileName}' is missing: nothing to validate.",
            });
        }

        var folders = ForgeFolders.Of(session);
        var compilation = ForgeBlueprintCompiler.Compile(blueprint, folders, session.Document.CrewDecision);
        var verdict = ForgeBlueprintCompiler.Validate(compilation, _knownTools, folders);
        var attempt = session.Document.RepairAttempts + 1;

        events.Emit(ForgeEventKinds.ValidationResult, new
        {
            ok = verdict.Errors.Count == 0,
            errors = verdict.Errors,
            warnings = verdict.Warnings,
            attempt,
        });

        if (verdict.Errors.Count == 0)
        {
            session.Document.RepairAttempts = 0;
            session.DeleteArtifact(ForgeSession.RepairFileName);
            return Task.FromResult(new ForgeStageOutcome { Trigger = ForgeTrigger.Validated });
        }

        session.Document.RepairAttempts = attempt;

        if (attempt > MaxRepairAttempts)
        {
            return Task.FromResult(new ForgeStageOutcome
            {
                Trigger = ForgeTrigger.Fail,
                FailureCode = ForgeErrorCodes.ValidationFailed,
                Detail = $"Still invalid after {MaxRepairAttempts} repairs: {string.Join(" ", verdict.Errors)}",
            });
        }

        session.SaveArtifact(ForgeSession.RepairFileName, new ForgeRepairState { Errors = verdict.Errors });
        events.Emit(ForgeEventKinds.RepairStarted, new { attempt, reason = "validation" });
        return Task.FromResult(new ForgeStageOutcome { Trigger = ForgeTrigger.RepairNeeded });
    }
}
