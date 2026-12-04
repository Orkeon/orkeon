using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Domain.FileSystem;
using Orkeon.Forge;
using Orkeon.Forge.Tests.Doubles;
using Orkeon.Infrastructure.FileSystem;

namespace Orkeon.Forge.Tests.Forge;

/// <summary>
/// The forge's file facade (#526, review of PR #527): a folder rename is one atomic rename that never walks into a
/// link, a refused right is never read as an absent file, a host-roots facade grows to a root it did not know, and a
/// file pattern matches as the platform's file system does.
/// </summary>
public sealed class ForgeFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "orkeon-forge-files-" + Guid.NewGuid().ToString("N"));
    private readonly string _mounted;
    private readonly List<FileSystemRegistry> _registries = [];

    public ForgeFilesTests()
    {
        _mounted = Directory.CreateDirectory(Path.Combine(_root, "mounted")).FullName;
    }

    public void Dispose()
    {
        foreach (var registry in _registries)
            registry.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private ForgeFiles Files(params SubPathOverride[] overrides)
    {
        var registry = new FileSystemRegistry(
        [
            new FileSystemMount(_mounted, "/workspace", FileAccessRights.ReadWrite, overrides, MountVisibility.Internal),
        ]);
        _registries.Add(registry);
        return new ForgeFiles(new FileSystemService(
            registry, new ForgeHostPathValidator(), NullLogger<FileSystemService>.Instance, scope: null, internalAccess: true));
    }

    private static bool TryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Windows without the symbolic-link privilege.
            return false;
        }
    }

    [Fact]
    public void ShouldRenameAFolderHoldingALink_AndKeepTheLinkALinkAndItsTargetUntouched()
    {
        var files = Files();
        var target = Directory.CreateDirectory(Path.Combine(_mounted, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(target, "kept.txt"), "kept");
        var source = Directory.CreateDirectory(Path.Combine(_mounted, "team")).FullName;
        File.WriteAllText(Path.Combine(source, "own.txt"), "own");
        Assert.SkipUnless(TryLink(Path.Combine(source, "data"), target), "symbolic links cannot be created here");
        var destination = Path.Combine(_mounted, "renamed");

        files.MoveDirectory(source, destination);

        Assert.False(Directory.Exists(source));
        Assert.Equal("own", File.ReadAllText(Path.Combine(destination, "own.txt")));
        var link = new DirectoryInfo(Path.Combine(destination, "data"));
        Assert.NotNull(link.LinkTarget);
        Assert.Equal("kept", File.ReadAllText(Path.Combine(target, "kept.txt")));
        Assert.Equal(["kept.txt"], Directory.EnumerateFileSystemEntries(target).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public void ShouldRefuseTheRename_BeforeAnythingMoves_WhenTheSourceMayNotBeDeleted()
    {
        var files = Files(new SubPathOverride("team", FileAccessRights.ReadWriteNoDelete));
        var source = Path.Combine(_mounted, "team");
        files.WriteAllText(Path.Combine(source, "a.txt"), "a");
        files.WriteAllText(Path.Combine(source, "sub", "b.txt"), "b");
        var destination = Path.Combine(_mounted, "renamed");

        Assert.Throws<FileAccessDeniedException>(() => files.MoveDirectory(source, destination));

        Assert.Equal("a", File.ReadAllText(Path.Combine(source, "a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(source, "sub", "b.txt")));
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public void ShouldRefuseTheRename_BeforeAnythingMoves_WhenTheDestinationMayNotBeCreated()
    {
        var files = Files(new SubPathOverride("locked", FileAccessRights.Read));
        Directory.CreateDirectory(Path.Combine(_mounted, "locked"));
        var source = Path.Combine(_mounted, "team");
        files.WriteAllText(Path.Combine(source, "a.txt"), "a");
        var destination = Path.Combine(_mounted, "locked", "team");

        Assert.Throws<FileAccessDeniedException>(() => files.MoveDirectory(source, destination));

        Assert.Equal("a", File.ReadAllText(Path.Combine(source, "a.txt")));
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public void ShouldGrowAHostRootsFacade_ToARootItDidNotMount()
    {
        var first = Directory.CreateDirectory(Path.Combine(_root, "a")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root, "b")).FullName;
        var registry = new FileSystemRegistry(
        [
            new FileSystemMount(first, "/host/a", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
        ]);
        _registries.Add(registry);
        var files = new ForgeFiles(registry);
        var path = Path.Combine(second, "note.txt");
        File.WriteAllText(path, "grown");

        var mapped = files.TryVirtual(path);

        Assert.NotNull(mapped);
        Assert.StartsWith("/host/", mapped, StringComparison.Ordinal);
        Assert.Equal("grown", files.ReadAllText(path));
        Assert.Equal(mapped, files.TryVirtual(path));
    }

    /// <summary>Two host roots as <see cref="ForgeFiles.ForHost"/> mounts them on Windows (one per drive), one trust domain.</summary>
    private ForgeFiles HostRoots(string first, string second, FileAccessRights secondRights = FileAccessRights.ReadWrite)
    {
        var registry = new FileSystemRegistry(
        [
            new FileSystemMount(first, "/host/c", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
            new FileSystemMount(second, "/host/d", secondRights, visibility: MountVisibility.Internal),
        ])
        { MountsShareOneTrustDomain = true };
        _registries.Add(registry);
        return new ForgeFiles(registry);
    }

    /// <summary>Two drives, <c>c</c> holding the junction <c>Projects</c> to <c>d/Projects</c>, which holds <c>kept.txt</c>.</summary>
    private (string First, string Second, string Target, string Link) CrossDriveJunction()
    {
        var first = Directory.CreateDirectory(Path.Combine(_root, "c")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root, "d")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(second, "Projects")).FullName;
        File.WriteAllText(Path.Combine(target, "kept.txt"), "kept");
        var link = Path.Combine(first, "Projects");
        Assert.SkipUnless(TryLink(link, target), "symbolic links cannot be created here");
        return (first, second, target, link);
    }

    /// <summary>
    /// #529: on Windows each drive is its own mount, and a folder behind a junction to another drive was refused as a
    /// link out of its mount. Two mounts and a link from one into the other reproduce it on any system: the host's
    /// roots are one trust domain, so the folder is read, written and listed through the link; deleting the link itself
    /// removes the link and never reaches what it leads to.
    /// </summary>
    [Fact]
    public void ShouldReachAFolderBehindALinkIntoAnotherMount_ThroughThatMount()
    {
        var (first, second, target, link) = CrossDriveJunction();
        var files = HostRoots(first, second);

        Assert.True(files.DirectoryExists(link));
        Assert.Equal("kept", files.ReadAllText(Path.Combine(link, "kept.txt")));
        files.WriteAllText(Path.Combine(link, "team", "FORGE.md"), "card");
        Assert.Equal("card", File.ReadAllText(Path.Combine(target, "team", "FORGE.md")));
        Assert.Equal(
            ["kept.txt"],
            files.EnumerateFiles(link).Select(Path.GetFileName).ToArray());
        files.MoveFile(Path.Combine(link, "team", "FORGE.md"), Path.Combine(link, "team", "MOVED.md"));
        Assert.True(File.Exists(Path.Combine(target, "team", "MOVED.md")));
        files.DeleteFile(Path.Combine(link, "kept.txt"));
        Assert.False(File.Exists(Path.Combine(target, "kept.txt")));

        // Deleting the link deletes the link, as Directory.Delete did: what it leads to is untouched.
        files.DeleteDirectory(link);
        Assert.False(Directory.Exists(link));
        Assert.Null(new FileInfo(link).LinkTarget);
        Assert.True(File.Exists(Path.Combine(target, "team", "MOVED.md")));
    }

    /// <summary>
    /// #529: a link is acted on as a link across mounts - a trailing separator included - as System.IO did: a deletion
    /// removes the link, a move moves the link, a folder holding one moves whole; what they lead to never moves.
    /// </summary>
    [Fact]
    public void ShouldActOnTheLinkItself_WhenItLeadsIntoAnotherMount()
    {
        var (first, second, target, link) = CrossDriveJunction();
        var files = HostRoots(first, second);
        var fileLink = Path.Combine(first, "kept.lnk");
        File.CreateSymbolicLink(fileLink, Path.Combine(target, "kept.txt"));

        // A move of a file link moves the link.
        var movedFileLink = Path.Combine(first, "session", "kept.lnk");
        files.MoveFile(fileLink, movedFileLink);
        Assert.NotNull(new FileInfo(movedFileLink).LinkTarget);
        Assert.Equal("kept", File.ReadAllText(Path.Combine(target, "kept.txt")));

        // A folder holding a link into the other mount moves whole, the link still a link (a session folder promoted).
        var session = Path.Combine(first, "session");
        var team = Path.Combine(first, "team");
        files.MoveDirectory(session, team);
        Assert.NotNull(new FileInfo(Path.Combine(team, "kept.lnk")).LinkTarget);

        // A junction moved as an entry of a folder (MoveSessionFolders) moves the junction.
        var movedLink = Path.Combine(team, "Projects");
        files.MoveDirectory(link, movedLink);
        Assert.NotNull(new DirectoryInfo(movedLink).LinkTarget);
        Assert.False(Directory.Exists(link));
        Assert.Equal(["kept.txt"], Directory.EnumerateFileSystemEntries(target).Select(Path.GetFileName).ToArray());

        // A trailing separator still addresses the link: deleting it removes the link alone.
        files.DeleteDirectory(movedLink + Path.DirectorySeparatorChar);
        Assert.False(Directory.Exists(movedLink));
        Assert.Null(new FileInfo(movedLink).LinkTarget);
        files.DeleteFile(Path.Combine(team, "kept.lnk"));
        Assert.Null(new FileInfo(Path.Combine(team, "kept.lnk")).LinkTarget);
        Assert.Equal("kept", File.ReadAllText(Path.Combine(target, "kept.txt")));
    }

    /// <summary>#529: a link from a writable root into a read-only one reads through, and never writes there.</summary>
    [Fact]
    public void ShouldNeverWriteThroughALinkIntoAReadOnlyMount()
    {
        var (first, second, target, link) = CrossDriveJunction();
        var files = HostRoots(first, second, FileAccessRights.ReadOnly);

        Assert.Equal("kept", files.ReadAllText(Path.Combine(link, "kept.txt")));
        Assert.Throws<FileAccessDeniedException>(() => files.WriteAllText(Path.Combine(link, "kept.txt"), "changed"));
        Assert.Throws<FileAccessDeniedException>(() => files.WriteAllText(Path.Combine(link, "new.txt"), "new"));
        Assert.Throws<FileAccessDeniedException>(() => files.DeleteFile(Path.Combine(link, "kept.txt")));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(target, "kept.txt")));
        Assert.False(File.Exists(Path.Combine(target, "new.txt")));
    }

    /// <summary>
    /// #529: only the forge's own file system over the host's roots follows a link across mounts; a file system a host
    /// gave keeps its registry's boundary, so a link from one of its mounts into another is refused there.
    /// </summary>
    [Fact]
    public void ShouldNeverFollowALinkAcrossMounts_ForAFileSystemAHostGave()
    {
        var (first, second, _, link) = CrossDriveJunction();
        var registry = new FileSystemRegistry(
        [
            new FileSystemMount(first, "/c", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
            new FileSystemMount(second, "/d", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
        ]);
        _registries.Add(registry);
        var given = new ForgeFiles(new FileSystemService(
            registry, new ForgeHostPathValidator(), NullLogger<FileSystemService>.Instance, scope: null, internalAccess: true));

        Assert.True(ForgeFiles.ForHost().FollowsLinksAcrossMounts);
        Assert.False(given.FollowsLinksAcrossMounts);
        Assert.False(registry.MountsShareOneTrustDomain);
        Assert.Throws<FileAccessDeniedException>(() => given.ReadAllText(Path.Combine(link, "kept.txt")));
        Assert.Throws<FileAccessDeniedException>(() => given.DirectoryExists(link));
    }

    /// <summary>
    /// #533 point 1: a dangling link stands there, as <c>File.Exists</c> said on Unix - a name the forge picks never
    /// takes it, a move never lands on it - and it moves as a link rather than aborting the move.
    /// </summary>
    [Fact]
    public void ShouldSeeADanglingLink_AndMoveItAsALink()
    {
        var files = Files();
        var link = Path.Combine(_mounted, "dangling");
        try
        {
            File.CreateSymbolicLink(link, Path.Combine(_mounted, "gone.txt"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("symbolic links cannot be created here");
        }

        Assert.True(files.Exists(link));
        Assert.False(files.FileExists(link));
        Assert.False(files.DirectoryExists(link));

        var moved = Path.Combine(_mounted, "team", "dangling");
        files.MoveFile(link, moved);

        Assert.NotNull(new FileInfo(moved).LinkTarget);
        Assert.False(File.Exists(link) || Directory.Exists(link) || new FileInfo(link).LinkTarget is not null);
    }

    /// <summary>
    /// #533 point 2: a move without overwrite refuses a destination created after it looked, as
    /// <c>File.Move</c> did - the file there is never replaced.
    /// </summary>
    [Fact]
    public void ShouldRefuseAMoveOntoAFileCreatedMeanwhile_AndKeepIt()
    {
        var registry = new FileSystemRegistry(
        [
            new FileSystemMount(_mounted, "/workspace", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
        ]);
        _registries.Add(registry);
        var recording = new RecordingFileSystemService(new FileSystemService(
            registry, new ForgeHostPathValidator(), NullLogger<FileSystemService>.Instance, scope: null, internalAccess: true));
        var files = new ForgeFiles(recording);
        var source = Path.Combine(_mounted, "result.txt");
        File.WriteAllText(source, "forge");
        var destination = Path.Combine(_mounted, "team", "result.txt");
        // Someone writes the destination between the forge's look and its move.
        recording.BeforeCreateDirectory = _ =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, "theirs");
        };

        Assert.ThrowsAny<IOException>(() => files.MoveFile(source, destination));

        Assert.Equal("theirs", File.ReadAllText(destination));
        Assert.Equal("forge", File.ReadAllText(source));
    }

    /// <summary>
    /// #533 point 4: a path System.IO answered for is answered, never thrown on - blank, with a NUL, longer than the
    /// host takes, or a loop of links (there, as <c>File.Exists</c> says, but neither a file nor a folder).
    /// </summary>
    [Fact]
    public void ShouldAnswerForAMalformedPathOrALoop_InsteadOfThrowing()
    {
        var files = Files();
        string[] malformed = ["   ", Path.Combine(_mounted, "a\0b"), Path.Combine(_mounted, new string('x', ForgeHostPathValidator.MaxPathLength + 1))];
        foreach (var path in malformed)
        {
            Assert.False(files.Exists(path));
            Assert.False(files.DirectoryExists(path));
        }

        var loop = Path.Combine(_mounted, "loop");
        try
        {
            File.CreateSymbolicLink(loop, loop);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("symbolic links cannot be created here");
        }

        Assert.True(files.Exists(loop));
        Assert.False(files.FileExists(loop));
        Assert.False(files.DirectoryExists(loop));
    }

    /// <summary>A trailing separator is dropped: the folder, not something under it, is addressed.</summary>
    [Fact]
    public void ShouldMapAPathWithATrailingSeparator_AsThePathItself()
    {
        var files = Files();
        var folder = Directory.CreateDirectory(Path.Combine(_mounted, "team")).FullName;

        Assert.Equal("/workspace/team", files.TryVirtual(folder + Path.DirectorySeparatorChar));
        Assert.True(files.DirectoryExists(folder + Path.DirectorySeparatorChar));
    }

    /// <summary>A link out of every mount of a file system a host gave is refused, never reported absent.</summary>
    [Fact]
    public void ShouldRefuseALinkOutOfEveryMount_ForAFileSystemAHostGave()
    {
        var files = Files();
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        var link = Path.Combine(_mounted, "linked");
        Assert.SkipUnless(TryLink(link, outside), "symbolic links cannot be created here");

        Assert.Throws<FileAccessDeniedException>(() => files.DirectoryExists(link));
        Assert.Throws<FileAccessDeniedException>(() => files.Exists(Path.Combine(link, "note.txt")));
    }

    [Fact]
    public void ShouldNotGrowAFacadeAHostGave()
    {
        var files = Files();
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;

        Assert.Null(files.TryVirtual(Path.Combine(outside, "note.txt")));
    }

    [Fact]
    public void ShouldRefuseInsteadOfReportingAbsence_WhenTheReadIsDenied()
    {
        var files = Files(new SubPathOverride("closed", FileAccessRights.Write | FileAccessRights.Create | FileAccessRights.Delete));
        var closed = Directory.CreateDirectory(Path.Combine(_mounted, "closed")).FullName;
        var file = Path.Combine(closed, "kept.txt");
        File.WriteAllText(file, "kept");
        var source = Path.Combine(_mounted, "new.txt");
        File.WriteAllText(source, "new");

        Assert.Throws<FileAccessDeniedException>(() => files.Exists(file));
        Assert.Throws<FileAccessDeniedException>(() => files.FileExists(file));
        Assert.Throws<FileAccessDeniedException>(() => files.DeleteFile(file));
        Assert.Throws<FileAccessDeniedException>(() => files.ReadAllText(file));
        Assert.Throws<FileAccessDeniedException>(() => files.MoveFile(source, file));

        Assert.Equal("kept", File.ReadAllText(file));
        Assert.True(File.Exists(source));
        Assert.False(files.Exists(Path.Combine(_mounted, "absent.txt")));
    }

    [Fact]
    public void ShouldMatchAFilePattern_CaseInsensitivelyOnWindowsOnly()
    {
        var files = Files();
        var folder = Directory.CreateDirectory(Path.Combine(_mounted, "notes")).FullName;
        File.WriteAllText(Path.Combine(folder, "UPPER.TXT"), "x");
        File.WriteAllText(Path.Combine(folder, "lower.txt"), "y");

        var flat = files.EnumerateFiles(folder, recursive: false, "*.txt").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        var deep = files.EnumerateFiles(_mounted, recursive: true, "*.txt").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();

        string?[] expected = OperatingSystem.IsWindows() ? ["UPPER.TXT", "lower.txt"] : ["lower.txt"];
        Assert.Equal(expected, flat);
        Assert.Equal(expected, deep);
    }
}
