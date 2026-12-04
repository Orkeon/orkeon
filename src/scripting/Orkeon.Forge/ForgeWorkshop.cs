using System.Diagnostics.CodeAnalysis;
using Orkeon.Constants.Protocol;
using Orkeon.Domain.FileSystem;

namespace Orkeon.Forge;

/// <summary>What a <see cref="ForgeWorkshop"/> runs on (#526).</summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgeWorkshopOptions
{
    /// <summary>
    /// The workspace: the folder whose <c>.orkeon/forge/</c> holds the sessions, and the one a cycle reads unless it
    /// names another. Absolute.
    /// </summary>
    public required string Workspace { get; init; }

    /// <summary>Builds the engine hosts the cycles and the rephrase run on: the host application's services.</summary>
    public required IForgeEngineHostFactory EngineHosts { get; init; }

    /// <summary>The clock the sessions and the events are stamped with; the system's when null.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>
    /// The use-case catalogue a composition's reference (<see cref="ForgeComposeRequest.Reference"/>) is an id of, and the
    /// one a resumed session finds the reference it recorded in; the built-in catalogue
    /// (<see cref="UseCases.UseCaseCatalog.Embedded"/>) when null. A host with its own catalogue
    /// (<see cref="UseCases.UseCaseCatalog.Load"/>) hands the same one to every workshop over a workspace: a session
    /// resumed with a catalogue that no longer knows its reference composes without it, its provenance kept as recorded.
    /// </summary>
    public UseCases.UseCaseCatalog? UseCases { get; init; }

    /// <summary>
    /// The operating system the schedule operations act on, and that a promotion writes its launchers for. Null: this
    /// machine, its real scheduler (<c>schtasks</c>, <c>systemctl --user</c> or <c>crontab</c>).
    /// </summary>
    public ForgeOperatingSystem? OperatingSystem { get; init; }

    /// <summary>
    /// The file system every session, trial folder, team folder and export is read and written through: how a host maps
    /// its own roots. The paths the workshop is handed (<see cref="Workspace"/>, team folders, a promotion's
    /// destination, a read folder) are host paths, resolved through it; a path outside every mount it gives is refused.
    /// Null: the machine's roots, with every right.
    /// <para>
    /// It must be disk-backed: the physical path it resolves (<see cref="IFileSystemService.ResolveAndValidate"/>) is the
    /// file it reads and writes. The service has no folder rename, no move that refuses an existing destination and
    /// no file mode, so the workshop makes those three on the physical paths the service resolved and validated for the
    /// rights they need: an in-memory or remote file system, or a view that maps elsewhere, would not see them.
    /// </para>
    /// </summary>
    /// <remarks>
    /// The forge waits on this service's tasks synchronously (#532): an implementation never resumes on a captured
    /// synchronization context (it awaits with <c>ConfigureAwait(false)</c>), or a host calls the workshop off its UI
    /// thread, else the operation deadlocks.
    /// </remarks>
    public IFileSystemService? FileSystem { get; init; }
}

/// <summary>
/// The operating system a team is scheduled on (#526): its family, how its commands run, and where a systemd user
/// unit goes. A server host supplies its own commands, or refuses scheduling in them.
/// </summary>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record ForgeOperatingSystem
{
    /// <summary>The operating-system family.</summary>
    public required ForgePromotePlatform Platform { get; init; }

    /// <summary>Runs the scheduler's commands.</summary>
    public required IForgeOsCommands Commands { get; init; }

    /// <summary>The directory systemd user units are written to; the user's own when null.</summary>
    public string? SystemdUnitDirectory { get; init; }

    /// <summary>The clock that stamps an installation; the system's when null.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>This machine.</summary>
    public static ForgeOperatingSystem Current() => new()
    {
        Platform = ForgePromoter.DetectPlatform(),
        Commands = SystemForgeOsCommands.Instance,
    };

    /// <summary>A schedule host built by hand (the tests' scripted operating system).</summary>
    internal ForgeScheduleHost? Host { get; init; }

    /// <summary>
    /// An operating system on <paramref name="host"/>: its schedule operations act through the host, while a promotion
    /// writes the launchers of this machine.
    /// </summary>
    internal static ForgeOperatingSystem Of(ForgeScheduleHost host) => new()
    {
        Platform = ForgePromoter.DetectPlatform(),
        Commands = SystemForgeOsCommands.Instance,
        Host = host,
    };

    internal ForgeScheduleHost ToHost()
    {
        if (Host is not null)
            return Host;

        var clock = Clock ?? TimeProvider.System;
        return new ForgeScheduleHost(
            ForgeScheduleAdapters.For(Platform, Commands, SystemdUnitDirectory ?? SystemdUserScheduleAdapter.DefaultUnitDirectory()),
            () => clock.GetUtcNow());
    }
}

