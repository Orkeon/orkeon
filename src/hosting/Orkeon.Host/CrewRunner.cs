using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orkeon.Application.Interfaces;
using Orkeon.Application.Interfaces.Services;
using Orkeon.Constants.FileSystem;
using Orkeon.Domain.FileSystem;
using Orkeon.Infrastructure.FileSystem;
using Orkeon.Hosting;

namespace Orkeon.Host;

/// <summary>Why a run did not happen, or how it ended.</summary>
internal enum HostedRunOutcome
{
    /// <summary>The crew ran to completion.</summary>
    Completed,

    /// <summary>The configuration declares no crew by that name.</summary>
    UnknownCrew,

    /// <summary>The crew is already at its concurrency limit.</summary>
    Busy,

    /// <summary>The host is stopping: the run was not started (GAP-35).</summary>
    HostStopping,

    /// <summary>Someone asked it to stop, or the host is shutting down.</summary>
    Cancelled,

    /// <summary>It failed.</summary>
    Failed,

    /// <summary>The run stopped on a question to a human and waits for the answer (FWK-23).</summary>
    WaitingForInput,

    /// <summary>A resume was refused: the run is in flight, or ended otherwise than waiting for an answer (#546).</summary>
    NotSuspended,

    /// <summary>A resume was refused: the question the run stopped on has no recorded answer yet (#546).</summary>
    InputRequired,

    /// <summary>A resume was refused: this daemon cannot resume the run (no checkpoint session under the crew's key) (#546).</summary>
    NotResumable,

    /// <summary>A resume was refused: its check outlived the run's deadline. The run is still suspended; a retry may succeed (#546).</summary>
    ResumeCheckTimedOut,
}

/// <summary>What a hosted run produced.</summary>
internal sealed record HostedRunResult(HostedRunOutcome Outcome, string? RunId, string Message)
{
    /// <summary>Whether the crew actually ran and finished.</summary>
    public bool Succeeded => Outcome == HostedRunOutcome.Completed;

    /// <summary>The files of the conversation's message that were not taken.</summary>
    public IReadOnlyList<RefusedFile> RefusedFiles { get; init; } = [];

    /// <summary>The files of the conversation's outbox that are new or changed, whatever the outcome.</summary>
    public IReadOnlyList<OutboxFile> OutboxFiles { get; init; } = [];

    /// <summary>The images of the message that an agent was not shown, whatever the outcome.</summary>
    public IReadOnlyList<Application.Interfaces.Services.UnseenImage> UnseenImages { get; init; } = [];
}

/// <summary>
/// Runs a hosted crew. A port so the gateway can be exercised without a host, a model or a
/// crew — the routing, the authorization and the reply order are worth testing on their own.
/// </summary>
internal interface ICrewRunner
{
    /// <summary>
    /// Runs <paramref name="crewName"/> and reports as it goes. Deliberately takes no
    /// cancellation token: a hosted run is stopped through the registry (a Stop press, a
    /// <c>DELETE</c> of its A2A task, the drain, its own deadline), never by a caller's ambient
    /// token — linking the two is how SIGTERM used to kill every run at t=0 while the grace
    /// period waited for corpses.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Internal port; each parameter is an independent optional input of one run, and the implementation mirrors this signature.")]
    Task<HostedRunResult> RunAsync(
        string crewName,
        string prompt,
        string origin,
        Action<string>? onProgress = null,
        Func<string, Task>? onStarted = null,
        IReadOnlyDictionary<string, string>? variables = null,
        RunIdempotency? idempotency = null,
        HostedConversation? conversation = null);

    /// <summary>
    /// Resumes run <paramref name="runId"/> of <paramref name="crewName"/>, suspended on a question, under its own id and with
    /// the input it was started with (#546). Admitted as any run (the bound, the stop, the drain, the deadline);
    /// <paramref name="onStarted"/> is called once the run is admitted and its checkpoint session found. Refusals come back as
    /// results. A runner that cannot resume refuses every resume.
    /// </summary>
    Task<HostedRunResult> ResumeAsync(string runId, string crewName, HostedRunInput input, Func<string, Task>? onStarted = null) =>
        Task.FromResult(new HostedRunResult(HostedRunOutcome.NotResumable, runId, "This host does not resume runs."));
}

/// <summary>The idempotency key of a run asked over the host API, and the hash of the request it came with (FWK-14).</summary>
/// <param name="Key">The client's key.</param>
/// <param name="Hash">The hash of the request, to tell a replay from a different request under the same key.</param>
internal sealed record RunIdempotency(string Key, string Hash);

