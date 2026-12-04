using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Application.Runs;
using Orkeon.Domain.FileSystem;
using Orkeon.Forge;
using Orkeon.Forge.Tests.Doubles;
using Orkeon.Forge.UseCases;
using Orkeon.Infrastructure.FileSystem;
using Orkeon.Tests.Shared.Forge;

namespace Orkeon.Forge.Tests.UseCases;

/// <summary>
/// #536 point 4: a host's own catalogue on the workshop options (<see cref="ForgeWorkshopOptions.UseCases"/>) is the one a
/// composition's reference is an id of, and the one a resumed session finds its recorded reference in.
/// </summary>
public sealed class ForgeWorkshopUseCasesTests : IDisposable
{
    /// <summary>An id the host's fixture catalogue knows and the built-in one does not.</summary>
    private const string HostOnly = UseCaseFixtures.MailDigest;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "orkeon-forge-usecases-" + Guid.NewGuid().ToString("N"));
    private readonly FileSystemRegistry _registry;
    private readonly FileSystemService _fileSystem;

    public ForgeWorkshopUseCasesTests()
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

    private static UseCaseCatalog HostCatalog() =>
        UseCaseCatalog.Load(UseCaseFixtures.Files().With(UseCaseCatalog.ManifestPath, UseCaseFixtures.Manifest));

    private ForgeWorkshop Workshop(StubForgeEngineHostFactory hosts, UseCaseCatalog? useCases) => new(new ForgeWorkshopOptions
    {
        Workspace = _root,
        EngineHosts = hosts,
        Clock = new FakeTimeProvider(),
        FileSystem = _fileSystem,
        UseCases = useCases,
    });

    private static string? Code(RunEvent e) => e.Payload?["code"]?.GetValue<string>();

    [Fact]
    public void ShouldKnowTheHostOnlyIdInTheHostCatalogueOnly()
    {
        Assert.True(HostCatalog().TryGet(HostOnly, out _));
        Assert.False(UseCaseCatalog.Embedded.TryGet(HostOnly, out _));
    }

    [Fact]
    public async Task ShouldAcceptAReferenceOnlyTheHostCatalogueKnows_WhenTheOptionsNameIt()
    {
        var hosts = new StubForgeEngineHostFactory { Refusal = new ForgeEngineHostRefusedException("bad settings") };
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts, HostCatalog()).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin", Reference = HostOnly },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        // The reference passed: the cycle went on to ask for its engine host, whose refusal is what ends it.
        Assert.Equal(1, hosts.CreateCalls);
        Assert.Equal("FORGE-SETTINGS-REFUSED", Code(Assert.Single(events.Events, e => e.Kind == "error")));
        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
    }

    [Fact]
    public async Task ShouldRefuseTheSameReference_WhenTheOptionsNameNoCatalogue()
    {
        var hosts = new StubForgeEngineHostFactory();
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(hosts, useCases: null).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin", Reference = HostOnly },
            new ForgeConversation { Events = events, User = new StubForgeUserChannel() },
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Equal(UnknownUseCase.Message(HostOnly), outcome.Message);
        Assert.Equal(UseCaseErrorCodes.UnknownId, Code(Assert.Single(events.Events, e => e.Kind == "error")));
        Assert.Equal(0, hosts.CreateCalls);
        Assert.False(Directory.Exists(ForgeSession.RootFor(_root)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldResumeWithTheRecordedReference_OnlyWhenTheCatalogueStillKnowsIt(bool hostCatalogue)
    {
        var session = ForgeSession.Create(
            _root, "tri", now: new DateTimeOffset(2026, 9, 24, 10, 0, 0, TimeSpan.Zero),
            reference: new ForgeReferenceRecord { Id = HostOnly, Title = "Daily email digest" },
            files: new ForgeFiles(_fileSystem));
        session.Save(new DateTimeOffset(2026, 9, 24, 10, 0, 0, TimeSpan.Zero));
        var notices = new RecordingForgeNotices();
        var hosts = new StubForgeEngineHostFactory { Refusal = new ForgeEngineHostRefusedException("bad settings") };

        await Workshop(hosts, hostCatalogue ? HostCatalog() : null).ComposeAsync(
            new ForgeComposeRequest { ResumeSlug = session.Document.Slug },
            new ForgeConversation { Events = new FakeForgeEventSink(), User = new StubForgeUserChannel(), Notices = notices },
            TestContext.Current.CancellationToken);

        // The resume got as far as its engine host either way; only a catalogue that lost the id says so.
        Assert.Equal(1, hosts.CreateCalls);
        var gone = notices.Messages.Where(m => m.Contains("no longer in the catalogue", StringComparison.Ordinal)).ToList();
        if (hostCatalogue)
            Assert.Empty(gone);
        else
            Assert.Equal(
                $"the use case '{HostOnly}' this session was composed from is no longer in the catalogue — the team is composed without it.",
                Assert.Single(gone));
    }
}
