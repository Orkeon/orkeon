using Microsoft.Extensions.DependencyInjection;
using Orkeon.Application.Crew.Execution;
using Orkeon.Constants.Protocol;
using Orkeon.Domain.Tools;
using Orkeon.Domain.FileSystem;

namespace Orkeon.Forge;

public sealed partial class ForgeWorkshop
{
    /// <summary>
    /// Runs a design cycle (<c>orkeon forge</c>, <c>forge resume</c>): a new session from
    /// <see cref="ForgeComposeRequest.Need"/>, or the session <see cref="ForgeComposeRequest.ResumeSlug"/> names, through
    /// the interview, the composition, the trial and the verdict, the person answering over
    /// <see cref="ForgeConversation.User"/>. With <see cref="ForgeComposeRequest.Adopt"/> a resumed session's crew is taken
    /// as generated, without a trial: no engine host, no model.
    /// </summary>
    /// <param name="request">The cycle.</param>
    /// <param name="conversation">The events, the person's channel and the notices.</param>
    /// <param name="cancellationToken">Interrupts the cycle; the session is saved and resumable.</param>
    public async Task<ForgeOutcome> ComposeAsync(
        ForgeComposeRequest request, ForgeConversation conversation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(conversation);

        if (request.Format is { } requestedFormat && !IsKnownFormat(requestedFormat))
            return await RefuseAsync(conversation, $"unknown format '{requestedFormat}' — use yaml or script.").ConfigureAwait(false);

        if (request.CrewDecision is { } requestedMode && !ForgeCrewDecision.IsKnown(requestedMode))
        {
            return await RefuseAsync(
                conversation, $"unknown crew decision mode '{requestedMode}' — use none, optional or required.").ConfigureAwait(false);
        }

        // A workspace or a read folder the host's file system does not map: refused before any session is opened.
        if (OutsideOfCycle(request) is { } outside)
            return await RefuseOutsideAsync(conversation, outside).ConfigureAwait(false);

        // A cycle that is not an adoption talks with the person: without their channel it is refused before anything is
        // written (#532), not found missing once a session is opened and a host built.
        if (!request.Adopt && conversation.User is null)
        {
            return await RefuseAsync(
                conversation, "a design cycle needs the person's channel (ForgeConversation.User).").ConfigureAwait(false);
        }

        // Inside the guard: adoption writes the history and the session file, and a disk that refuses either must
        // come back as an exit code with a closed event stream — not as an exception that leaves a client waiting
        // forever for a session.finished that will never come.
        try
        {
            return request.Adopt
                ? await AdoptAsync(request, conversation).ConfigureAwait(false)
                : await RunCycleAsync(request, conversation, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            const string Message = "interrupted — the session is saved and resumable.";
            conversation.Notices?.Notice(Message);
            return Outcome(ForgeOutcome.ExitCancelled, Message);
        }
        catch (FileAccessDeniedException ex)
        {
            // A path the host's file system refuses on the way: a refusal, exit 1, never a crash.
            return RefuseDenied(conversation, ex.Message);
        }
        catch (ForgeEngineHostRefusedException ex)
        {
            // A setting the engine host refuses is a refusal like the others, exit 1 (GAP-35). The cycle answers the
            // refusal of its own host where it builds it (#475), with the error event and the session it knows; this
            // is the net under it: the sentence, exit 1.
            conversation.Notices?.Notice(ex.Message);
            return Outcome(ForgeOutcome.ExitRefused, ex.Message);
        }
        catch (Orkeon.Hosting.RunnerSettingsException ex)
        {
            // A settings refusal later than the host's build (a profile read from the built host) is a refusal too,
            // exit 1, as 1.5.0's net caught it anywhere in the cycle or the adoption (GAP-35, #533).
            conversation.Notices?.Notice(ex.Message);
            return Outcome(ForgeOutcome.ExitRefused, ex.Message);
        }
#pragma warning disable CA1031 // the library's boundary: anything unexpected becomes exit 2, like `orkeon run`
        catch (Exception ex)
        {
            var message = Explain(ex);
            conversation.Notices?.Notice(message);
            return Outcome(ForgeOutcome.ExitFailed, message);
        }
#pragma warning restore CA1031
    }

    /// <summary>The refusal of a cycle whose workspace or read folder lies outside the host's file system; null when both are mapped.</summary>
    private string? OutsideOfCycle(ForgeComposeRequest request)
    {
        if (OutsideWorkspace() is { } outside)
            return outside;
        if (request.ReadDirectory is { } read && _files.TryVirtual(read) is null)
            return $"--read names a folder outside the folders the forge's host gave it: '{read}'.";
        return null;
    }

    /// <summary>
    /// A cycle refused for a folder outside the host's file system (<c>FORGE-PATH-OUTSIDE</c>), exit 1: no session exists,
    /// so the stream carries the error and closes on «failed», as an unknown reference does; a terminal gets the notice.
    /// </summary>
    private Task<ForgeOutcome> RefuseOutsideAsync(ForgeConversation io, string error) =>
        Task.FromResult(RefuseOnStream(io, NewEvents(io), ForgeErrorCodes.PathOutside, error));

    /// <summary>
    /// An access the host's file system refused during the cycle (#529), exit 1: the notice, and on a stream the error
    /// and «failed», so a client learns why the cycle ended (<c>FORGE-PATH-OUTSIDE</c>, as before any session).
    /// </summary>
    // INTEGRATION (#529 point 3): a local stand-in, to fold into the workshop's "refusal -> error + session.finished"
    // helper of #532 once both land.
    private ForgeOutcome RefuseDenied(ForgeConversation io, string message)
    {
        io.Notices?.Notice(message);
        if (!io.IsTerminal)
        {
            var events = NewEvents(io);
            events.Error(ForgeErrorCodes.PathOutside, message, recoverable: false, terminal: true);
            events.SessionFinished("failed", ForgeOutcome.ExitRefused);
        }

        return Outcome(ForgeOutcome.ExitRefused, message);
    }

    private static async Task<ForgeOutcome> RefuseAsync(ForgeConversation io, string message, ForgeSession? session = null)
    {
        await NoticeAsync(io, message).ConfigureAwait(false);
        return Outcome(ForgeOutcome.ExitRefused, message, session);
    }

    private static bool IsKnownFormat(string format) =>
        string.Equals(format, ForgeSession.FormatYaml, StringComparison.OrdinalIgnoreCase) || ForgeSession.IsScriptFormat(format);

    /// <summary>
    /// The refusal of a <c>required</c> crew's trial with <paramref name="hostCircuit"/> off. A missing key has its own
    /// remedy, which the off reason already names (the variable to set): turning the circuit on would change nothing.
    /// </summary>
    internal static string UnavailableDecisionMessage(DecisionCircuit hostCircuit) =>
        $"The crew's decision mode is 'required' and {hostCircuit.OffReason}: "
        + (hostCircuit.Cause == DecisionCircuitCause.NoKey
            ? "give the decision provider its key before its trial."
            : "configure a decision model, or set Orkeon:Decision:Enabled=true, before its trial.");

    private async Task<ForgeOutcome> RunCycleAsync(ForgeComposeRequest request, ForgeConversation io, CancellationToken cancellationToken)
    {
        // A read folder that does not exist is a typo, and the cheapest refusal there is: before the session is even
        // opened, so a mistyped path leaves no stray session behind and no host boots to discover an absent mount base.
        var readRoot = request.ReadDirectory;
        if (readRoot is not null && !_files.DirectoryExists(readRoot))
            return await RefuseAsync(io, $"--read names no directory: '{readRoot}'.").ConfigureAwait(false);

        // A reference that names no use case is refused the same way, and just as early.
        var reference = LoadReference(request.Reference, out var unknownReference);
        if (unknownReference is not null)
            return await RefuseReferenceAsync(io, unknownReference).ConfigureAwait(false);

        // Open or create the session first: it is cheap, offline, and a resume must be able to say "no such
        // session" before any host boots.
        var resumed = request.ResumeSlug is not null;
        var (session, refusal) = await OpenSessionAsync(request, io, reference).ConfigureAwait(false);
        if (session is null)
            return refusal!;

        // A resume composes with the reference the session recorded (D-01): the request carries no other there.
        if (resumed)
            reference = await RecordedReferenceAsync(io, session).ConfigureAwait(false);

        var box = new ForgeSubmissionBox();
        var tally = new ForgeUsageTally();
        var observer = new ForgeRunObserver();

        // The sandbox's write surface: /output lands inside the session, snapshotted per run by the test stage.
        // Everything else the crew sees is read-only.
        session.Files.CreateDirectory(ForgeEngineServices.OutputDirectoryOf(session));

        var events = NewEvents(io);

        // The engine host: the host application's services, the read folder readable, the session writable, and the
        // forge's own services on top. A configuration it refuses (#475) is judged here, where the host is built: the
        // mount plan the build needs is the session's own, so the session is opened first, and a new one is deleted
        // with the refusal.
        IForgeEngineHost host;
        try
        {
            host = _options.EngineHosts.Create(new ForgeEngineHostRequest
            {
                Purpose = ForgeEngineHostPurpose.Cycle,
                MountPlan = ForgeEngineServices.BuildMountPlan(_workspace, readRoot, session),
                AddForgeServices = services => ForgeEngineServices.Add(services, box, tally, observer),
            });
        }
        catch (ForgeEngineHostRefusedException ex) when (ex.Reported)
        {
            // The host said why itself: the stream only closes (#532), and a new session that never started goes.
            if (!resumed)
                session.DeleteQuietly();
            if (!io.IsTerminal)
                events.SessionFinished(resumed ? StatusWord(session) : "failed", ForgeOutcome.ExitRefused);
            return Outcome(ForgeOutcome.ExitRefused, ex.Message, resumed ? session : null);
        }
        catch (ForgeEngineHostRefusedException ex)
        {
            return await RefuseSettingsAsync(io, session, resumed, ex.Message, ex.MountWarnings).ConfigureAwait(false);
        }

        using (host)
        {
            AnnounceWarnings(events, session, host.MountWarnings);
            return await RunOnHostAsync(request, io, session, resumed, reference, host, events, observer, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<ForgeOutcome> RunOnHostAsync(
        ForgeComposeRequest request, ForgeConversation io, ForgeSession session, bool resumed, ForgeReference? reference,
        IForgeEngineHost host, ForgeEventWriter events, ForgeRunObserver observer, CancellationToken cancellationToken)
    {
        // No model = no interview. Refuse with the remedy, before spending a turn — an echo fallback would make the
        // assistant babble its own prompts back at the user.
        if (!host.HasLanguageModel)
        {
            // The session is kept, new or resumed: it resumes once a model is configured. The stream says so and
            // closes on the status it keeps (#532).
            return RefuseOnStream(
                io, events, ForgeErrorCodes.LlmUnavailable,
                $"no LLM is configured ({ForgeErrorCodes.LlmUnavailable}) — run `orkeon init`, or pass --settings.",
                session, recoverable: true);
        }

        // The forge's own System One circuit (#435), resolved once for this operation and never stored: NoDecision
        // turns it off without touching the host, so the trial below keeps hostCircuit whatever the switch says.
        // Resolved first, since session.started names it, even on the refusal below.
        var systemOne = ForgeSystemOne.Resolve(request.NoDecision, host.Services);
        events.SystemOne = systemOne;

        // A required crew cannot be tried without System One (#431): refused before the interview, while a dry run,
        // which stops before the trial, is only warned. A new session refused is deleted, so no session that never
        // started is left to list or resume; a refused resume keeps its session.
        var hostCircuit = DecisionCircuit.Of(host.Services);
        if (await RefuseUnavailableDecisionAsync(io, events, session, hostCircuit, request, resumed).ConfigureAwait(false) is { } refused)
        {
            if (!resumed)
            {
                host.Dispose();
                session.DeleteQuietly();
            }

            return refused;
        }

        // The sandbox catalogue, built once: what the blueprint prompt shows is exactly what the validation enforces
        // (SPEC §9.1) — one list, two consumers.
        var crewTools = ForgeSandbox.SelectCrewTools(host.Services.GetServices<IBaseTool>(), session.Document.CrewDecision, hostCircuit);
        var knownTools = crewTools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);

        var packPath = ForgePack.Ensure(session.Directory, request.PackDirectory, session.Files);
        // The interview's scoped ports (act's prune, #461) come from one scope of the session's life, left before the host.
        using var assistantScope = host.Services.CreateScope();
        var assistant = new ForgeCrewAssistant(
            host.Services, session, packPath, reference: reference, language: request.Language, crewTools: crewTools,
            scopeServices: assistantScope.ServiceProvider);

        observer.Attach(events, withCalls: !io.IsTerminal);
        // Checked at the top of ComposeAsync (#532).
        var channel = io.User!;

        // The dry-pause edit (v3 W-10): amending the proposed agents while the engine is off is a resume that carries
        // the blueprint over the channel, validated in full, then a deterministic re-render.
        if (request.Edit
            && await ApplyEditedBlueprintAsync(io, session, channel, events, knownTools, cancellationToken).ConfigureAwait(false) is { } editRefusal)
        {
            return editRefusal;
        }

        // The amendment announced the session itself, before the exchange.
        var announce = !request.Edit;

        var engine = new ForgeEngine(
            session,
            events,
            [
                BriefStageOf(assistant, channel, request, resumed, host, systemOne),
                new BlueprintStage(assistant, systemOne),
                new RenderStage(),
                new ValidateStage(knownTools),
                new TestStage(new ForgeCrewTestBench(host.Services, workspace: _workspace, readRoot: request.ReadDirectory,
                    mailAuthor: new ForgeTrialMailAuthor(host.Services.GetService<Orkeon.Domain.SharedKernel.ILlmProvider>())),
                    observer, hostCircuit, systemOne),
                new DiagnoseStage(new LlmForgeJudge(host.Services.GetService<Orkeon.Domain.SharedKernel.ILlmProvider>()), systemOne),
                // A resume that lands AT the arbitration (a reopen, or an interruption there) re-announces the stored
                // verdict before asking again.
                new VerdictStage(request.Auto, channel, knownTools,
                    recallVerdict: resumed && session.State == ForgeState.Verdict),
            ],
            _clock);

        var result = await engine
            .RunAsync(resumed, stopBefore: request.Dry ? ForgeState.Test : null, announce: announce, cancellationToken)
            .ConfigureAwait(false);

        await AnnounceDryPauseAsync(io, session, request, result).ConfigureAwait(false);
        return Outcome(
            result.ExitCode,
            result.ExitCode == ForgeOutcome.ExitSuccess ? null : session.Document.Error,
            session,
            result.Outcome == ForgeEngineOutcome.Paused ? "paused" : StatusWord(session));
    }

    /// <summary>
    /// <c>FORGE-DECISION-UNAVAILABLE</c> (#431): a <c>required</c> crew's trial with the host's decision circuit off is
    /// refused — as a notice, and as an event when a host reads the stream — exit 1; a dry run, which stops before the
    /// trial, only warns. Null when the cycle may go on. Both come after <c>session.started</c>; a refusal closes the
    /// stream with <c>session.finished</c> — on the status the session keeps when resumed, <c>failed</c> for a new one,
    /// which the caller deletes.
    /// </summary>
    private static async Task<ForgeOutcome?> RefuseUnavailableDecisionAsync(
        ForgeConversation io, ForgeEventWriter events, ForgeSession session, DecisionCircuit hostCircuit, ForgeComposeRequest request,
        bool resumed)
    {
        if (session.Document.CrewDecision != ForgeCrewDecision.Required || hostCircuit.Enabled)
            return null;

        var cause = ForgeCrewDecision.CauseName(hostCircuit);
        var message = UnavailableDecisionMessage(hostCircuit);
        if (request.Dry)
        {
            events.WarningAfterStart(ForgeCrewDecision.UnavailableCode, message);
            return null;
        }

        events.SessionStarted(session, resumed);
        if (!io.IsTerminal)
            events.ErrorWithCause(ForgeCrewDecision.UnavailableCode, message, recoverable: false, terminal: true, cause, hostCircuit.Detail);
        events.SessionFinished(resumed ? StatusWord(session) : "failed", ForgeOutcome.ExitRefused);
        await NoticeAsync(io, $"{message} ({ForgeCrewDecision.UnavailableCode})").ConfigureAwait(false);
        // A new session is deleted by the caller: the outcome names none (#532).
        return Outcome(ForgeOutcome.ExitRefused, message, resumed ? session : null);
    }

    private static void AnnounceWarnings(ForgeEventWriter events, ForgeSession session, IEnumerable<string> mountWarnings)
    {
        foreach (var warning in mountWarnings)
            events.Warning(ForgeErrorCodes.MountAmbiguous, warning);
        // Said right after session.started, as a reopen says it.
        if (session.CrewDecisionDerived)
            events.WarningAfterStart(ForgeCrewDecision.DerivedWarning, DerivedCrewDecisionMessage(session));
    }

    /// <summary>
    /// A cycle whose configuration the engine host refuses (#475): <c>FORGE-SETTINGS-REFUSED</c>, exit 1. Streamed as
    /// an unknown reference is: the <c>error</c> — the host's sentence as its message — then <c>session.finished</c>;
    /// on a terminal the one notice. No <c>session.started</c> precedes: it names the circuits of a host that was never
    /// built. A new session never started and is deleted (<c>recoverable: false</c>, closed on «failed»); a resumed one
    /// is left as it was and is resumable once the configuration is fixed.
    /// </summary>
    private async Task<ForgeOutcome> RefuseSettingsAsync(
        ForgeConversation io, ForgeSession session, bool resumed, string refusal, IReadOnlyList<string> mountWarnings)
    {
        if (!resumed)
            session.DeleteQuietly();

        // What the host withdrew while it placed the mounts is said first, as a host it built would have said it.
        var events = NewEvents(io);
        foreach (var warning in mountWarnings)
            events.Warning(ForgeErrorCodes.MountAmbiguous, warning);

        if (io.IsTerminal)
            return await RefuseAsync(io, refusal).ConfigureAwait(false);

        events.Error(ForgeErrorCodes.SettingsRefused, refusal, recoverable: resumed, terminal: true);
        events.SessionFinished(resumed ? StatusWord(session) : "failed", ForgeOutcome.ExitRefused);
        return Outcome(ForgeOutcome.ExitRefused, refusal, resumed ? session : null);
    }

    /// <summary>
    /// The interview stage. A run that does not stop before its trial holds that trial in this operation: a folder it
    /// confirms must be one the host's path validator — fixed at the host's build — lets the trial read (GAP-27). A dry
    /// run leaves the trial to a resume, which mounts and allows the confirmed folders when its own host is built.
    /// </summary>
    private static BriefStage BriefStageOf(
        ForgeCrewAssistant assistant, IForgeUserChannel channel, ForgeComposeRequest request, bool resumed,
        IForgeEngineHost host, ForgeSystemOne systemOne)
    {
        var trialPathValidator = request.Dry
            ? null
            : host.Services.GetRequiredService<Orkeon.Domain.Tools.Security.IPathValidator>();
        return new BriefStage(
            assistant, channel, resumed ? null : request.Need,
            autoConfirmFolders: request.Auto, trialPathValidator: trialPathValidator, systemOne: systemOne);
    }

    /// <summary>
    /// An unknown reference: the catalogue's own typed error, <c>USECASES-UNKNOWN-ID</c>. No session exists, so the
    /// stream carries the error and closes on «failed», like a reopen that could produce none; a terminal gets the notice.
    /// </summary>
    private Task<ForgeOutcome> RefuseReferenceAsync(ForgeConversation io, string error) =>
        Task.FromResult(RefuseOnStream(io, NewEvents(io), UseCases.UnknownUseCase.Code, error));

    /// <summary>
    /// The reference a resumed session composes with: the one it recorded (D-01). A use case this build no longer
    /// carries is said and composed without — the session still resumes, and keeps its provenance as recorded.
    /// </summary>
    private static async Task<ForgeReference?> RecordedReferenceAsync(ForgeConversation io, ForgeSession session)
    {
        if (session.Document.Reference is not { } recorded)
            return null;

        var reference = ForgeReference.Recorded(recorded);
        if (reference is null)
        {
            await NoticeAsync(io,
                $"the use case '{recorded.Id}' this session was composed from is no longer in the"
                + " catalogue — the team is composed without it.")
                .ConfigureAwait(false);
        }

        return reference;
    }

    /// <summary>
    /// Opens the session the request resumes, or creates a new one — composed from <paramref name="reference"/>, when
    /// there is one. A refusal is said and comes back as a null session with its outcome.
    /// </summary>
    private async Task<(ForgeSession? Session, ForgeOutcome? Refusal)> OpenSessionAsync(
        ForgeComposeRequest request, ForgeConversation io, ForgeReference? reference)
    {
        if (request.ResumeSlug is not { } slug)
            return (await CreateSessionAsync(request, io, reference).ConfigureAwait(false), null);

        if (!ForgeSession.TryLoadBySlug(_workspace, slug, out var loaded, out var loadError, _files))
            return (null, await RefuseAsync(io, loadError!).ConfigureAwait(false));

        var session = loaded!;
        if (session.Status is ForgeSessionStatus.Failed)
            return (null, await RefuseAsync(io, $"session '{slug}' is {session.Document.Status} and cannot be resumed.", session).ConfigureAwait(false));

        // The crew's decision mode is a fact of its plan, as its format is (#431): a resume cannot change it, and is
        // refused before anything is saved, so a session older than the option keeps no mode it was refused with.
        if (await RefuseCrewDecisionChangeAsync(io, session, request).ConfigureAwait(false) is { } decisionRefusal)
            return (null, decisionRefusal);

        // The reopen (W-09): anything that reached a verdict re-enters at the arbitration — modify / re-try /
        // re-adopt. No-op on an ordinary resume.
        session.TryReopen(_clock.GetUtcNow());

        // The session's format is a fact of its artifacts: resuming cannot change it.
        if (request.Format is { } requestedFormat
            && !string.Equals(requestedFormat, session.Document.Format, StringComparison.OrdinalIgnoreCase))
        {
            return (null, await RefuseAsync(io,
                $"session '{slug}' was created with --format {session.Document.Format}"
                + " — the format of a session cannot change on resume.", session).ConfigureAwait(false));
        }

        // A session older than the crew decision mode gets the mode its plan implies, now recorded.
        session.EnsureCrewDecision(_clock.GetUtcNow());

        if (ForgeSession.IsScriptFormat(session.Document.Format) && !_options.EngineHosts.IsScriptToolchainAvailable())
        {
            return (null, await RefuseAsync(io,
                $"session '{slug}' renders a script crew and esbuild was not found"
                + " (FORGE-ESBUILD-MISSING) — install the toolchain (see `orkeon doctor`) and resume again.", session).ConfigureAwait(false));
        }

        RaiseBudget(session, request);
        return (session, null);
    }

    /// <summary>
    /// The refusal of a crew decision mode other than the session's (#431) — recorded, or implied by the plan of a
    /// session older than the mode — with nothing saved; null when the request names none or the same. Plain resume
    /// and adoption alike.
    /// </summary>
    private static async Task<ForgeOutcome?> RefuseCrewDecisionChangeAsync(ForgeConversation io, ForgeSession session, ForgeComposeRequest request)
    {
        if (request.CrewDecision is not { } requestedMode)
            return null;

        var mode = session.CrewDecisionOrDerived();
        if (ForgeCrewDecision.Normalize(requestedMode) == mode)
            return null;

        return await RefuseAsync(io,
            $"session '{session.Document.Slug}' was created with --crew-decision {mode}"
            + " — the decision mode of a session cannot change on resume.", session).ConfigureAwait(false);
    }

    /// <summary>The warning that a session older than the crew decision mode was given the mode its plan implies.</summary>
    private static string DerivedCrewDecisionMessage(ForgeSession session) =>
        $"Session '{session.Document.Slug}' predates --crew-decision: its plan makes it '{session.Document.CrewDecision}', now recorded.";

    /// <summary>
    /// A brand-new session, with the budget the request asked for and the reference it is composed from, recorded in
    /// English until the promotion knows the brief's language (D-04).
    /// </summary>
    private async Task<ForgeSession> CreateSessionAsync(ForgeComposeRequest request, ForgeConversation io, ForgeReference? reference)
    {
        var format = request.Format ?? ForgeSession.FormatYaml;
        if (ForgeSession.IsScriptFormat(format) && !_options.EngineHosts.IsScriptToolchainAvailable())
        {
            // The clean degradation of SPEC §8.2: fall back to YAML with the remedy, never a transpilation error a
            // beginner cannot read.
            await NoticeAsync(io,
                "esbuild was not found (FORGE-ESBUILD-MISSING) — rendering YAML instead;"
                + " install the script toolchain (see `orkeon doctor`) to get a .ork.ts crew.")
                .ConfigureAwait(false);
            format = ForgeSession.FormatYaml;
        }

        return ForgeSession.Create(
            _workspace,
            request.Need,
            format: format,
            crewDecision: ForgeCrewDecision.Normalize(request.CrewDecision),
            budget: new ForgeBudget
            {
                MaxIterations = request.MaxIterations ?? ForgeBudget.DefaultMaxIterations,
                MaxTokens = request.MaxTokens ?? 0,
                MaxWallSeconds = request.MaxSeconds ?? 0,
            },
            reference: reference?.RecordIn(language: null),
            files: _files);
    }

    /// <summary>
    /// The dry-pause edit (v3 W-10): the client sends the amended blueprint over the channel, it is validated in full
    /// and the session moves back to a deterministic re-render. The outcome when the amendment is refused, null when it
    /// was applied.
    /// </summary>
    private async Task<ForgeOutcome?> ApplyEditedBlueprintAsync(
        ForgeConversation io,
        ForgeSession session,
        IForgeUserChannel channel,
        ForgeEventWriter events,
        IReadOnlyCollection<string> knownTools,
        CancellationToken cancellationToken)
    {
        if (session.State != ForgeState.Test)
        {
            return await RefuseAsync(io,
                $"--edit amends a session paused before its trial; session '{session.Document.Slug}'"
                + $" is at '{ForgeEventWriter.Spell(session.State)}' — at the arbitration, use the edit decision instead.", session)
                .ConfigureAwait(false);
        }

        events.SessionStarted(session, resumed: true);

        // A budget stop between the two passes of an optional crew's trial (#431) kept the on pass of the crew as it
        // was: the edited crew is a new cycle, charged like the arbitration's edit, so its trial gets a run number of
        // its own and runs both passes. Refused, with nothing saved, when no cycle is left.
        var newCycle = TestStage.HasKeptPass(session);
        if (newCycle && !session.Document.Budget.CanStartIteration)
        {
            var detail =
                $"session '{session.Document.Slug}' stopped between the two passes of its trial, and an edited crew is a new"
                + $" cycle: its {session.Document.Budget.MaxIterations} iteration(s) are spent — raise --max-iterations, or resume without --edit.";
            events.Error(ForgeEngine.CodeBudgetExhausted, detail, recoverable: true, terminal: true);
            events.SessionFinished(StatusWord(session), ForgeOutcome.ExitRefused);
            await NoticeAsync(io, $"{detail} ({ForgeEngine.CodeBudgetExhausted})").ConfigureAwait(false);
            return Outcome(ForgeOutcome.ExitRefused, detail, session);
        }

        var json = await channel.ReadBlueprintAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new OperationCanceledException("The user channel closed while sending the edited blueprint.");
        if (VerdictStage.ValidateEditedBlueprint(json, knownTools, events, terminal: true, ForgeFolders.ExistingPaths(session), ForgeFolders.Of(session), session.Document.CrewDecision) is not { } edited)
        {
            // The session has not moved: it waits at the same pause, resumable again.
            events.SessionFinished("paused", ForgeOutcome.ExitRefused);
            return Outcome(ForgeOutcome.ExitRefused, "the edited blueprint was refused.", session, "paused");
        }

        if (newCycle)
        {
            session.Document.Budget.RegisterIteration();
            session.Document.Iteration = session.Document.Budget.ConsumedIterations;
        }

        session.SaveArtifact(ForgeSession.BlueprintFileName, edited);
        events.Emit(ForgeEventKinds.BlueprintReady, new { blueprint = edited, iteration = session.Document.Iteration });
        var now = _clock.GetUtcNow();
        session.AppendHistory(ForgeState.Test, ForgeTrigger.BlueprintEdited, ForgeState.Render, now);
        session.SetState(ForgeState.Render);
        session.Save(now);
        return null;
    }

    /// <summary>Where a dry run stopped and how to take it from there — on a terminal only.</summary>
    private static async Task AnnounceDryPauseAsync(
        ForgeConversation io, ForgeSession session, ForgeComposeRequest request, ForgeEngineResult result)
    {
        if (!io.IsTerminal || !request.Dry || result.Outcome != ForgeEngineOutcome.Paused)
            return;

        await TerminalAsync(io,
            $"Generated and validated under {Path.Combine(session.Directory, ForgeYamlRenderer.CrewDirectoryName)}."
            + $" Try it: orkeon forge resume {session.Document.Slug}"
            + $" — or keep it as it is, without a trial: orkeon forge resume {session.Document.Slug} --adopt")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// A resumed session's crew taken as generated, without a trial. Fully offline — no host, no model, no run
    /// directory. The pause this answers is the one a dry run leaves behind: the crew is rendered and passed
    /// validation, and the only thing the trial would add is evidence about how it behaves. Promotion never needed
    /// that evidence; the session records that the trial was skipped rather than pretending a verdict was earned.
    /// </summary>
    private async Task<ForgeOutcome> AdoptAsync(ForgeComposeRequest request, ForgeConversation io)
    {
        if (request.ResumeSlug is not { } slug)
            return await RefuseAsync(io, "adoption takes the session to adopt (ResumeSlug).").ConfigureAwait(false);

        if (!ForgeSession.TryLoadBySlug(_workspace, slug, out var loaded, out var loadError, _files))
            return await RefuseAsync(io, loadError!).ConfigureAwait(false);

        // The crew's decision mode, as a plain resume reads it (#431): refused when the request names another, before
        // anything is saved; derived and recorded for a session older than the mode.
        var session = loaded!;
        if (await RefuseCrewDecisionChangeAsync(io, session, request).ConfigureAwait(false) is { } decisionRefusal)
            return decisionRefusal;
        session.EnsureCrewDecision(_clock.GetUtcNow());

        var events = NewEvents(io);
        events.SessionStarted(session, resumed: true);
        if (session.CrewDecisionDerived)
            events.Warning(ForgeCrewDecision.DerivedWarning, DerivedCrewDecisionMessage(session));

        if (!session.TryAdoptWithoutTrial(_clock.GetUtcNow()))
        {
            var detail =
                $"session '{slug}' is {session.Document.Status} at "
                + $"'{ForgeEventWriter.Spell(session.State)}' — adoption without a trial answers the "
                + "pause left by --dry, where the crew is generated and validated and nothing has run.";
            // Recoverable, and finished on the status the session ACTUALLY holds: nothing moved on disk.
            events.Error(ForgeErrorCodes.InvalidState, detail, recoverable: true, terminal: true);
            events.SessionFinished(StatusWord(session), ForgeOutcome.ExitRefused);
            if (io.IsTerminal)
                await NoticeAsync(io, detail).ConfigureAwait(false);
            return Outcome(ForgeOutcome.ExitRefused, detail, session);
        }

        events.SessionFinished("ready", 0);
        await TerminalAsync(io, $"Adopted without a trial. Ship it with: orkeon forge promote {session.Document.Slug} --to <directory>")
            .ConfigureAwait(false);
        return Outcome(ForgeOutcome.ExitSuccess, session: session, stop: "ready");
    }

    /// <summary>
    /// A resume may raise the budget — that is the whole point of resuming a budget-exhausted session. Consumption
    /// always carries over: raising the ceiling never refunds what was spent.
    /// </summary>
    private static void RaiseBudget(ForgeSession session, ForgeComposeRequest request)
    {
        if (request.MaxIterations is null && request.MaxTokens is null && request.MaxSeconds is null)
            return;

        var current = session.Document.Budget;
        session.Document.Budget = new ForgeBudget
        {
            MaxIterations = request.MaxIterations ?? current.MaxIterations,
            MaxTokens = request.MaxTokens ?? current.MaxTokens,
            MaxWallSeconds = request.MaxSeconds ?? current.MaxWallSeconds,
            ConsumedIterations = current.ConsumedIterations,
            ConsumedTokens = current.ConsumedTokens,
            ConsumedPromptTokens = current.ConsumedPromptTokens,
            ConsumedCompletionTokens = current.ConsumedCompletionTokens,
            ConsumedEstimatedTokens = current.ConsumedEstimatedTokens,
            ConsumedWallSeconds = current.ConsumedWallSeconds,
        };

        if (session.Status == ForgeSessionStatus.BudgetExhausted)
            session.SetStatus(ForgeSessionStatus.Active);
    }
}
