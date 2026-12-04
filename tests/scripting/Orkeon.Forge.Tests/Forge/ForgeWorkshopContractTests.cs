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

    private ForgeWorkshop Workshop(IForgeEngineHostFactory hosts, string? workspace = null) => new(new ForgeWorkshopOptions
    {
        Workspace = workspace ?? _workspace,
        EngineHosts = hosts,
        Clock = new FakeTimeProvider(),
        FileSystem = _fileSystem,
    });

    private static string? Code(RunEvent e) => e.Payload?["code"]?.GetValue<string>();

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
    public async Task ShouldKeepTheNewSessionResumable_AndCloseTheStream_WhenTheHostHasNoLanguageModel()
    {
        var hosts = HostsWithAModel();
        hosts.LanguageModel = false;
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin" },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Equal([ForgeEventKinds.Error, ForgeEventKinds.SessionFinished], events.Events.Select(e => e.Kind).ToArray());
        Assert.Equal(ForgeErrorCodes.LlmUnavailable, Code(events.Events[0]));
        Assert.True(events.Events[0].Payload!["recoverable"]!.GetValue<bool>());
        Assert.Equal("paused", events.Events[1].Payload!["status"]!.GetValue<string>());
        var kept = Assert.Single(ForgeSession.List(_workspace, new ForgeFiles(_fileSystem)));
        Assert.Equal(kept.Document.Slug, outcome.Session?.Slug);
        Assert.True(Assert.Single(hosts.Built).Disposed);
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