/// <summary>
/// Runs one hosted crew, in its own dependency-injection scope (GATE-02).
/// <para>
/// **The scope is the isolation.** <c>IMemoryScope</c> is registered scoped, so two runs
/// sharing a provider would share a memory — the leak the gateway specification calls the most
/// serious risk of this design. Creating a scope per run is what keeps one conversation from
/// reading another's, and a test holds it rather than the comment alone.
/// </para>
/// <para>
/// A run also carries its own deadline. A daemon has nobody watching to press Ctrl-C, so a run
/// with no timeout is a stuck daemon waiting for a model that will never answer.
/// </para>
/// </summary>
internal sealed partial class CrewRunner : ICrewRunner
{
    /// <summary>
    /// What a person in a chat thread, or an A2A peer, reads when it asks for a run while the host
    /// stops: why nothing started, and that the same request will work once the host is back.
    /// </summary>
    internal const string HostStoppingMessage =
        "The host is stopping: this run was not started. Send it again once the host is back.";

    private readonly IServiceScopeFactory _scopes;
    private readonly CrewHostRegistry _registry;
    private readonly IHost _host;
    private readonly OrkeonHostOptions _options;
    private readonly ILogger<CrewRunner> _logger;

    /// <summary>
    /// Maps a hosted crew's name to the virtual path its directory was mounted under.
    /// Optional so a test can compose a runner without the boot-time plan; absent, the
    /// configured path is used verbatim, which is what a caller mounting its own crews wants.
    /// </summary>
    private readonly HostCrewMountPlan? _mountPlan;

    private readonly TimeProvider _time;
    private readonly Orkeon.Application.Interfaces.Checkpointing.IPendingInputBroker? _broker;
    private readonly Files.ConversationFiles? _files;
    private readonly Files.DownloadableFiles? _downloads;

    /// <summary>Builds the runner over the host's services and its registry.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Dependency-injection constructor of an internal service; optional collaborators are resolved by the container.")]
    public CrewRunner(
        IServiceScopeFactory scopes,
        CrewHostRegistry registry,
        IHost host,
        IOptions<OrkeonHostOptions> options,
        ILogger<CrewRunner> logger,
        HostCrewMountPlan? mountPlan = null,
        Orkeon.Application.Interfaces.Checkpointing.IPendingInputBroker? broker = null,
        Files.ConversationFiles? files = null,
        Files.CrewFileFolders? fileFolders = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        _time = host.Services.GetService<TimeProvider>() ?? TimeProvider.System;
        _broker = broker;
        _files = files;
        _downloads = files is null || fileFolders is null ? null : new Files.DownloadableFiles(files, fileFolders);
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _host = host;
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _mountPlan = mountPlan;
    }

