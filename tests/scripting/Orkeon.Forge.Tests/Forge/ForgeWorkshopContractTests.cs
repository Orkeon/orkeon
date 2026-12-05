using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Application.Runs;
using Orkeon.Constants.Protocol;
using Orkeon.Domain.FileSystem;
using Orkeon.Forge;
using Orkeon.Forge.Tests.Doubles;
using Orkeon.Infrastructure.FileSystem;

namespace Orkeon.Forge.Tests.Forge;

/// <summary>
/// The public contract of <see cref="ForgeWorkshop"/> (#532): a slug never reaches outside the sessions folder, a
/// refused new session is deleted and named by no outcome, every refusal of a verb whose stream ends with
/// <c>session.finished</c> ends with it, and the rephrase never throws.
/// </summary>
public sealed class ForgeWorkshopContractTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "orkeon-forge-contract-" + Guid.NewGuid().ToString("N"));
    private readonly string _workspace;
    private readonly string _outside;
    private readonly FileSystemRegistry _registry;
    private readonly FileSystemService _fileSystem;

    public ForgeWorkshopContractTests()
    {
        _workspace = Directory.CreateDirectory(Path.Combine(_root, "workspace")).FullName;
        _outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        // The whole temporary root is mounted, so a slug that climbs out of the sessions folder would be reachable:
        // only the slug's own validation stops it.
        _registry = new FileSystemRegistry(
        [
            new FileSystemMount(_root, "/workspace", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
        ]);
        _fileSystem = new FileSystemService(
            _registry, new ForgeHostPathValidator(), NullLogger<FileSystemService>.Instance, scope: null, internalAccess: true);
    }

    public void Dispose()
    {
        _registry.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private ForgeWorkshop Workshop(IForgeEngineHostFactory hosts, string? workspace = null, IFileSystemService? files = null) => new(new ForgeWorkshopOptions
    {
        Workspace = workspace ?? _workspace,
        EngineHosts = hosts,
        Clock = new FakeTimeProvider(),
        FileSystem = files ?? _fileSystem,
    });

    private static string? Code(RunEvent e) => e.Payload?["code"]?.GetValue<string>();

    private static string? Status(RunEvent e) => e.Payload?["status"]?.GetValue<string>();

    private StubForgeEngineHostFactory HostsWithAModel() => new()
    {
        BuildsHost = true,
        HostServices = services => services.AddSingleton<IFileSystemService>(_fileSystem),
    };

    /// <summary>A ready session planted outside the sessions folder, where a climbing slug would find it.</summary>
    private string PlantSessionOutside()
    {
        var planted = ForgeSession.Create(_outside, "planted", now: FixedNow, files: new ForgeFiles(_fileSystem));
        planted.SetStatus(ForgeSessionStatus.Ready);
        planted.SetState(ForgeState.Ready);
        planted.Save(FixedNow);
        return planted.Directory;
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("/etc")]
    [InlineData(" ")]
    public void ShouldRefuseASlug_ThatCouldReachOutsideTheSessionsFolder(string slug)
    {
        Assert.False(ForgeSession.IsSlug(slug));
    }

    [Theory]
    [InlineData("veille-fournisseurs")]
    [InlineData("forge-20260819-120000")]
    [InlineData("rapport..mensuel")]
    public void ShouldAcceptASlug_ThatNamesAFolderOfTheSessionsFolder(string slug)
    {
        Assert.True(ForgeSession.IsSlug(slug));
    }

    [Fact]
    public async Task ShouldNeverLoadASessionOutsideTheSessionsFolder_ByAClimbingOrRootedSlug()
    {
        var planted = PlantSessionOutside();
        var climbing = Path.GetRelativePath(ForgeSession.RootFor(_workspace), planted);
        Assert.StartsWith("..", climbing, StringComparison.Ordinal);
        var hosts = HostsWithAModel();
        var workshop = Workshop(hosts);
        var destination = Path.Combine(_root, "team");

        foreach (var slug in new[] { climbing, planted })
        {
            Assert.Null(workshop.ReadSession(slug));

            var resumed = await workshop.ComposeAsync(
                new ForgeComposeRequest { ResumeSlug = slug }, new ForgeConversation { Events = new FakeForgeEventSink(), User = new StubForgeUserChannel() },
                TestContext.Current.CancellationToken);
            var promoted = await workshop.PromoteAsync(
                new ForgePromoteRequest { Slug = slug, Destination = destination }, new ForgeConversation { Events = new FakeForgeEventSink() },
                TestContext.Current.CancellationToken);

            Assert.Equal(ForgeOutcome.ExitRefused, resumed.ExitCode);
            Assert.Contains("is not a forge session slug", resumed.Message, StringComparison.Ordinal);
            Assert.Equal(ForgeOutcome.ExitRefused, promoted.ExitCode);
            Assert.Contains("is not a forge session slug", promoted.Message, StringComparison.Ordinal);
        }

        // Nothing touched the planted session, and no team was written from it.
        Assert.Equal(0, hosts.CreateCalls);
        Assert.False(Directory.Exists(destination));
        Assert.False(Directory.Exists(Path.Combine(planted, "output")));
        Assert.True(ForgeSession.TryLoad(planted, out var reloaded, out _, new ForgeFiles(_fileSystem)));
        Assert.Equal("Ready", reloaded!.Document.Status);
    }

    [Fact]
    public async Task ShouldDeleteTheNewSession_AndNameNone_WhenARequiredCrewsDecisionIsUnavailable()
    {
        var hosts = HostsWithAModel();
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin", CrewDecision = ForgeCrewDecision.Required },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Null(outcome.Session);
        Assert.Equal(ForgeErrorCodes.DecisionUnavailable, Code(Assert.Single(events.Events, e => e.Kind == ForgeEventKinds.Error)));
        Assert.Equal(ForgeEventKinds.SessionFinished, events.Events[^1].Kind);
        Assert.Empty(Directory.EnumerateDirectories(ForgeSession.RootFor(_workspace)));
    }

    [Fact]
    public async Task ShouldDeleteTheNewSession_AndCloseTheStreamOnFailed_WhenTheHostHasNoLanguageModel()
    {
        var hosts = HostsWithAModel();
        hosts.LanguageModel = false;
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin" },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        // #532 point 8: a new session refused there never started; it goes, as the mount guard's does.
        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Null(outcome.Session);
        Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal(ForgeErrorCodes.LlmUnavailable, Code(events.Events[0]));
        Assert.Equal("failed", Status(events.Events[1]));
        Assert.Empty(Directory.EnumerateDirectories(ForgeSession.RootFor(_workspace)));
        Assert.True(Assert.Single(hosts.Built).Disposed);
    }

    [Fact]
    public async Task ShouldKeepTheResumedSession_AndCloseTheStreamOnItsStatus_WhenTheHostHasNoLanguageModel()
    {
        var session = ForgeSession.Create(_workspace, "un besoin", now: FixedNow, files: new ForgeFiles(_fileSystem));
        var hosts = HostsWithAModel();
        hosts.LanguageModel = false;
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).ComposeAsync(
            new ForgeComposeRequest { ResumeSlug = session.Slug },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Equal(session.Slug, outcome.Session?.Slug);
        Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal(ForgeErrorCodes.LlmUnavailable, Code(events.Events[0]));
        Assert.True(events.Events[0].Payload!["recoverable"]!.GetValue<bool>());
        Assert.Equal("paused", Status(events.Events[1]));
        Assert.True(Directory.Exists(session.Directory));
    }

    public static TheoryData<string> NotSlugs =>
    [
        ".. ",
        "...",
        "a/..",
        "/tmp",
        "C:x",
        "a\0b",
        " ",
        "",
        "equipe.",
    ];

    [Theory]
    [MemberData(nameof(NotSlugs))]
    public async Task ShouldRefuseASlugThatNamesNoSessionFolder_OnEveryEntryPoint_AndCloseTheStream(string slug)
    {
        var hosts = HostsWithAModel();
        var workshop = Workshop(hosts);
        var destination = Path.Combine(_root, "team");
        var resumeEvents = new FakeForgeEventSink();
        var adoptEvents = new FakeForgeEventSink();
        var promoteEvents = new FakeForgeEventSink();

        Assert.False(ForgeSession.IsSlug(slug));
        Assert.Null(workshop.ReadSession(slug));
        var resumed = await workshop.ComposeAsync(
            new ForgeComposeRequest { ResumeSlug = slug },
            new ForgeConversation { Events = resumeEvents, User = new StubForgeUserChannel() }, TestContext.Current.CancellationToken);
        var adopted = await workshop.ComposeAsync(
            new ForgeComposeRequest { ResumeSlug = slug, Adopt = true },
            new ForgeConversation { Events = adoptEvents }, TestContext.Current.CancellationToken);
        var promoted = await workshop.PromoteAsync(
            new ForgePromoteRequest { Slug = slug, Destination = destination },
            new ForgeConversation { Events = promoteEvents }, TestContext.Current.CancellationToken);

        foreach (var (outcome, events) in new[] { (resumed, resumeEvents), (adopted, adoptEvents), (promoted, promoteEvents) })
        {
            Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
            Assert.Null(outcome.Session);
            Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
            Assert.Equal(ForgeErrorCodes.SessionUnknown, Code(events.Events[0]));
            Assert.Equal("failed", Status(events.Events[1]));
        }

        Assert.Equal(0, hosts.CreateCalls);
        Assert.False(Directory.Exists(destination));
        Assert.False(Directory.Exists(ForgeSession.RootFor(_workspace)));
    }

    [Fact]
    public void ShouldKeepASlugsFolder_ADirectChildOfTheSessionsFolder()
    {
        var root = ForgeSession.RootFor(_workspace);

        Assert.True(ForgeSession.IsDirectChild(root, "equipe"));
        Assert.False(ForgeSession.IsDirectChild(root, ".."));
        Assert.False(ForgeSession.IsDirectChild(root, "a/.."));
        Assert.False(ForgeSession.IsDirectChild(root, "a/b"));
        Assert.False(ForgeSession.IsDirectChild(root, _outside));
    }

    [Fact]
    public async Task ShouldRefuseEveryInvalidRequest_WithAnErrorAndAClose_BeforeAnythingIsWritten()
    {
        var hosts = HostsWithAModel();
        var workshop = Workshop(hosts);
        var requests = new[]
        {
            new ForgeComposeRequest { Need = "un besoin", Format = "pdf" },
            new ForgeComposeRequest { Need = "un besoin", CrewDecision = "sometimes" },
            new ForgeComposeRequest { Need = "un besoin", ReadDirectory = Path.Combine(_workspace, "absent") },
            new ForgeComposeRequest { Adopt = true },
        };

        foreach (var request in requests)
        {
            var events = new FakeForgeEventSink();
            var outcome = await workshop.ComposeAsync(
                request, new ForgeConversation { Events = events, User = new StubForgeUserChannel() }, TestContext.Current.CancellationToken);

            Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
            Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
            Assert.Equal(ForgeErrorCodes.RequestInvalid, Code(events.Events[0]));
            Assert.Equal("failed", Status(events.Events[1]));
        }

        Assert.Equal(0, hosts.CreateCalls);
        Assert.False(Directory.Exists(ForgeSession.RootFor(_workspace)));
    }

    [Fact]
    public async Task ShouldRefuseAPromotionOfASessionNotReady_WithAnErrorAndACloseOnItsStatus()
    {
        var session = ForgeSession.Create(_workspace, "pas prete", now: FixedNow, files: new ForgeFiles(_fileSystem));
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(new StubForgeEngineHostFactory()).PromoteAsync(
            new ForgePromoteRequest { Slug = session.Slug, Destination = Path.Combine(_root, "team") },
            new ForgeConversation { Events = events }, TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal(ForgeErrorCodes.InvalidState, Code(events.Events[0]));
        Assert.Equal("paused", Status(events.Events[1]));
    }

    /// <summary>#532 point 3: a path refused on the way of a new cycle - here its output folder - closes the stream
    /// on the one writer, and the session that never started is gone.</summary>
    [Fact]
    public async Task ShouldDeleteTheNewSession_AndCloseTheStream_WhenAPathIsRefusedOnTheWay()
    {
        var files = new StubFileSystemService(_fileSystem) { Refuses = path => path.EndsWith("/" + TestStage.OutputDirectoryName, StringComparison.Ordinal) };
        var hosts = HostsWithAModel();
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts, files: files).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin" },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.NotEmpty(files.Refused);
        Assert.Null(outcome.Session);
        Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal([1, 2], events.Events.Select(e => e.Seq).ToArray());
        Assert.Equal(ForgeErrorCodes.PathOutside, Code(events.Events[0]));
        Assert.Equal("failed", Status(events.Events[1]));
        Assert.Empty(Directory.EnumerateDirectories(ForgeSession.RootFor(_workspace)));
    }

    [Fact]
    public async Task ShouldKeepTheResumedSession_AndCloseOnItsStatus_WhenAPathIsRefusedOnTheWay()
    {
        var session = ForgeSession.Create(_workspace, "un besoin", now: FixedNow, files: new ForgeFiles(_fileSystem));
        var files = new StubFileSystemService(_fileSystem) { Refuses = path => path.EndsWith("/" + TestStage.OutputDirectoryName, StringComparison.Ordinal) };
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(HostsWithAModel(), files: files).ComposeAsync(
            new ForgeComposeRequest { ResumeSlug = session.Slug },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Equal(session.Slug, outcome.Session?.Slug);
        Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal(ForgeErrorCodes.PathOutside, Code(events.Events[0]));
        Assert.Equal("paused", Status(events.Events[1]));
        Assert.True(File.Exists(Path.Combine(session.Directory, ForgeSession.SessionFileName)));
    }

    /// <summary>#532 point 3: a cycle cancelled after session.started closes its stream on the status the session
    /// keeps, exit 130, numbered on from what the call already emitted.</summary>
    [Fact]
    public async Task ShouldCloseTheStreamOnTheSessionsStatus_WhenACycleIsInterruptedAfterItStarted()
    {
        var session = ForgeSession.Create(_workspace, "un besoin", now: FixedNow, files: new ForgeFiles(_fileSystem));
        session.SetState(ForgeState.Test);
        session.Save(FixedNow);
        var events = new FakeForgeEventSink();

        // The person's channel closes while the amended blueprint is awaited: an interruption.
        var outcome = await Workshop(HostsWithAModel()).ComposeAsync(
            new ForgeComposeRequest { ResumeSlug = session.Slug, Edit = true },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitCancelled, outcome.ExitCode);
        Assert.Equal([ForgeEventKinds.SessionStarted, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal([1, 2], events.Events.Select(e => e.Seq).ToArray());
        Assert.Equal("paused", Status(events.Events[1]));
        Assert.Equal(ForgeOutcome.ExitCancelled, events.Events[1].Payload!["exitCode"]!.GetValue<int>());
    }

    /// <summary>#532 point 4: a path refused in the middle of a reopen, a promotion or a schedule check closes the
    /// operation's stream with its error, never a notice alone.</summary>
    [Fact]
    public async Task ShouldCloseTheStreamWithAnError_WhenAPathIsRefusedInTheMiddleOfAnOfflineOperation()
    {
        var team = Directory.CreateDirectory(Path.Combine(_workspace, "team")).FullName;
        var ready = ForgeSession.Create(_workspace, "prete", now: FixedNow, files: new ForgeFiles(_fileSystem));
        ready.SetStatus(ForgeSessionStatus.Ready);
        ready.SetState(ForgeState.Ready);
        ready.Save(FixedNow);
        var teamVirtual = _fileSystem.ToVirtualPath(team)!;
        var sessionVirtual = _fileSystem.ToVirtualPath(ready.Directory)!;
        var files = new StubFileSystemService(_fileSystem)
        {
            Refuses = path => path.StartsWith(teamVirtual + "/", StringComparison.Ordinal)
                || path.StartsWith(sessionVirtual + "/", StringComparison.Ordinal),
        };
        var workshop = Workshop(new StubForgeEngineHostFactory(), files: files);
        var reopenEvents = new FakeForgeEventSink();
        var promoteEvents = new FakeForgeEventSink();
        var scheduleEvents = new FakeForgeEventSink();

        var reopened = await workshop.ReopenAsync(team, new ForgeConversation { Events = reopenEvents }, TestContext.Current.CancellationToken);
        var promoted = await workshop.PromoteAsync(
            new ForgePromoteRequest { Slug = ready.Slug, Destination = Path.Combine(_root, "shipped") },
            new ForgeConversation { Events = promoteEvents }, TestContext.Current.CancellationToken);
        // The schedule verbs read a folder's records tolerantly: the refusal they meet is the team folder's own.
        var scheduleFiles = new StubFileSystemService(_fileSystem) { Refuses = path => path == teamVirtual };
        var scheduled = await Workshop(new StubForgeEngineHostFactory(), files: scheduleFiles).ScheduleAsync(
            team, ForgeScheduleAction.Check, new ForgeConversation { Events = scheduleEvents }, TestContext.Current.CancellationToken);

        Assert.NotEmpty(files.Refused);
        foreach (var (outcome, events) in new[] { (reopened, reopenEvents), (promoted, promoteEvents) })
        {
            Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
            Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
            Assert.Equal(ForgeErrorCodes.PathOutside, Code(events.Events[0]));
            Assert.Equal("failed", Status(events.Events[1]));
        }

        // A schedule's stream has no session: it ends with its one terminal error.
        Assert.Equal(ForgeOutcome.ExitRefused, scheduled.ExitCode);
        var error = Assert.Single(scheduleEvents.Events);
        Assert.Equal(ForgeErrorCodes.PathOutside, Code(error));
        Assert.True(error.Payload!["terminal"]!.GetValue<bool>());
        Assert.False(Directory.Exists(Path.Combine(_root, "shipped")));
    }

    /// <summary>A path refused in the middle of a schedule or a rename: on a terminal the one notice, as in 1.5.0,
    /// never a rendered error besides; on a stream the error, and the notice.</summary>
    [Fact]
    public async Task ShouldSayARefusedPathOnce_OnATerminal_WhenAScheduleOrARenameMeetsIt()
    {
        var team = Directory.CreateDirectory(Path.Combine(_workspace, "team")).FullName;
        var teamVirtual = _fileSystem.ToVirtualPath(team)!;
        var files = new StubFileSystemService(_fileSystem) { Refuses = path => path == teamVirtual };
        var workshop = Workshop(new StubForgeEngineHostFactory(), files: files);
        var terminalEvents = new FakeForgeEventSink();
        var terminalNotices = new MockForgeNotices();
        var streamEvents = new FakeForgeEventSink();
        var streamNotices = new MockForgeNotices();

        var onTerminal = await workshop.ScheduleAsync(
            team, ForgeScheduleAction.Check,
            new ForgeConversation { Events = terminalEvents, Notices = terminalNotices, Terminal = new StringWriter() },
            TestContext.Current.CancellationToken);
        var onStream = await workshop.ScheduleAsync(
            team, ForgeScheduleAction.Check, new ForgeConversation { Events = streamEvents, Notices = streamNotices },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, onTerminal.ExitCode);
        Assert.Empty(terminalEvents.Events);
        Assert.Equal(onTerminal.Message, Assert.Single(terminalNotices.Messages));
        Assert.Equal(ForgeOutcome.ExitRefused, onStream.ExitCode);
        Assert.Equal(ForgeErrorCodes.PathOutside, Code(Assert.Single(streamEvents.Events)));
        Assert.Equal(onStream.Message, Assert.Single(streamNotices.Messages));
    }

    /// <summary>A reopen whose linked session cannot be pointed at the moved folder closes on the status that session
    /// keeps, never on failed: the session is there, untouched.</summary>
    [Fact]
    public async Task ShouldCloseOnTheSessionsStatus_WhenAReopenCannotSaveTheLinkedSession()
    {
        var plain = new ForgeFiles(_fileSystem);
        var session = ForgeSession.Create(_workspace, "prete", now: FixedNow, files: plain);
        session.SetStatus(ForgeSessionStatus.Ready);
        session.SetState(ForgeState.Ready);
        session.Save(FixedNow);
        var team = Directory.CreateDirectory(Path.Combine(_workspace, "moved-team")).FullName;
        // The folder carries the session's id and the session names no folder: rule R reads it as moved there.
        ForgeTeamRecord.Write(team, session, brief: null, FixedNow);
        var sessionFile = _fileSystem.ToVirtualPath(Path.Combine(session.Directory, ForgeSession.SessionFileName))!;
        var files = new StubFileSystemService(_fileSystem) { RefusesWrite = path => path == sessionFile };
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(new StubForgeEngineHostFactory(), files: files).ReopenAsync(
            team, new ForgeConversation { Events = events }, TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.NotEmpty(files.Refused);
        Assert.Equal(session.Slug, outcome.Session?.Slug);
        Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal(ForgeErrorCodes.PathOutside, Code(events.Events[0]));
        Assert.Equal("ready", Status(events.Events[1]));
    }

    /// <summary>A refusal the engine host reported itself still says the mounts it withdrew before, as warnings
    /// ahead of the close: <see cref="ForgeEngineHostRefusedException.MountWarnings"/> are always said.</summary>
    [Fact]
    public async Task ShouldSayTheMountWarnings_WhenTheHostReportedItsRefusalItself()
    {
        var hosts = new StubForgeEngineHostFactory
        {
            Refusal = new ForgeEngineHostRefusedException("refused") { Reported = true, MountWarnings = ["withdrawn /workspace"] },
        };
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin" },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Equal(
            [ForgeEventKinds.Warning, ForgeEventKinds.Error, ForgeEventKinds.SessionFinished],
            events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal(ForgeErrorCodes.MountAmbiguous, Code(events.Events[0]));
        Assert.Equal("withdrawn /workspace", events.Events[0].Payload!["message"]!.GetValue<string>());
        Assert.Equal(ForgeErrorCodes.SettingsRefused, Code(events.Events[1]));
    }

    [Fact]
    public async Task ShouldRefuseABlankNeedToRephrase_WithAnOutcome()
    {
        var hosts = HostsWithAModel();
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).RephraseAsync("  ", events, TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Equal(ForgeErrorCodes.RequestInvalid, outcome.ErrorCode);
        Assert.Null(outcome.Text);
        Assert.Equal(ForgeErrorCodes.RequestInvalid, Code(Assert.Single(events.Events)));
        Assert.Equal(0, hosts.CreateCalls);
    }

    [Fact]
    public async Task ShouldRefuseAndCloseTheStream_WhenReopenOrPromoteRunsOnAWorkspaceOutsideTheMounts()
    {
        var outsideWorkspace = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "orkeon-forge-unmounted-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var team = Directory.CreateDirectory(Path.Combine(_workspace, "team")).FullName;
            var workshop = Workshop(new StubForgeEngineHostFactory(), outsideWorkspace);
            var reopenEvents = new FakeForgeEventSink();
            var promoteEvents = new FakeForgeEventSink();
            var renameEvents = new FakeForgeEventSink();

            var reopened = await workshop.ReopenAsync(team, new ForgeConversation { Events = reopenEvents }, TestContext.Current.CancellationToken);
            var promoted = await workshop.PromoteAsync(
                new ForgePromoteRequest { Slug = "equipe", Destination = Path.Combine(_workspace, "out") },
                new ForgeConversation { Events = promoteEvents }, TestContext.Current.CancellationToken);
            var renamed = await workshop.RenameAsync(team, "autre", new ForgeConversation { Events = renameEvents }, TestContext.Current.CancellationToken);

            foreach (var (outcome, events) in new[] { (reopened, reopenEvents), (promoted, promoteEvents) })
            {
                Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
                Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
                Assert.Equal(ForgeErrorCodes.PathOutside, Code(events.Events[0]));
                Assert.Equal("failed", events.Events[1].Payload!["status"]!.GetValue<string>());
            }

            // A rename's stream ends with its one error, as every refused rename does.
            Assert.Equal(ForgeOutcome.ExitRefused, renamed.ExitCode);
            Assert.Equal(ForgeErrorCodes.PathOutside, Code(Assert.Single(renameEvents.Events)));
            Assert.True(Directory.Exists(team));
            Assert.False(Directory.Exists(ForgeSession.RootFor(outsideWorkspace)));
        }
        finally
        {
            Directory.Delete(outsideWorkspace, recursive: true);
        }
    }

    [Fact]
    public async Task ShouldEndWithExitFailedAndAnError_WhenTheRephraseHostThrows()
    {
        var hosts = new StubForgeEngineHostFactory { Refusal = new InvalidOperationException("the provider module crashed") };
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).RephraseAsync("un besoin", events, TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitFailed, outcome.ExitCode);
        Assert.Equal(ForgeErrorCodes.RephraseFailed, outcome.ErrorCode);
        Assert.Equal("the provider module crashed", outcome.Message);
        var error = Assert.Single(events.Events);
        Assert.Equal(ForgeEventKinds.Error, error.Kind);
        Assert.Equal(ForgeErrorCodes.RephraseFailed, Code(error));
    }

    /// <summary>A provider's own timeout is a failure, not the caller's cancellation: the token was never cancelled.</summary>
    [Fact]
    public async Task ShouldEndWithExitFailed_WhenTheRephraseTimesOutWithoutTheCallerCancelling()
    {
        var hosts = new StubForgeEngineHostFactory { Refusal = new TaskCanceledException("the provider timed out") };
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).RephraseAsync("un besoin", events, TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitFailed, outcome.ExitCode);
        Assert.Equal(ForgeErrorCodes.RephraseFailed, outcome.ErrorCode);
        Assert.Equal(ForgeErrorCodes.RephraseFailed, Code(Assert.Single(events.Events)));
    }

    [Fact]
    public async Task ShouldEndWithExitCancelled_WhenTheRephraseIsCancelled()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var hosts = HostsWithAModel();

        var outcome = await Workshop(hosts).RephraseAsync("un besoin", new FakeForgeEventSink(), cancelled.Token);

        Assert.Equal(ForgeOutcome.ExitCancelled, outcome.ExitCode);
        Assert.Equal(0, hosts.CreateCalls);
    }
}