/// <summary>
/// The forge as a library (#526): a team designed from a need — brief, composition, trial on a test bench, verdict,
/// promotion — and the operations on the sessions and the team folders it produces, run in-process on the host's own
/// services (<see cref="IForgeEngineHostFactory"/>). The <c>orkeon forge</c> verbs are this type behind a command line.
/// </summary>
/// <remarks>
/// Every verb reports through a <see cref="ForgeConversation"/> and ends with an outcome; none throws for a refusal or
/// a failure it can describe, and a cancelled verb ends with <see cref="ForgeOutcome.ExitCancelled"/>. The two reads,
/// <see cref="ListSessions"/> and <see cref="ReadSession"/>, are not verbs: a workspace outside the host's file system
/// makes them throw <see cref="FileAccessDeniedException"/>. Paths are absolute; a session slug is a name under
/// <see cref="SessionsDirectory"/>, and one that is rooted, holds a separator, is <c>.</c> or <c>..</c>, ends with a
/// dot or a space or reaches outside that folder names no session (#532). On a stream (no
/// <see cref="ForgeConversation.Terminal"/>) every refusal of a verb that opens a session - compose, reopen, promote -
/// is an <c>error</c> carrying a <see cref="Orkeon.Constants.Protocol.ForgeErrorCodes"/> code, then
/// <c>session.finished</c>; schedule and rename end with the <c>error</c> alone. On a terminal a refusal found before
/// the verb's work starts is one notice and no event. The ones raised once under way stay events, which the terminal
/// renders, and some add a notice whatever the conversation: <c>FORGE-DECISION-UNAVAILABLE</c> and an edit out of
/// iterations (on a stream too), an adoption not at its pause and a reopen of a team folder it cannot read (on a
/// terminal only); a promotion whose destination lies outside the mounts, or whose write failed, is events alone.
/// An access the mounts deny in the middle of schedule or rename is one notice on a terminal, the <c>error</c> and the
/// notice on a stream. Each call numbers its own events, on one writer: <c>seq</c>
/// starts at 1 on every verb call and runs on to its end.
/// </remarks>
[Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed partial class ForgeWorkshop
{
    private readonly ForgeWorkshopOptions _options;
    private readonly TimeProvider _clock;
    private readonly string _workspace;
    private readonly ForgeFiles _files;
    private readonly UseCases.UseCaseCatalog _useCases;

    /// <summary>Creates a workshop on <paramref name="options"/>.</summary>
    /// <param name="options">The workspace, the engine hosts and the operating system.</param>
    public ForgeWorkshop(ForgeWorkshopOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Workspace);
        ArgumentNullException.ThrowIfNull(options.EngineHosts);
        _options = options;
        _clock = options.Clock ?? TimeProvider.System;
        _workspace = options.Workspace;
        _files = options.FileSystem is { } fileSystem ? new ForgeFiles(fileSystem) : ForgeFiles.Default;
        _useCases = options.UseCases ?? UseCases.UseCaseCatalog.Embedded;
    }

    /// <summary>The folder that holds the workspace's sessions.</summary>
    public string SessionsDirectory => ForgeSession.RootFor(_workspace);

    /// <summary>The workspace's sessions, most recently touched first.</summary>
    public IReadOnlyList<ForgeSessionSummary> ListSessions() =>
        [.. ForgeSession.List(_workspace, _files).Select(ForgeSessionSnapshot.SummaryOf)];

    /// <summary>
    /// The session <paramref name="slug"/> names, read as it stands: where it is, its brief, its transcript, its draft
    /// crew, its budget and its verdict. Null when the workshop holds none by that name, or when
    /// <paramref name="slug"/> is not a slug (null or blank, rooted, a separator, <c>.</c> or <c>..</c>, ending with a
    /// dot or a space, or reaching outside <see cref="SessionsDirectory"/>).
    /// </summary>
    /// <param name="slug">The session's slug.</param>
    public ForgeSessionSnapshot? ReadSession(string slug)
    {
        return ForgeSession.TryLoadBySlug(_workspace, slug, out var session, out _, _files)
            ? ForgeSessionSnapshot.Of(session!)
            : null;
    }

    /// <summary>
    /// A use case of the workshop's catalogue (<see cref="ForgeWorkshopOptions.UseCases"/>), as a new session may be
    /// composed from it: null with the catalogue's own error (<c>USECASES-UNKNOWN-ID</c>) when <paramref name="useCaseId"/>
    /// names none.
    /// </summary>
    internal ForgeReference? LoadReference(string? useCaseId, out string? unknown)
    {
        unknown = null;
        if (useCaseId is null)
            return null;

        if (!_useCases.TryGet(useCaseId, out _))
        {
            unknown = UseCases.UnknownUseCase.Message(useCaseId);
            return null;
        }

        return ForgeReference.Load(_useCases, useCaseId);
    }

    /// <summary>The protocol's word for where a session stands, for an operation that refused to move it.</summary>
    internal static string StatusWord(ForgeSession session) => session.Status switch
    {
        ForgeSessionStatus.Ready => "ready",
        ForgeSessionStatus.Abandoned => "abandoned",
        ForgeSessionStatus.Promoted => "promoted",
        ForgeSessionStatus.Failed => "failed",
        _ => "paused",
    };

    /// <summary>
    /// Turns an exception into a line the reader can act on. A bare <see cref="TimeoutException"/> on this path means
    /// the scripting engine's wall-clock ceiling ended an assistant turn, LLM latency included: say which knob raises it.
    /// </summary>
    internal static string Explain(Exception exception) => exception switch
    {
        TimeoutException => "the assistant's turn ran past the scripting engine's time limit. "
            + "The session is saved — resume it, or raise "
            + "Orkeon:Scripting:Limits:ExecutionTimeout if the model is simply slow.",
        _ => exception.Message,
    };

    private static ForgeOutcome Outcome(int exitCode, string? message = null, ForgeSession? session = null, string? stop = null) => new()
    {
        ExitCode = exitCode,
        Message = message,
        Session = session is null ? null : ForgeSessionSnapshot.SummaryOf(session),
        Stop = stop,
    };

    /// <summary>
    /// An operation at the library's boundary: what it did not foresee becomes <see cref="ForgeOutcome.ExitFailed"/> with
    /// its sentence, said as a notice too, never an exception the host has to catch. A path the host's file system
    /// refuses is a refusal (<see cref="ForgeOutcome.ExitRefused"/>, <c>FORGE-PATH-OUTSIDE</c>) said on the operation's
    /// own <paramref name="events"/>: an <c>error</c>, then <c>session.finished</c> when <paramref name="closesStream"/>
    /// (a verb whose stream always ends with it), so a client is never left waiting for a close (#532). A cancellation
    /// is <see cref="ForgeOutcome.ExitCancelled"/>.
    /// </summary>
    private static async Task<ForgeOutcome> GuardedAsync(
        ForgeConversation io, ForgeEventWriter events, bool closesStream, Func<Task<ForgeOutcome>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            const string Message = "interrupted.";
            io.Notices?.Notice(Message);
            return Outcome(ForgeOutcome.ExitCancelled, Message);
        }
        catch (FileAccessDeniedException ex)
        {
            // A refusal found once the stream is closed (the operation's session.finished written) is said as a
            // notice: a stream is closed once (#532).
            if (events.IsFinished)
            {
                io.Notices?.Notice(ex.Message);
                return Outcome(ForgeOutcome.ExitRefused, ex.Message);
            }

            if (closesStream)
                return RefuseOnStream(io, events, ForgeErrorCodes.PathOutside, ex.Message);

            // A verb whose stream ends with its error (schedule, rename): on a stream the error, and the notice 1.5.0
            // gave; on a terminal the notice alone, which a rendered error would say a second time.
            if (!io.IsTerminal)
                events.Error(ForgeErrorCodes.PathOutside, ex.Message, recoverable: false, terminal: true);
            io.Notices?.Notice(ex.Message);
            return Outcome(ForgeOutcome.ExitRefused, ex.Message);
        }
#pragma warning disable CA1031 // the library's boundary: anything unexpected becomes exit 2, like `orkeon run`
        catch (Exception ex)
        {
            // Said as a notice, as ever, and on a stream as an error (FORGE-ENGINE-CRASHED) that closes it, so a client
            // is not left waiting either (#532).
            var message = Explain(ex);
            io.Notices?.Notice(message);
            if (!io.IsTerminal && !events.IsFinished)
            {
                events.Error(ForgeErrorCodes.EngineCrashed, message, recoverable: false, terminal: true);
                if (closesStream)
                    events.SessionFinished("failed", ForgeOutcome.ExitFailed);
            }

            return Outcome(ForgeOutcome.ExitFailed, message);
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// Ends an operation on a refusal, exit 1 (#532): the one way a refused path or a refused session closes. A client
    /// reading the stream gets the <c>error</c> (<paramref name="code"/>, terminal) then <c>session.finished</c> — on the
    /// status <paramref name="session"/> keeps, <c>failed</c> when none is left (never opened, or deleted with the
    /// refusal); a person reading a terminal gets the one notice. <paramref name="events"/> is the operation's own
    /// writer, so <c>seq</c> runs on from what it already emitted. <paramref name="streamOnly"/> marks a refusal 1.5.0
    /// streamed alone, which the <c>orkeon</c> tool does not repeat on stderr (<see cref="ForgeOutcome.SaidOutsideTheStream"/>).
    /// </summary>
    private static ForgeOutcome RefuseOnStream(
        ForgeConversation io, ForgeEventWriter events, string code, string message, ForgeSession? session = null,
        bool recoverable = false, bool streamOnly = false)
    {
        if (io.IsTerminal)
        {
            io.Notices?.Notice(message);
        }
        else
        {
            events.Error(code, message, recoverable, terminal: true);
            events.SessionFinished(session is null ? "failed" : StatusWord(session), ForgeOutcome.ExitRefused);
        }

        return Outcome(ForgeOutcome.ExitRefused, message, session) with { SaidOutsideTheStream = !streamOnly };
    }

    /// <summary>The refusal of a workspace the host's file system does not map; null when it is mapped.</summary>
    private string? OutsideWorkspace() =>
        _files.TryVirtual(_workspace) is null
            ? $"the workspace lies outside the folders the forge's host gave it: '{_workspace}'."
            : null;

    private ForgeEventWriter NewEvents(ForgeConversation io) => new(io.Events, _clock);

    /// <summary>The refusal of a folder the host's file system does not map (<see cref="ForgeWorkshopOptions.FileSystem"/>).</summary>
    private static string OutsideTheFileSystem(string verb, string path) =>
        $"{verb} names a folder outside the folders the forge's host gave it: '{path}'.";

    private static Task NoticeAsync(ForgeConversation io, string message)
    {
        io.Notices?.Notice(message);
        return Task.CompletedTask;
    }

    private static Task TerminalAsync(ForgeConversation io, string line, CancellationToken cancellationToken = default) =>
        io.Terminal is { } terminal ? terminal.WriteLineAsync(line.AsMemory(), cancellationToken) : Task.CompletedTask;
}