    /// <summary>
    /// Runs <paramref name="crewName"/> against <paramref name="prompt"/>, reporting through
    /// <paramref name="onProgress"/> as tasks finish. Refusals come back as results, never as
    /// exceptions: "unknown crew", "busy" and "the host is stopping" are answers a channel relays
    /// to a person.
    /// </summary>
    /// <param name="crewName">Which hosted crew to run.</param>
    /// <param name="prompt">What to run it on.</param>
    /// <param name="origin">Where the request came from, for the registry and the logs.</param>
    /// <param name="onProgress">Receives progress lines as the run advances.</param>
    /// <param name="onStarted">
    /// Receives the run identifier the moment the slot is reserved — before the crew loads, let
    /// alone finishes. A caller that only learned the id at the end could never stop the run it
    /// started, which is what <c>/stop</c> is for.
    /// </param>
    /// <param name="variables">
    /// The run's input variables, besides the prompt — what an A2A task's <c>metadata</c> carries
    /// (GAP-23); a chat message has none.
    /// </param>
    /// <param name="idempotency">
    /// The idempotency key and request hash of a run asked over the host API (FWK-14), written into
    /// <c>run.started</c> so a restarted host still finds the key.
    /// </param>
    /// <param name="conversation">
    /// The chat conversation the run belongs to, null for a run of the host API or of an A2A peer. It is prepared after
    /// <paramref name="onStarted"/>, under the run's token and deadline.
    /// </param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Implements the internal ICrewRunner port; the parameters are independent optional inputs of one run.")]
    public async Task<HostedRunResult> RunAsync(
        string crewName,
        string prompt,
        string origin,
        Action<string>? onProgress = null,
        Func<string, Task>? onStarted = null,
        IReadOnlyDictionary<string, string>? variables = null,
        RunIdempotency? idempotency = null,
        HostedConversation? conversation = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(crewName);

        var hosted = _registry.Find(crewName);
        if (hosted is null)
            return new HostedRunResult(HostedRunOutcome.UnknownCrew, null, $"No hosted crew named '{crewName}'.");

        var run = _registry.TryStart(crewName, origin, out var refusal);
        if (run is null && refusal == AdmissionRefusal.HostStopping)
        {
            // The stop has begun (GAP-35): nothing starts, and whoever asked reads why, and that
            // the same request works once the host is back — not "busy", which tells them to try
            // again in a moment against a host that is going away.
            LogRunRefusedWhileStopping(hosted.Name, origin);
            return new HostedRunResult(HostedRunOutcome.HostStopping, null, HostStoppingMessage);
        }

        if (run is null)
        {
            return new HostedRunResult(
                HostedRunOutcome.Busy,
                null,
                $"'{hosted.Name}' is already running {hosted.Profile.MaxConcurrentRuns} run(s); try again shortly.");
        }

        LogRunStarted(run.Id, hosted.Name, origin);
        return await RunAdmittedAsync(hosted, run, new RunRequest(prompt, variables, idempotency, null), onProgress, onStarted, conversation).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<HostedRunResult> ResumeAsync(string runId, string crewName, HostedRunInput input, Func<string, Task>? onStarted = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(crewName);
        ArgumentNullException.ThrowIfNull(input);

        var hosted = _registry.Find(crewName);
        if (hosted is null)
            return new HostedRunResult(HostedRunOutcome.UnknownCrew, runId, $"No hosted crew named '{crewName}'.");

        var run = _registry.TryResume(runId, hosted.Name, ApiOrigin, out var refusal);
        if (run is null)
        {
            return refusal switch
            {
                AdmissionRefusal.HostStopping => new HostedRunResult(HostedRunOutcome.HostStopping, runId, HostStoppingMessage),
                AdmissionRefusal.AlreadyInFlight => new HostedRunResult(HostedRunOutcome.NotSuspended, runId, "The run is running: there is nothing to resume."),
                AdmissionRefusal.UnknownCrew => new HostedRunResult(HostedRunOutcome.UnknownCrew, runId, $"No hosted crew named '{crewName}'."),
                _ => new HostedRunResult(
                    HostedRunOutcome.Busy, runId, $"'{hosted.Name}' is already running {hosted.Profile.MaxConcurrentRuns} run(s); try again shortly."),
            };
        }

        // Checked inside the slot, before anything is recorded: a refused resume leaves the run's history as it was, and a
        // second resume of the same run finds it in flight meanwhile. The run's deadline is armed first and covers the check
        // and the run: a crew whose load hangs cannot hold the slot past RunTimeout.
        RunDeadline? deadline = new(_time, _options.RunTimeout, _broker, run.Id, run.Cancellation.Cancel);
        try
        {
            if (await CheckResumeAsync(hosted, run).ConfigureAwait(false) is { } refused)
            {
                _registry.Finish(run.Id);
                return refused;
            }

            LogRunResumed(run.Id, hosted.Name);
            // The run owns the deadline from here on.
            var armed = deadline;
            deadline = null;
            return await RunAdmittedAsync(hosted, run, new RunRequest(input.Prompt, input.Variables, null, run.Id), null, onStarted, null, armed).ConfigureAwait(false);
        }
        finally
        {
            deadline?.Dispose();
        }
    }

    /// <summary>The resume's check, whatever it throws read as its refusal: null when the run can be resumed.</summary>
    private async Task<HostedRunResult?> CheckResumeAsync(HostedCrewOptions hosted, HostedRun run)
    {
        try
        {
            return await ProbeResumeAsync(hosted, run).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
        {
            // Stopped (a cancel, the drain) or out of time (the deadline ResumeAsync armed): Cancelled tells which. Out of
            // time, the run was never resumed and still waits: its own outcome, which a client may retry.
            var cancelled = Cancelled(run, hosted.Name);
            return run.StopRequested || _registry.AdmissionClosed
                ? cancelled
                : cancelled with { Outcome = HostedRunOutcome.ResumeCheckTimedOut };
        }
#pragma warning disable CA1031 // A crew that no longer loads refuses the resume; it must not take the daemon down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogResumeProbeFailed(ex, run.Id, hosted.Name);
            return new HostedRunResult(
                HostedRunOutcome.NotResumable, run.Id, $"The run cannot be resumed: its crew could not be loaded (run {run.Id}). Details are in the host log.");
        }
    }

    /// <summary>
    /// Whether the daemon can resume <paramref name="run"/>: its checkpoint session exists under the key the crew loaded from
    /// its configured path yields, is not completed, and the question it stopped on is answered. Null when it can, else the
    /// refusal. Nothing is recorded: the crew is loaded in a scope of its own, as a run would load it, and released.
    /// </summary>
    private async Task<HostedRunResult?> ProbeResumeAsync(HostedCrewOptions hosted, HostedRun run)
    {
        using var scope = _scopes.CreateScope();
        var store = scope.ServiceProvider.GetService<Orkeon.Application.Interfaces.Checkpointing.IStateStore>();
        var session = store is null ? null : await store.GetAsync(run.Id, run.Cancellation.Token).ConfigureAwait(false);
        if (session is null)
            return new HostedRunResult(HostedRunOutcome.NotResumable, run.Id, "The run cannot be resumed: this host keeps no checkpoint session of it.");
        if (session.Phase == Orkeon.Application.Interfaces.Checkpointing.SessionPhase.Completed)
            return new HostedRunResult(HostedRunOutcome.NotSuspended, run.Id, "The run is completed: there is nothing to resume.");
        if (session.SuspendedOn is { } stoppedOn && session.PendingInputs.Any(q => string.Equals(q.RequestId, stoppedOn, StringComparison.Ordinal)))
        {
            return new HostedRunResult(
                HostedRunOutcome.InputRequired, run.Id, $"The question the run stopped on ({stoppedOn}) has no answer yet: answer it with POST /runs/{run.Id}/input first.");
        }

        Orkeon.Domain.Common.CrewId? crewId = null;
        try
        {
            using var mounts = EnterMountNamespace(hosted, null);
            var (mapped, isDirectory) = ResolveMountedPath(hosted.Name);
            var factory = scope.ServiceProvider.GetRequiredService<ICrewFactory>();
            var crew = await RunnerExecution
                .LoadCrewAsync(_host, factory, scope.ServiceProvider, mapped ?? hosted.Path, _logger, run.Cancellation.Token, isDirectory)
                .ConfigureAwait(false);
            crewId = crew.Id;
            var key = RunnerRunIdentity.CrewKey(crew.Name, mapped ?? hosted.Path, hosted.Path);
            return string.Equals(session.CrewKey, key, StringComparison.Ordinal)
                ? null
                : new HostedRunResult(
                    HostedRunOutcome.NotResumable,
                    run.Id,
                    "The run cannot be resumed: its crew's name or path changed since it ran, and no checkpoint session is kept under the key it has now.");
        }
        finally
        {
            ReleasePerRunState(crewId);
        }
    }

    /// <summary>The origin of a run the host API asks for: the only runs the API resumes (#546).</summary>
    internal const string ApiOrigin = "api";

    /// <summary>
    /// A run once admitted: a new one, or the resume of <see cref="RunRequest.Resume"/> under its own id, which hands over
    /// (<c>armed</c>) the deadline it armed before its check, so that one RunTimeout covers both; null for a new run.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Private step shared by RunAsync and ResumeAsync; the parameters are the run's already-built pieces.")]
    private async Task<HostedRunResult> RunAdmittedAsync(
        HostedCrewOptions hosted,
        HostedRun run,
        RunRequest request,
        Action<string>? onProgress,
        Func<string, Task>? onStarted,
        HostedConversation? conversation,
        RunDeadline? armed = null)
    {
        var (prompt, variables, _, _) = request;
        // A new run hands its id out at once, so that it can be stopped while it loads. A resume answers once its folders are
        // reopened: a failure there is the resume's answer, and the run reads waiting_for_input as before.
        var announceEarly = request.Resume is null;
        Files.ConversationRun? folders = null;
        IReadOnlyList<RefusedFile> refusedFiles = [];
        HostedRunResult? result = null;
        try
        {
            // The deadline is armed BEFORE the acknowledgement: the ack is a network round
            // trip, and a rate-limited channel could otherwise hold an admitted slot with no
            // timeout at all.
            // The clock stops while the run holds on a question to a person (FWK final review H1): the hold timeout,
            // not this one, ends that wait.
            using var deadline = armed ?? new RunDeadline(_time, _options.RunTimeout, _broker, run.Id, run.Cancellation.Cancel);

            // Inside the try: a throwing callback must release the slot like any other
            // failure, or the crew stays one seat closer to permanently "busy".
            if (onStarted is not null && announceEarly)
                await onStarted(run.Id).ConfigureAwait(false);

            if (_files is not null)
            {
                // Before the preparation, which keeps files in them, and to the end of the run: retention leaves them.
                var (opened, refused) = await OpenFoldersAsync(_files, conversation, run, hosted.Name, reopen: request.Resume is not null).ConfigureAwait(false);
                if (opened is null)
                    return refused!;
                folders = opened;
            }

            if (onStarted is not null && !announceEarly)
                await onStarted(run.Id).ConfigureAwait(false);

            if (conversation is not null)
            {
                var (prepared, ended) = await PrepareAsync(conversation, run, hosted.Name).ConfigureAwait(false);
                if (prepared is null)
                    return ended!;
                (prompt, variables) = prepared;
                refusedFiles = prepared.RefusedFiles;
                if (folders is not null)
                    folders.Images = prepared.Images;
            }

            // Read at each call of chat_attach, by everything the run starts and by no other run; closed with the run, even
            // when what it started outlives it. Entered without one too: no conversation is inherited from a caller.
            using var attachments = AttachmentsOf(conversation, hosted, run);
            using var entered = Orkeon.Hosting.Conversations.ConversationScope.Enter(attachments);
            result = await RunMountedAsync(hosted, run, folders, attachments, request with { Prompt = prompt, Variables = variables }, onProgress).ConfigureAwait(false)
                with { RefusedFiles = refusedFiles };
            return result;
        }
        catch (OperationCanceledException)
        {
            return Cancelled(run, hosted.Name) with { RefusedFiles = refusedFiles };
        }
        catch (ConversationPreparationException ex)
        {
            LogPreparationFailed(ex, run.Id, hosted.Name);
            return new HostedRunResult(HostedRunOutcome.Failed, run.Id, ex.Message) { RefusedFiles = refusedFiles };
        }
#pragma warning disable CA1031 // A hosted run must not take the daemon down with it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogRunFailed(ex, run.Id, hosted.Name);
            return new HostedRunResult(HostedRunOutcome.Failed, run.Id, FailureMessage(run.Id)) { RefusedFiles = refusedFiles };
        }
        finally
        {
            // Inside the slot: a drain waits for it, and the crew's next run finds the folders settled.
            if (folders is not null)
                await folders.CloseAsync(result?.Outcome == HostedRunOutcome.WaitingForInput).ConfigureAwait(false);
            _registry.Finish(run.Id);
        }
    }

