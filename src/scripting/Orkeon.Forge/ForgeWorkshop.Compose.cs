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

        // One writer for the whole call (#532): whatever ends it, seq runs on from what was already emitted.
        var call = new ComposeCall(NewEvents(conversation));

        if (request.Format is { } requestedFormat && !IsKnownFormat(requestedFormat))
        {
            return RefuseOnStream(
                conversation, call.Events, ForgeErrorCodes.RequestInvalid, $"unknown format '{requestedFormat}' — use yaml or script.");
        }

        if (request.CrewDecision is { } requestedMode && !ForgeCrewDecision.IsKnown(requestedMode))
        {
            return RefuseOnStream(
                conversation, call.Events, ForgeErrorCodes.RequestInvalid,
                $"unknown crew decision mode '{requestedMode}' — use none, optional or required.");
        }

        // A workspace or a read folder the host's file system does not map: refused before any session is opened.
        if (OutsideOfCycle(request) is { } outside)
            return RefuseOnStream(conversation, call.Events, ForgeErrorCodes.PathOutside, outside, streamOnly: true);

        // A cycle that is not an adoption talks with the person: without their channel it is refused before anything is
        // written (#532), not found missing once a session is opened and a host built.
        if (!request.Adopt && conversation.User is null)
        {
            return RefuseOnStream(
                conversation, call.Events, ForgeErrorCodes.RequestInvalid,
                "a design cycle needs the person's channel (ForgeConversation.User).");
        }

        // Inside the guard: adoption writes the history and the session file, and a disk that refuses either must
        // come back as an exit code with a closed event stream — not as an exception that leaves a client waiting
        // forever for a session.finished that will never come.
        try
        {
            return request.Adopt
                ? await AdoptAsync(request, conversation, call).ConfigureAwait(false)
                : await RunCycleAsync(request, conversation, call, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The session is saved and resumable: a stream that announced it closes on the status it keeps, exit 130.
            const string Message = "interrupted — the session is saved and resumable.";
            conversation.Notices?.Notice(Message);
            if (!conversation.IsTerminal && call.Events.HasStarted && !call.Events.IsFinished && call.Session is { } interrupted)
                call.Events.SessionFinished(StatusWord(interrupted), ForgeOutcome.ExitCancelled);
            return Outcome(ForgeOutcome.ExitCancelled, Message, call.Session);
        }
        catch (FileAccessDeniedException ex)
        {
            // A path the host's file system refuses on the way (#529): a refusal, exit 1, never a crash; on a stream
            // the error (FORGE-PATH-OUTSIDE), then session.finished on the status the session keeps.
            return EndCycle(conversation, call, ForgeErrorCodes.PathOutside, ex.Message, ForgeOutcome.ExitRefused);
        }
        catch (ForgeEngineHostRefusedException ex)
        {
            // A setting the engine host refuses is a refusal like the others, exit 1 (GAP-35). The cycle answers the
            // refusal of its own host where it builds it (#475); this is the net under it.
            return EndCycle(conversation, call, ForgeErrorCodes.SettingsRefused, ex.Message, ForgeOutcome.ExitRefused);
        }
        catch (Orkeon.Hosting.RunnerSettingsException ex)
        {
            // A settings refusal later than the host's build (a profile read from the built host) is a refusal too,
            // exit 1, as 1.5.0's net caught it anywhere in the cycle or the adoption (GAP-35, #533).
            return EndCycle(conversation, call, ForgeErrorCodes.SettingsRefused, ex.Message, ForgeOutcome.ExitRefused);
        }
#pragma warning disable CA1031 // the library's boundary: anything unexpected becomes exit 2, like `orkeon run`
        catch (Exception ex)
        {
            return EndCycle(conversation, call, ForgeErrorCodes.EngineCrashed, Explain(ex), ForgeOutcome.ExitFailed);
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// What one <see cref="ComposeAsync"/> call holds across its steps (#532): its one writer, and the session it opened
    /// once it has one, so the call's net closes the stream on that session's real status.
    /// </summary>
    private sealed class ComposeCall(ForgeEventWriter events)
    {
        public ForgeEventWriter Events { get; } = events;

        public ForgeSession? Session { get; set; }

        public bool Resumed { get; set; }
    }

    /// <summary>
    /// The net of a cycle that ended on an exception (#532): a new session that never started is deleted and named by
    /// no outcome; on a stream not yet closed, the <c>error</c> (<paramref name="code"/>, terminal) then
    /// <c>session.finished</c> on the status the session keeps — <c>failed</c> when none is left. A refusal
    /// (exit 1) on a terminal is one notice; a failure (exit 2) is said as a notice whatever the conversation, as ever.
    /// </summary>
    private static ForgeOutcome EndCycle(ForgeConversation io, ComposeCall call, string code, string message, int exitCode)
    {
        var events = call.Events;
        var session = call.Session;
        if (session is not null && !call.Resumed && !events.HasStarted)
        {
            session.DeleteQuietly();
            session = null;
        }

        if (exitCode == ForgeOutcome.ExitRefused && !events.IsFinished)
            return RefuseOnStream(io, events, code, message, session, recoverable: session is not null);

        io.Notices?.Notice(message);
        if (!io.IsTerminal && !events.IsFinished)
        {
            events.Error(code, message, recoverable: session is not null, terminal: true);
            events.SessionFinished(session is null ? "failed" : StatusWord(session), exitCode);
        }

        return Outcome(exitCode, message, session);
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

    private async Task<ForgeOutcome> RunCycleAsync(
        ForgeComposeRequest request, ForgeConversation io, ComposeCall call, CancellationToken cancellationToken)
    {
        var events = call.Events;

        // A read folder that does not exist is a typo, and the cheapest refusal there is: before the session is even
        // opened, so a mistyped path leaves no stray session behind and no host boots to discover an absent mount base.
        var readRoot = request.ReadDirectory;
        if (readRoot is not null && !_files.DirectoryExists(readRoot))
            return RefuseOnStream(io, events, ForgeErrorCodes.RequestInvalid, $"--read names no directory: '{readRoot}'.");

        // A reference that names no use case is refused the same way, and just as early: the catalogue's own code.
        var reference = LoadReference(request.Reference, out var unknownReference);
        if (unknownReference is not null)
            return RefuseOnStream(io, events, UseCases.UnknownUseCase.Code, unknownReference, streamOnly: true);

        // Open or create the session first: it is cheap, offline, and a resume must be able to say "no such
        // session" before any host boots.
        var resumed = request.ResumeSlug is not null;
        call.Resumed = resumed;
        var (session, refusal) = await OpenSessionAsync(request, io, events, reference).ConfigureAwait(false);
        if (session is null)
            return refusal!;
        call.Session = session;

        // A resume composes with the reference the session recorded (D-01): the request carries no other there.
        if (resumed)
            reference = await RecordedReferenceAsync(io, session).ConfigureAwait(false);

        var box = new ForgeSubmissionBox();
        var tally = new ForgeUsageTally();
        var observer = new ForgeRunObserver();

        // The sandbox's write surface: /output lands inside the session, snapshotted per run by the test stage.
        // Everything else the crew sees is read-only.
        session.Files.CreateDirectory(ForgeEngineServices.OutputDirectoryOf(session));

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
            // The host said why itself, to the person: a terminal gets nothing more, never the reason twice. A stream
            // gets the error (FORGE-SETTINGS-REFUSED, the exception's sentence) and its close (#532); a new session
            // that never started goes, a resumed one keeps its status.
            if (!resumed)
            {
                session.DeleteQuietly();
                call.Session = null;
            }

            // What the host withdrew while it placed the mounts is said first, as the refusal not reported says it:
            // a host's report is its own sentence, never these warnings.
            foreach (var warning in ex.MountWarnings)
                events.Warning(ForgeErrorCodes.MountAmbiguous, warning);

            if (!io.IsTerminal)
            {
                events.Error(ForgeErrorCodes.SettingsRefused, ex.Message, recoverable: resumed, terminal: true);
                events.SessionFinished(resumed ? StatusWord(session) : "failed", ForgeOutcome.ExitRefused);
            }

            return Outcome(ForgeOutcome.ExitRefused, ex.Message, resumed ? session : null);
        }
        catch (ForgeEngineHostRefusedException ex)
        {
            if (!resumed)
                call.Session = null;
            return RefuseSettings(io, events, session, resumed, ex.Message, ex.MountWarnings);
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
            // A new session that never started goes, like one the settings refuse, and the stream closes on «failed»;
            // a resumed one keeps its status and resumes once a model is configured (#532 point 8). The host is
            // released before the session folder it mounts is deleted.
            if (!resumed)
            {
                host.Dispose();
                session.DeleteQuietly();
            }

            return RefuseOnStream(
                io, events, ForgeErrorCodes.LlmUnavailable,
                $"no LLM is configured ({ForgeErrorCodes.LlmUnavailable}) — run `orkeon init`, or pass --settings.",
                resumed ? session : null, recoverable: resumed);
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
    private static ForgeOutcome RefuseSettings(
        ForgeConversation io, ForgeEventWriter events, ForgeSession session, bool resumed, string refusal,
        IReadOnlyList<string> mountWarnings)
    {
        if (!resumed)
            session.DeleteQuietly();

        // What the host withdrew while it placed the mounts is said first, as a host it built would have said it.
        foreach (var warning in mountWarnings)
            events.Warning(ForgeErrorCodes.MountAmbiguous, warning);

        return RefuseOnStream(
            io, events, ForgeErrorCodes.SettingsRefused, refusal, resumed ? session : null, recoverable: resumed, streamOnly: true);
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
    /// The reference a resumed session composes with: the one it recorded (D-01). A use case this build no longer
    /// carries is said and composed without — the session still resumes, and keeps its provenance as recorded.
    /// </summary>
    private async Task<ForgeReference?> RecordedReferenceAsync(ForgeConversation io, ForgeSession session)
    {
        if (session.Document.Reference is not { } recorded)
            return null;

        var reference = ForgeReference.Recorded(_useCases, recorded);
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
    /// there is one. A refusal is said - on a stream an <c>error</c>, then <c>session.finished</c> on the status the
    /// session keeps (#532) - and comes back as a null session with its outcome.
    /// </summary>
    private async Task<(ForgeSession? Session, ForgeOutcome? Refusal)> OpenSessionAsync(
        ForgeComposeRequest request, ForgeConversation io, ForgeEventWriter events, ForgeReference? reference)
    {
        if (request.ResumeSlug is not { } slug)
            return (await CreateSessionAsync(request, io, reference).ConfigureAwait(false), null);

        if (!ForgeSession.TryLoadBySlug(_workspace, slug, out var loaded, out var loadError, out var loadCode, _files))
            return (null, RefuseOnStream(io, events, loadCode!, loadError!));

        var session = loaded!;
        if (session.Status is ForgeSessionStatus.Failed)
        {
            return (null, RefuseOnStream(
                io, events, ForgeErrorCodes.InvalidState, $"session '{slug}' is {session.Document.Status} and cannot be resumed.",
                session));
        }

        // The crew's decision mode is a fact of its plan, as its format is (#431): a resume cannot change it, and is
        // refused before anything is saved, so a session older than the option keeps no mode it was refused with.
        if (RefuseCrewDecisionChange(io, events, session, request) is { } decisionRefusal)
            return (null, decisionRefusal);

        // The reopen (W-09): anything that reached a verdict re-enters at the arbitration — modify / re-try /
        // re-adopt. No-op on an ordinary resume.
        session.TryReopen(_clock.GetUtcNow());

        // The session's format is a fact of its artifacts: resuming cannot change it.
        if (request.Format is { } requestedFormat
            && !string.Equals(requestedFormat, session.Document.Format, StringComparison.OrdinalIgnoreCase))
        {
            return (null, RefuseOnStream(
                io, events, ForgeErrorCodes.RequestInvalid,
                $"session '{slug}' was created with --format {session.Document.Format}"
                + " — the format of a session cannot change on resume.", session, recoverable: true));
        }

        // A session older than the crew decision mode gets the mode its plan implies, now recorded.
        session.EnsureCrewDecision(_clock.GetUtcNow());

        if (ForgeSession.IsScriptFormat(session.Document.Format) && !_options.EngineHosts.IsScriptToolchainAvailable())
        {
            return (null, RefuseOnStream(
                io, events, ForgeErrorCodes.EsbuildMissing,
                $"session '{slug}' renders a script crew and esbuild was not found"
                + $" ({ForgeErrorCodes.EsbuildMissing}) — install the toolchain (see `orkeon doctor`) and resume again.",
                session, recoverable: true));
        }

        RaiseBudget(session, request);
        return (session, null);
    }

    /// <summary>
    /// The refusal of a crew decision mode other than the session's (#431) — recorded, or implied by the plan of a
    /// session older than the mode — with nothing saved; null when the request names none or the same. Plain resume
    /// and adoption alike.
    /// </summary>
    private static ForgeOutcome? RefuseCrewDecisionChange(
        ForgeConversation io, ForgeEventWriter events, ForgeSession session, ForgeComposeRequest request)
    {
        if (request.CrewDecision is not { } requestedMode)
            return null;

        var mode = session.CrewDecisionOrDerived();
        if (ForgeCrewDecision.Normalize(requestedMode) == mode)
            return null;

        return RefuseOnStream(
            io, events, ForgeErrorCodes.RequestInvalid,
            $"session '{session.Document.Slug}' was created with --crew-decision {mode}"
            + " — the decision mode of a session cannot change on resume.", session, recoverable: true);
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
            return RefuseOnStream(
                io, events, ForgeErrorCodes.InvalidState,
                $"--edit amends a session paused before its trial; session '{session.Document.Slug}'"
                + $" is at '{ForgeEventWriter.Spell(session.State)}' — at the arbitration, use the edit decision instead.",
                session, recoverable: true);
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
    private async Task<ForgeOutcome> AdoptAsync(ForgeComposeRequest request, ForgeConversation io, ComposeCall call)
    {
        var events = call.Events;
        call.Resumed = true;
        if (request.ResumeSlug is not { } slug)
            return RefuseOnStream(io, events, ForgeErrorCodes.RequestInvalid, "adoption takes the session to adopt (ResumeSlug).");

        if (!ForgeSession.TryLoadBySlug(_workspace, slug, out var loaded, out var loadError, out var loadCode, _files))
            return RefuseOnStream(io, events, loadCode!, loadError!);

        // The crew's decision mode, as a plain resume reads it (#431): refused when the request names another, before
        // anything is saved; derived and recorded for a session older than the mode.
        var session = loaded!;
        call.Session = session;
        if (RefuseCrewDecisionChange(io, events, session, request) is { } decisionRefusal)
            return decisionRefusal;
        session.EnsureCrewDecision(_clock.GetUtcNow());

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
