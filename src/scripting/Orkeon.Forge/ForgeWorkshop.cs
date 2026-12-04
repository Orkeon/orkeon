using System.Diagnostics.CodeAnalysis;
using Orkeon.Domain.FileSystem;

namespace Orkeon.Forge;

/// <summary>What a <see cref="ForgeWorkshop"/> runs on (#526).</summary>
[Experimental(ForgeDiagnostics.Experimental)]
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
    public IFileSystemService? FileSystem { get; init; }
}

/// <summary>
/// The operating system a team is scheduled on (#526): its family, how its commands run, and where a systemd user
/// unit goes. A server host supplies its own commands, or refuses scheduling in them.
/// </summary>
[Experimental(ForgeDiagnostics.Experimental)]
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
/// makes them throw <see cref="FileAccessDeniedException"/>. Paths are absolute.
/// </remarks>
[Experimental(ForgeDiagnostics.Experimental)]
public sealed partial class ForgeWorkshop
{
    private readonly ForgeWorkshopOptions _options;
    private readonly TimeProvider _clock;
    private readonly string _workspace;
    private readonly ForgeFiles _files;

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
    }

    /// <summary>The folder that holds the workspace's sessions.</summary>
    public string SessionsDirectory => ForgeSession.RootFor(_workspace);

    /// <summary>The workspace's sessions, most recently touched first.</summary>
    public IReadOnlyList<ForgeSessionSummary> ListSessions() =>
        [.. ForgeSession.List(_workspace, _files).Select(ForgeSessionSnapshot.SummaryOf)];

    /// <summary>
    /// The session <paramref name="slug"/> names, read as it stands: where it is, its brief, its transcript, its draft
    /// crew, its budget and its verdict. Null when the workshop holds none by that name.
    /// </summary>
    /// <param name="slug">The session's slug.</param>
    public ForgeSessionSnapshot? ReadSession(string slug)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        return ForgeSession.TryLoadBySlug(_workspace, slug, out var session, out _, _files)
            ? ForgeSessionSnapshot.Of(session!)
            : null;
    }

    /// <summary>
    /// A use case of the embedded catalogue, as a new session may be composed from it: null with the catalogue's own
    /// error (<c>USECASES-UNKNOWN-ID</c>) when <paramref name="useCaseId"/> names none.
    /// </summary>
    internal static ForgeReference? LoadReference(string? useCaseId, out string? unknown)
    {
        unknown = null;
        if (useCaseId is null)
            return null;

        if (!UseCases.UseCaseCatalog.Embedded.TryGet(useCaseId, out _))
        {
            unknown = UseCases.UnknownUseCase.Message(useCaseId);
            return null;
        }

        return ForgeReference.Load(useCaseId);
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
    /// refuses is a refusal (<see cref="ForgeOutcome.ExitRefused"/>); a cancellation is <see cref="ForgeOutcome.ExitCancelled"/>.
    /// </summary>
    private static async Task<ForgeOutcome> GuardedAsync(
        ForgeConversation io, Func<Task<ForgeOutcome>> operation, CancellationToken cancellationToken)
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
            io.Notices?.Notice(ex.Message);
            return Outcome(ForgeOutcome.ExitRefused, ex.Message);
        }
#pragma warning disable CA1031 // the library's boundary: anything unexpected becomes exit 2, like `orkeon run`
        catch (Exception ex)
        {
            var message = Explain(ex);
            io.Notices?.Notice(message);
            return Outcome(ForgeOutcome.ExitFailed, message);
        }
#pragma warning restore CA1031
    }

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