    /// <summary>
    /// The run's folders, or the result their refusal is: one the person reads, never the detail. A resume whose kept folders
    /// are gone (retention, an operator) is not resumable: it would run on empty ones (#546).
    /// </summary>
    private async Task<(Files.ConversationRun? Opened, HostedRunResult? Ended)> OpenFoldersAsync(
        Files.ConversationFiles files, HostedConversation? conversation, HostedRun run, string crewName, bool reopen)
    {
        try
        {
            var opened = await files.OpenRunAsync(conversation, run.Id, run.Cancellation.Token, reopen).ConfigureAwait(false);
            return opened is null
                ? (null, new HostedRunResult(
                    HostedRunOutcome.NotResumable, run.Id, "The run cannot be resumed: the folders it kept while it waited for input are gone."))
                : (opened, null);
        }
        catch (ConversationPreparationException ex)
        {
            LogPreparationFailed(ex, run.Id, crewName);
            return (null, new HostedRunResult(HostedRunOutcome.Failed, run.Id, ex.Message));
        }
    }

    private Files.ConversationAttachments? AttachmentsOf(HostedConversation? conversation, HostedCrewOptions hosted, HostedRun run) =>
        _downloads is not null && conversation is { SendFilesAsync: { } send }
            ? new Files.ConversationAttachments(
                _downloads, _options.Files, new ConversationRef(conversation.Channel, conversation.ConversationId), hosted, run, send, _logger)
            : null;

