using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Application.Runs;
using Orkeon.Domain.FileSystem;
using Orkeon.Forge;
using Orkeon.Forge.Tests.Doubles;
using Orkeon.Infrastructure.FileSystem;

namespace Orkeon.Forge.Tests.Forge;

/// <summary>
/// The workshop's public surface (#526, review of PR #527): how a cycle ends when its engine host refuses, or when the
/// person's channel is missing; what the json-lines sink writes; what a session snapshot carries; how an operation
/// ends when it is cancelled.
/// </summary>
public sealed class ForgeWorkshopTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "orkeon-forge-workshop-" + Guid.NewGuid().ToString("N"));
    private readonly FileSystemRegistry _registry;
    private readonly FileSystemService _fileSystem;

    public ForgeWorkshopTests()
    {
        Directory.CreateDirectory(_root);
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

    private ForgeWorkshop Workshop(StubForgeEngineHostFactory hosts) => new(new ForgeWorkshopOptions
    {
        Workspace = _root,
        EngineHosts = hosts,
        Clock = new FakeTimeProvider(),
        FileSystem = _fileSystem,
    });

    private static string? Code(RunEvent e) => e.Payload?["code"]?.GetValue<string>();

    [Fact]
    public async Task ShouldCloseTheStreamWithTheSettingsError_WhenTheHostAlreadyReportedItsRefusal()
    {
        var hosts = new StubForgeEngineHostFactory { Refusal = new ForgeEngineHostRefusedException("reported") { Reported = true } };
        var events = new FakeForgeEventSink();
        var notices = new RecordingForgeNotices();

        var outcome = await Workshop(hosts).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin" },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel(), Notices = notices },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Equal(1, hosts.CreateCalls);
        // #532 point 8: the stream says why and closes on «failed», and the new session that never started is gone.
        Assert.Equal(["error", "session.finished"], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal([1, 2], events.Events.Select(e => e.Seq).ToArray());
        Assert.Equal("FORGE-SETTINGS-REFUSED", Code(events.Events[0]));
        Assert.Equal("reported", events.Events[0].Payload!["message"]!.GetValue<string>());
        Assert.Equal("failed", events.Events[1].Payload!["status"]!.GetValue<string>());
        Assert.Empty(notices.Messages);
        Assert.Null(outcome.Session);
        Assert.Empty(Directory.EnumerateDirectories(ForgeSession.RootFor(_root)));
    }

    [Fact]
    public async Task ShouldSayNothingMoreOnATerminal_WhenTheHostAlreadyReportedItsRefusal()
    {
        var hosts = new StubForgeEngineHostFactory { Refusal = new ForgeEngineHostRefusedException("reported") { Reported = true } };
        var events = new FakeForgeEventSink();
        var notices = new RecordingForgeNotices();
        using var terminal = new StringWriter();

        var outcome = await Workshop(hosts).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin" },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel(), Notices = notices, Terminal = terminal },
            TestContext.Current.CancellationToken);

        // The host already told the person: the reason is never said twice.
        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Empty(events.Events);
        Assert.Empty(notices.Messages);
        Assert.Empty(terminal.ToString());
    }

    [Fact]
    public async Task ShouldEndWithExitRefusedAndTheSettingsError_WhenTheHostRefusesItsSettings()
    {
        var hosts = new StubForgeEngineHostFactory { Refusal = new ForgeEngineHostRefusedException("bad settings") };
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin" }, new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        var error = Assert.Single(events.Events, e => e.Kind == "error");
        Assert.Equal("FORGE-SETTINGS-REFUSED", Code(error));
        Assert.Equal("session.finished", events.Events[^1].Kind);
    }

    [Fact]
    public async Task ShouldAnnounceTheMountWarnings_BeforeTheSettingsError_WhenTheHostRefusesItsSettings()
    {
        var hosts = new StubForgeEngineHostFactory
        {
            Refusal = new ForgeEngineHostRefusedException("bad settings") { MountWarnings = ["first withdrawn", "second withdrawn"] },
        };
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin" }, new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Equal(["warning", "warning", "error", "session.finished"], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal("FORGE-MOUNT-AMBIGUOUS", Code(events.Events[0]));
        Assert.Equal("first withdrawn", events.Events[0].Payload!["message"]!.GetValue<string>());
        Assert.Equal("second withdrawn", events.Events[1].Payload!["message"]!.GetValue<string>());
        Assert.Equal("FORGE-SETTINGS-REFUSED", Code(events.Events[2]));
    }

    [Fact]
    public async Task ShouldRefuseBeforeAnythingIsWritten_WhenACycleHasNoUserChannel()
    {
        var hosts = new StubForgeEngineHostFactory
        {
            BuildsHost = true,
            HostServices = services => services.AddSingleton<IFileSystemService>(_fileSystem),
        };
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin" }, new ForgeConversation { Events = events },
            TestContext.Current.CancellationToken);

        // #532 point 2: exit 1, no host built, no session folder left; the stream says why and closes on «failed».
        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Contains("ForgeConversation.User", outcome.Message, StringComparison.Ordinal);
        Assert.Equal(0, hosts.CreateCalls);
        Assert.Equal(["error", "session.finished"], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal("FORGE-REQUEST-INVALID", Code(events.Events[0]));
        Assert.True(events.Events[0].Payload!["terminal"]!.GetValue<bool>());
        Assert.Equal("failed", events.Events[1].Payload!["status"]!.GetValue<string>());
        Assert.Equal(1, events.Events[1].Payload!["exitCode"]!.GetValue<int>());
        Assert.False(Directory.Exists(ForgeSession.RootFor(_root)));
    }

    [Fact]
    public void ShouldWriteOneWireLinePerEvent_InTheJsonLinesSink()
    {
        using var output = new StringWriter();
        var sink = new JsonLinesForgeEventSink(output);
        var first = new RunEvent { Kind = "warning", Seq = 1, Timestamp = FixedNow, Payload = new JsonObject { ["code"] = "X" } };
        var second = new RunEvent { Kind = "session.finished", Seq = 2, Timestamp = FixedNow };

        sink.Publish(first);
        sink.Publish(second);

        var nl = output.NewLine;
        Assert.Equal(RunEventWire.Serialize(first) + nl + RunEventWire.Serialize(second) + nl, output.ToString());
    }

    [Fact]
    public void ShouldCarryTheTranscriptAndTheBudget_OfASessionWrittenToDisk()
    {
        var session = ForgeSession.Create(
            _root, "Veille", now: FixedNow,
            budget: new ForgeBudget { MaxIterations = 4, MaxTokens = 9000, MaxWallSeconds = 60, ConsumedIterations = 2, ConsumedTokens = 1234 },
            files: new ForgeFiles(_fileSystem));
        session.AppendTranscript("user", "bonjour", FixedNow);
        session.AppendTranscript("assistant", "que voulez-vous ?", FixedNow.AddSeconds(1));
        session.Save(FixedNow);

        var snapshot = Workshop(new StubForgeEngineHostFactory()).ReadSession(session.Document.Slug);

        Assert.NotNull(snapshot);
        Assert.Equal(["user", "assistant"], snapshot.Transcript.Select(t => t.Role).ToArray());
        Assert.Equal(["bonjour", "que voulez-vous ?"], snapshot.Transcript.Select(t => t.Text).ToArray());
        Assert.Equal(4, snapshot.Budget.MaxIterations);
        Assert.Equal(9000, snapshot.Budget.MaxTokens);
        Assert.Equal(60, snapshot.Budget.MaxWallSeconds);
        Assert.Equal(2, snapshot.Budget.ConsumedIterations);
        Assert.Equal(1234, snapshot.Budget.ConsumedTokens);
    }

    [Fact]
    public async Task ShouldEndWithExitCancelled_WhenAnOfflineOperationIsCancelled()
    {
        var team = Directory.CreateDirectory(Path.Combine(_root, "team")).FullName;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var workshop = Workshop(new StubForgeEngineHostFactory());
        ForgeConversation Io() => new() { Events = new FakeForgeEventSink() };

        var reopened = await workshop.ReopenAsync(team, Io(), cancelled.Token);
        var renamed = await workshop.RenameAsync(team, "autre", Io(), cancelled.Token);
        var scheduled = await workshop.ScheduleAsync(team, ForgeScheduleAction.Check, Io(), cancelled.Token);
        var promoted = await workshop.PromoteAsync(new ForgePromoteRequest { Slug = "absent", Destination = team }, Io(), cancelled.Token);

        Assert.Equal(ForgeOutcome.ExitCancelled, reopened.ExitCode);
        Assert.Equal(ForgeOutcome.ExitCancelled, renamed.ExitCode);
        Assert.Equal(ForgeOutcome.ExitCancelled, scheduled.ExitCode);
        Assert.Equal(ForgeOutcome.ExitCancelled, promoted.ExitCode);
        Assert.True(Directory.Exists(team));
    }
}
