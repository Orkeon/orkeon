using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Domain.FileSystem;
using Orkeon.Forge;
using Orkeon.Forge.Tests.Doubles;
using Orkeon.Infrastructure.FileSystem;

namespace Orkeon.Forge.Tests.Forge;

/// <summary>
/// #526, point 5: the forge reads and writes through the host's <see cref="IFileSystemService"/>
/// (<see cref="ForgeWorkshopOptions.FileSystem"/>). A workshop on a file system that mounts only one folder works in
/// that folder and refuses every other one; the paths it reports stay the host's physical paths.
/// </summary>
public sealed class ForgeWorkshopFileSystemTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "orkeon-forge-vfs-" + Guid.NewGuid().ToString("N"));
    private readonly string _mounted;
    private readonly string _outside;
    private readonly FileSystemRegistry _registry;
    private readonly FileSystemService _fileSystem;

    public ForgeWorkshopFileSystemTests()
    {
        _mounted = Directory.CreateDirectory(Path.Combine(_root, "mounted")).FullName;
        _outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        _registry = new FileSystemRegistry(
        [
            new FileSystemMount(_mounted, "/workspace", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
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

    private ForgeWorkshop Workshop(string workspace) => new(new ForgeWorkshopOptions
    {
        Workspace = workspace,
        EngineHosts = new StubForgeEngineHostFactory(),
        Clock = new FakeTimeProvider(),
        FileSystem = _fileSystem,
    });

    private static ForgeConversation Conversation(FakeForgeEventSink sink) => new() { Events = sink };

    [Fact]
    public void ShouldListAndReadSessions_WhenTheWorkspaceIsMounted()
    {
        var files = new ForgeFiles(_fileSystem);
        var first = ForgeSession.Create(_mounted, "Veille fournisseurs", now: FixedNow, files: files);
        var second = ForgeSession.Create(_mounted, "Rapport mensuel", now: FixedNow.AddMinutes(1), files: files);
        var recording = new RecordingFileSystemService(_fileSystem);
        var workshop = new ForgeWorkshop(new ForgeWorkshopOptions
        {
            Workspace = _mounted,
            EngineHosts = new StubForgeEngineHostFactory(),
            Clock = new FakeTimeProvider(),
            FileSystem = recording,
        });

        var sessions = workshop.ListSessions();
        var listed = recording.Calls.Count;
        var snapshot = workshop.ReadSession(first.Slug);

        Assert.Equal(["rapport-mensuel", "veille-fournisseurs"], sessions.Select(s => s.Slug).ToArray());
        Assert.NotNull(snapshot);
        Assert.Equal(first.Document.Id, snapshot.Summary.Id);
        // Both went through the file system the host gave, in its virtual paths.
        Assert.True(listed > 0);
        Assert.True(recording.Calls.Count > listed);
        Assert.Contains(recording.Calls, c => c.StartsWith("/workspace/", StringComparison.Ordinal) && c.EndsWith(ForgeSession.SessionFileName, StringComparison.Ordinal));
        // The session's identity is its physical folder, as the host knows it: never the virtual path.
        Assert.StartsWith(_mounted, second.Directory, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(second.Directory, ForgeSession.SessionFileName)));
        Assert.Null(workshop.ReadSession("absent"));
    }

    [Fact]
    public async Task ShouldRefuseThePromotion_AndCloseTheStream_WhenTheDestinationLiesOutsideTheMounts()
    {
        var session = ForgeSession.Create(_mounted, "Equipe prete", now: FixedNow, files: new ForgeFiles(_fileSystem));
        session.SetStatus(ForgeSessionStatus.Ready);
        session.SetState(ForgeState.Ready);
        session.Save(FixedNow);
        var destination = Path.Combine(_outside, "team");
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(_mounted).PromoteAsync(
            new ForgePromoteRequest { Slug = session.Document.Slug, Destination = destination },
            Conversation(events),
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Contains("outside the folders the forge's host gave it", outcome.Message, StringComparison.Ordinal);
        var kinds = events.Events.Select(e => e.Kind).ToList();
        Assert.Contains("error", kinds);
        Assert.Equal("session.finished", kinds[^1]);
        Assert.True(kinds.IndexOf("error") < kinds.Count - 1);
        Assert.Equal("FORGE-PROMOTE-FAILED", events.Events.First(e => e.Kind == "error").Payload!["code"]!.GetValue<string>());
        Assert.False(Directory.Exists(destination));
        Assert.True(ForgeSession.TryLoad(session.Directory, out var reloaded, out _, new ForgeFiles(_fileSystem)));
        Assert.Equal("Ready", reloaded!.Document.Status);
    }

    [Fact]
    public async Task ShouldRefuseTheCycle_WithAnError_WhenTheWorkspaceLiesOutsideTheMounts()
    {
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(_outside).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin" }, Conversation(events), TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Contains(events.Events, e => e.Kind == "error");
        Assert.Equal("session.finished", events.Events[^1].Kind);
        Assert.False(Directory.Exists(ForgeSession.RootFor(_outside)));
    }

    [Fact]
    public async Task ShouldRefuseTheCycle_WithAnError_WhenTheReadFolderLiesOutsideTheMounts()
    {
        var events = new FakeForgeEventSink();

        var outcome = await Workshop(_mounted).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin", ReadDirectory = _outside }, Conversation(events),
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Contains(events.Events, e => e.Kind == "error");
        Assert.Equal("session.finished", events.Events[^1].Kind);
        Assert.False(Directory.Exists(ForgeSession.RootFor(_mounted)));
    }

    /// <summary>
    /// #529: an access the host's file system refuses during the cycle - here a read folder behind a link out of its
    /// mount - is said on the stream, an error then «failed», not on stderr alone.
    /// </summary>
    [Fact]
    public async Task ShouldRefuseTheCycle_WithAnError_WhenTheReadFolderIsALinkOutOfItsMount()
    {
        var link = Path.Combine(_mounted, "linked");
        try
        {
            Directory.CreateSymbolicLink(link, _outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("symbolic links cannot be created here");
        }

        var events = new FakeForgeEventSink();

        var outcome = await Workshop(_mounted).ComposeAsync(
            new ForgeComposeRequest { Need = "un besoin", ReadDirectory = link }, Conversation(events),
            TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, outcome.ExitCode);
        Assert.Contains(events.Events, e => e.Kind == "error");
        Assert.Equal("session.finished", events.Events[^1].Kind);
    }

    [Fact]
    public void ShouldRefuseToList_WhenTheWorkspaceLiesOutsideTheMounts()
    {
        ForgeSession.Create(_outside, "hors champ", now: FixedNow);
        var workshop = Workshop(_outside);

        Assert.Throws<FileAccessDeniedException>(() => workshop.ListSessions());
        Assert.Throws<FileAccessDeniedException>(() => workshop.ReadSession("hors-champ"));
    }

    [Fact]
    public async Task ShouldRefuseWithAnOutcome_WhenATeamFolderLiesOutsideTheMounts()
    {
        var team = Directory.CreateDirectory(Path.Combine(_outside, "team")).FullName;
        await File.WriteAllTextAsync(Path.Combine(team, "team.json"), "{\"name\":\"team\"}", TestContext.Current.CancellationToken);
        var workshop = Workshop(_mounted);
        var renameEvents = new FakeForgeEventSink();
        var reopenEvents = new FakeForgeEventSink();

        var renamed = await workshop.RenameAsync(team, "Autre nom", Conversation(renameEvents), TestContext.Current.CancellationToken);
        var reopened = await workshop.ReopenAsync(team, Conversation(reopenEvents), TestContext.Current.CancellationToken);

        Assert.Equal(ForgeOutcome.ExitRefused, renamed.ExitCode);
        Assert.Contains("outside the folders the forge's host gave it", renamed.Message, StringComparison.Ordinal);
        Assert.Equal(ForgeOutcome.ExitRefused, reopened.ExitCode);
        Assert.Contains("outside the folders the forge's host gave it", reopened.Message, StringComparison.Ordinal);
        Assert.Contains(renameEvents.Events, e => e.Kind == "error");
        Assert.Contains(reopenEvents.Events, e => e.Kind == "error");
        Assert.True(Directory.Exists(team));
        Assert.False(Directory.Exists(Path.Combine(_outside, "autre-nom")));
        Assert.False(Directory.Exists(ForgeSession.RootFor(_mounted)));
    }

    [Fact]
    public void ShouldMapAPathUnderAMount_AndRefuseOneOutside()
    {
        var files = new ForgeFiles(_fileSystem);
        var inside = Path.Combine(_mounted, "notes", "a.txt");
        var outside = Path.Combine(_outside, "b.txt");

        Assert.Equal("/workspace/notes/a.txt", files.TryVirtual(inside));
        Assert.Null(files.TryVirtual(outside));
        Assert.Throws<FileAccessDeniedException>(() => files.Virtual(outside));
        Assert.Throws<FileAccessDeniedException>(() => files.WriteAllText(outside, "x"));
        Assert.False(File.Exists(outside));

        files.WriteAllText(inside, "bonjour");
        Assert.True(files.FileExists(inside));
        Assert.Equal("bonjour", files.ReadAllText(inside));
        Assert.Equal("bonjour", File.ReadAllText(inside));
    }

    [Fact]
    public void ShouldMoveADirectoryTree_AndRefuseADestinationThatExists()
    {
        var files = new ForgeFiles(_fileSystem);
        var source = Path.Combine(_mounted, "from");
        files.WriteAllText(Path.Combine(source, "a.txt"), "a");
        files.WriteAllText(Path.Combine(source, "sub", "b.txt"), "b");
        var target = Path.Combine(_mounted, "to");

        files.MoveDirectory(source, target);

        Assert.False(Directory.Exists(source));
        Assert.Equal("a", File.ReadAllText(Path.Combine(target, "a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(target, "sub", "b.txt")));
        Directory.CreateDirectory(source);
        Assert.Throws<IOException>(() => files.MoveDirectory(source, target));
    }
}