    /// <summary>
    /// The run in its own mount namespace, entered here and left when this returns, and what it changed in
    /// <c>/outbox</c> and did not send, read before the namespace is left, whatever the outcome.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Private helper that threads the run's already-built pieces to RunCrewAsync; a parameter object would only restate the caller's locals.")]
    private async Task<HostedRunResult> RunMountedAsync(
        HostedCrewOptions hosted,
        HostedRun run,
        Files.ConversationRun? folders,
        Files.ConversationAttachments? attachments,
        RunRequest request,
        Action<string>? onProgress)
    {
        // The run's own mount namespace, when the host grants this crew folders of its
        // own, or keeps its conversations' files. Ambient rather than DI-scoped on purpose: IFileSystemService is a singleton
        // that many singletons inject, so it consults the ambient override per operation
        // instead of being resolved per scope. Two hosted crews may therefore both address
        // /output over two different physical folders — which the one flat boot registry,
        // where a virtual path must be globally unique, cannot express.
        using var mounts = EnterMountNamespace(hosted, folders);

        var before = folders is null ? null : await folders.ListOutboxAsync().ConfigureAwait(false);
        var result = await RunCrewAsync(hosted, run, folders, request, onProgress).ConfigureAwait(false);
        if (folders is null)
            return result;

        var after = await folders.ListOutboxAsync().ConfigureAwait(false);
        return result with
        {
            OutboxFiles =
            [
                .. after
                    .Where(f => !before!.TryGetValue(f.Key, out var was) || was != f.Value)
                    .Where(f => attachments?.WasSent(f.Key, f.Value.Size, f.Value.Written) != true)
                    .OrderBy(f => f.Key, StringComparer.Ordinal)
                    .Select(f => new OutboxFile(f.Key, f.Value.Size)),
            ],
        };
    }

    /// <summary>Loads the crew and runs it. Whatever it throws is a result.</summary>
    private async Task<HostedRunResult> RunCrewAsync(
        HostedCrewOptions hosted,
        HostedRun run,
        Files.ConversationRun? folders,
        RunRequest request,
        Action<string>? onProgress)
    {
        var (prompt, variables, idempotency, resume) = request;
        Orkeon.Domain.Common.CrewId? crewId = null;
        try
        {
            // One scope per run. Anything registered scoped belongs to this run and dies with
            // it — the crew repository above all, which is what keeps one conversation's crew
            // out of another's resolution. Per-crew memory is released in the finally: a
            // hosted run's memory cannot outlive it by construction (every message loads a
            // fresh crew with a fresh id).
            using var scope = _scopes.CreateScope();

            // The run history (FWK-08): the run's identity and run.started before anything resolves the run's
            // hooks; run.finished when this block ends. With the history off they still go to the host-wide stream (#545).
            var recording = scope.ServiceProvider.GetService<HostRunRecording>();
            // A run of the API records its origin and its input, which its resume reads back (#546).
            using var history = recording?.Begin(
                hosted.Name,
                run.Id,
                () => run.Cancellation.IsCancellationRequested,
                idempotency,
                run.Origin,
                string.Equals(run.Origin, ApiOrigin, StringComparison.Ordinal) ? new HostedRunInput(prompt, variables) : null);
            var factory = scope.ServiceProvider.GetRequiredService<ICrewFactory>();
            var orchestrator = scope.ServiceProvider.GetRequiredService<ICrewOrchestrationService>();

            // Task completions flow to the conversation as they happen — the throttled
            // responder downstream spaces them out. Resolved from the run's own scope, so
            // two concurrent runs never share a counter or a callback.
            if (onProgress is not null && scope.ServiceProvider.GetService<RunProgressHook>() is { } progressHook)
                progressHook.OnProgress = onProgress;

            var (mapped, isDirectory) = ResolveMountedPath(hosted.Name);
            var crew = await RunnerExecution
                .LoadCrewAsync(_host, factory, scope.ServiceProvider, mapped ?? hosted.Path, _logger, run.Cancellation.Token, isDirectory)
                .ConfigureAwait(false);
            crewId = crew.Id;
            if (folders is { OfConversation: true })
                await WarnOfScopesWithoutInboxAsync(scope.ServiceProvider, crew, hosted.Name, run.Cancellation.Token).ConfigureAwait(false);

            onProgress?.Invoke($"Running '{hosted.Name}'…");

            var input = variables is { Count: > 0 }
                ? Application.Interfaces.Services.CrewInput.WithStringVariables(prompt, variables)
                : Application.Interfaces.Services.CrewInput.Empty(prompt);
            if (folders is not null)
                input = input with { Images = folders.Images };
            // The kickoff adopts the identity the recording opened (the run's ExecutionId), and carries the crew key.
            var output = await orchestrator
                .KickoffAsync(
                    crew.Id,
                    input,
                    RunnerRunIdentity.For(scope.ServiceProvider, crew.Name, mapped ?? hosted.Path, hosted.Path, resume),
                    run.Cancellation.Token)
                .ConfigureAwait(false);
            if (recording is not null)
            {
                recording.Succeeded = output.Succeeded;
                recording.WaitingForInput = output.PendingInput is not null;
                recording.DecisionUnavailable = output.ErrorCode == Orkeon.Constants.Protocol.RunEventErrorCodes.DecisionUnavailable;
            }

            return ResultOf(output, run, hosted.Name) with { UnseenImages = output.UnseenImages };
        }
        catch (OperationCanceledException)
        {
            return Cancelled(run, hosted.Name);
        }
#pragma warning disable CA1031 // A hosted run must not take the daemon down with it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // The detail goes to the log, not to the chat: a load failure carries absolute
            // server paths and a provider failure carries endpoints, and the thread's
            // membership is not the operator set.
            LogRunFailed(ex, run.Id, hosted.Name);
            return new HostedRunResult(HostedRunOutcome.Failed, run.Id, FailureMessage(run.Id));
        }
        finally
        {
            ReleasePerRunState(crewId);
        }
    }

    /// <summary>A declared file-system scope is exhaustive: an agent whose own leaves <c>/inbox</c> out reads no file people send.</summary>
    private async Task WarnOfScopesWithoutInboxAsync(IServiceProvider services, Domain.Crew.Crew crew, string crewName, CancellationToken ct)
    {
        var agents = await services.GetRequiredService<Domain.Agent.IAgentRepository>().GetByIdsAsync(crew.Agents, ct).ConfigureAwait(false);
        foreach (var agent in agents.Where(a => a.FileSystemScope.Count > 0
            && !a.FileSystemScope.Any(e => e.Path.TrimEnd('/') is "" or RunnerVirtualRoots.Inbox)))
        {
            LogScopeWithoutInbox(agent.Role.Value, crewName);
        }
    }

    /// <summary>The conversation's preparation, or the result its failure is: one the person reads, never the detail.</summary>
    private async Task<(PreparedRun? Prepared, HostedRunResult? Ended)> PrepareAsync(
        HostedConversation conversation, HostedRun run, string crewName)
    {
        try
        {
            return (await conversation.PrepareAsync(run.Cancellation.Token).ConfigureAwait(false), null);
        }
#pragma warning disable CA1031 // Any failure of the preparation, a cancellation of its own included, is this run's answer.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Stopped or out of time: whatever the preparation threw then is the stop's doing.
            if (run.Cancellation.IsCancellationRequested)
                return (null, Cancelled(run, crewName) with { RefusedFiles = (ex as PreparationStoppedException)?.RefusedFiles ?? [] });

            LogPreparationFailed(ex, run.Id, crewName);
            return (null, new HostedRunResult(
                HostedRunOutcome.Failed,
                run.Id,
                ex is ConversationPreparationException
                    ? ex.Message
                    : $"This message could not be prepared (run {run.Id}). Details are in the host log."));
        }
    }

    private HostedRunResult ResultOf(CrewOutput output, HostedRun run, string crewName)
    {
        // KickoffAsync never throws — its fault barrier converts everything into an
        // output. Reading that output as Completed reported every timeout, /stop and
        // crew failure as a success, logged "finished", and handed the user the
        // apology string as if it were the answer. Order matters here: a completed
        // answer beats a stop that raced in after the fact — the user already paid
        // for it, and "The run was stopped." would throw it away.
        if (output.Succeeded)
        {
            LogRunFinished(run.Id, crewName);
            return new HostedRunResult(
                HostedRunOutcome.Completed,
                run.Id,
                output.FinalOutput ?? string.Empty);
        }

        if (output.PendingInput is { } waiting)
        {
            return new HostedRunResult(
                HostedRunOutcome.WaitingForInput,
                run.Id,
                $"The run is waiting for input ({waiting.RequestId}): {Orkeon.Infrastructure.Runs.RedactingRunEventSink.RedactText(waiting.Prompt)}");
        }

        if (run.Cancellation.IsCancellationRequested)
            return Cancelled(run, crewName);

        LogRunFailedWithOutput(run.Id, crewName, output.FinalOutput ?? string.Empty);
        return new HostedRunResult(HostedRunOutcome.Failed, run.Id, FailureMessage(run.Id));
    }

    // A crew DIRECTORY is mounted as the root itself; a crew FILE is addressed inside
    // one. So the plan already answers "directory?", and answering it here rather than
    // asking the VFS again is what keeps a symlinked crew directory loading.
    private (string? Mapped, bool? IsDirectory) ResolveMountedPath(string crewName)
    {
        var mapped = _mountPlan?.VirtualPaths.TryGetValue(crewName, out var virtualPath) == true
            ? virtualPath
            : null;
        var isDirectory = mapped is not null
            ? _mountPlan!.Roots.Contains(mapped, StringComparer.Ordinal)
            : (bool?)null;
        return (mapped, isDirectory);
    }

    private static string FailureMessage(string runId) =>
        $"The run failed (run {runId}). Details are in the host log.";

    /// <summary>
    /// One cancelled token, two different stories: a person pressed Stop, or the run hit its
    /// own deadline. The registry recorded which, and the user-facing sentence and the log
    /// line both say the right one.
    /// </summary>
    private HostedRunResult Cancelled(HostedRun run, string crewName)
    {
        if (run.StopRequested)
        {
            LogRunCancelled(run.Id, crewName);
            return new HostedRunResult(HostedRunOutcome.Cancelled, run.Id, "The run was stopped.");
        }

        LogRunTimedOut(run.Id, crewName, _options.RunTimeout);
        return new HostedRunResult(
            HostedRunOutcome.Cancelled, run.Id,
            $"The run timed out after {_options.RunTimeout}.");
    }

    /// <summary>
    /// Forgets what the process-wide services accumulated for this run's crew. Every hosted
    /// message loads a fresh crew with a fresh id, and the memory service and the provider
    /// registry are singletons keyed by that id: without this, a daemon leaks one entry per
    /// conversation, forever.
    /// </summary>
    private void ReleasePerRunState(Orkeon.Domain.Common.CrewId? crewId)
    {
        if (crewId is null)
            return;

        _host.Services.GetService<Application.Interfaces.Services.IMemoryService>()?.ReleaseMemorySystem(crewId);
        _host.Services.GetService<Application.Memory.CrewMemoryProviderRegistry>()?.Remove(crewId);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent '{Agent}' of '{CrewName}' declares a filesystem: without /inbox: it does not read the files people send")]
    private partial void LogScopeWithoutInbox(string agent, string crewName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} started: crew '{CrewName}' from {Origin}")]
    private partial void LogRunStarted(string runId, string crewName, string origin);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} of '{CrewName}' resumed")]
    private partial void LogRunResumed(string runId, string crewName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId} of '{CrewName}' could not be checked for a resume")]
    private partial void LogResumeProbeFailed(Exception ex, string runId, string crewName);

    [LoggerMessage(Level = LogLevel.Information, Message = "A run of '{CrewName}' from {Origin} was refused: the host is stopping")]
    private partial void LogRunRefusedWhileStopping(string crewName, string origin);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} of '{CrewName}' finished")]
    private partial void LogRunFinished(string runId, string crewName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId} of '{CrewName}' was stopped before finishing")]
    private partial void LogRunCancelled(string runId, string crewName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId} of '{CrewName}' timed out after {Timeout}")]
    private partial void LogRunTimedOut(string runId, string crewName, TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Error, Message = "The conversation of run {RunId} of '{CrewName}' could not be prepared")]
    private partial void LogPreparationFailed(Exception ex, string runId, string crewName);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId} of '{CrewName}' failed")]
    private partial void LogRunFailed(Exception ex, string runId, string crewName);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId} of '{CrewName}' failed: {Output}")]
    private partial void LogRunFailedWithOutput(string runId, string crewName, string output);

    /// <summary>
    /// Enters the mount namespace of a run: the folders this crew was granted and the conversation's, or nothing when it
    /// has neither.
    /// </summary>
    /// <remarks>
    /// The composed registry carries the boot Internal mounts forward — entering a scope
    /// REPLACES the mount set rather than merging with it, so a registry built from the crew's
    /// own folders alone would take <c>/llm-logs</c> and <c>/sandbox</c> down with it for the
    /// length of the run, and with them the check that stops either gaining a second,
    /// agent-reachable address through one of the crew's own mounts.
    /// </remarks>
    private MountNamespaceLease? EnterMountNamespace(HostedCrewOptions hosted, Files.ConversationRun? folders)
    {
        if (folders is null && hosted.Mounts.Count == 0)
            return null;

        var ambient = _host.Services.GetService<IFileSystemScope>();
        var boot = _host.Services.GetService<FileSystemRegistry>();
        if (ambient is null || boot is null)
            return null;

        var granted = GrantedMounts(hosted);
        if (folders is null && granted.Count == 0)
            return null;

        var registry = folders?.Registry(hosted) ?? ScopedMountComposition.ForExecution(boot, granted);
        return new MountNamespaceLease(registry, ambient.Enter(registry));
    }

    /// <summary>The folders the host grants a crew.</summary>
    internal static List<FileSystemMount> GrantedMounts(HostedCrewOptions crew) =>
        [.. crew.Mounts.Where(m => !string.IsNullOrWhiteSpace(m)).Select(FileSystemMount.Parse)];

    /// <summary>What one run runs on: its prompt and variables, the API's idempotency, and the run it resumes, if any.</summary>
    private sealed record RunRequest(string Prompt, IReadOnlyDictionary<string, string>? Variables, RunIdempotency? Idempotency, string? Resume);

    /// <summary>Releases the ambient override first, then the registry it pointed at.</summary>
    private sealed class MountNamespaceLease(FileSystemRegistry registry, IDisposable token) : IDisposable
    {
        public void Dispose()
        {
            token.Dispose();
            registry.Dispose();
        }
    }

}
