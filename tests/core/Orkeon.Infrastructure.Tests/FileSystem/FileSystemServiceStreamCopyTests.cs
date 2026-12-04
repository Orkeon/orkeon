using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Tests.Shared.Doubles;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools.Security;
using Orkeon.Infrastructure.FileSystem;

namespace Orkeon.Infrastructure.Tests.FileSystem;

/// <summary>
/// Tests for P2-VFS-04 APIs: OpenWriteStreamAsync, OpenAppendStreamAsync, CopyAsync.
/// </summary>
public sealed class FileSystemServiceStreamCopyTests : IDisposable
{
    private readonly string _tempDir;
    private readonly FileSystemService _rwService;
    private readonly FileSystemService _roService;

    public FileSystemServiceStreamCopyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"orkeon-p2vfs04-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _rwService = BuildService(_tempDir, "/src", FileAccessRights.ReadWrite);
        _roService = BuildService(_tempDir, "/src", FileAccessRights.ReadOnly);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // -------------------------------------------------------------------------
    // OpenWriteStreamAsync
    // -------------------------------------------------------------------------

    [Fact]
    public async Task OpenWriteStreamAsync_RoundtripsWithReadAll()
    {
        var data = new byte[] { 0x01, 0x02, 0x03, 0x04 };

        await using (var stream = await _rwService.OpenWriteStreamAsync("/src/write.bin", TestContext.Current.CancellationToken))
        {
            await stream.WriteAsync(data, TestContext.Current.CancellationToken);
        }

        var read = await _rwService.TryReadAllBytesAsync("/src/write.bin", CancellationToken.None);
        Assert.NotNull(read);
        Assert.Equal(data, read);
    }

    [Fact]
    public async Task OpenWriteStreamAsync_OverwritesExistingFile()
    {
        var original = new byte[] { 0xFF, 0xFF, 0xFF };
        await _rwService.WriteAllBytesAsync("/src/overwrite.bin", original, CancellationToken.None);

        var replacement = new byte[] { 0xAB };
        await using (var stream = await _rwService.OpenWriteStreamAsync("/src/overwrite.bin", TestContext.Current.CancellationToken))
        {
            await stream.WriteAsync(replacement, TestContext.Current.CancellationToken);
        }

        var read = await _rwService.TryReadAllBytesAsync("/src/overwrite.bin", CancellationToken.None);
        Assert.Equal(replacement, read);
    }

    // -------------------------------------------------------------------------
    // OpenAppendStreamAsync
    // -------------------------------------------------------------------------

    [Fact]
    public async Task OpenAppendStreamAsync_AppendsToExistingFile()
    {
        var first = new byte[] { 0x01, 0x02 };
        await _rwService.WriteAllBytesAsync("/src/append.bin", first, CancellationToken.None);

        var second = new byte[] { 0x03, 0x04 };
        await using (var stream = await _rwService.OpenAppendStreamAsync("/src/append.bin", TestContext.Current.CancellationToken))
        {
            await stream.WriteAsync(second, TestContext.Current.CancellationToken);
        }

        var read = await _rwService.TryReadAllBytesAsync("/src/append.bin", CancellationToken.None);
        Assert.NotNull(read);
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, read);
    }

    [Fact]
    public async Task OpenAppendStreamAsync_CreatesFileWhenMissing()
    {
        var data = new byte[] { 0xAA, 0xBB };
        await using (var stream = await _rwService.OpenAppendStreamAsync("/src/new-append.bin", TestContext.Current.CancellationToken))
        {
            await stream.WriteAsync(data, TestContext.Current.CancellationToken);
        }

        var read = await _rwService.TryReadAllBytesAsync("/src/new-append.bin", CancellationToken.None);
        Assert.Equal(data, read);
    }

    // -------------------------------------------------------------------------
    // CopyAsync — intra-mount
    // -------------------------------------------------------------------------

    [Fact]
    public async Task CopyAsync_IntraMount_DuplicatesFile()
    {
        var content = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        await _rwService.WriteAllBytesAsync("/src/original.bin", content, CancellationToken.None);

        await _rwService.CopyAsync("/src/original.bin", "/src/copy.bin", ct: TestContext.Current.CancellationToken);

        var copied = await _rwService.TryReadAllBytesAsync("/src/copy.bin", CancellationToken.None);
        Assert.NotNull(copied);
        Assert.Equal(content, copied);

        // Source still intact
        var source = await _rwService.TryReadAllBytesAsync("/src/original.bin", CancellationToken.None);
        Assert.Equal(content, source);
    }

    [Fact]
    public async Task CopyAsync_OverwriteFalse_ThrowsWhenDstExists()
    {
        await _rwService.WriteAllBytesAsync("/src/a.bin", [0x01], CancellationToken.None);
        await _rwService.WriteAllBytesAsync("/src/b.bin", [0x02], CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() =>
            _rwService.CopyAsync("/src/a.bin", "/src/b.bin", overwrite: false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CopyAsync_OverwriteTrue_ReplacesDst()
    {
        await _rwService.WriteAllBytesAsync("/src/src.bin", [0x42], CancellationToken.None);
        await _rwService.WriteAllBytesAsync("/src/dst.bin", [0x00, 0x00, 0x00], CancellationToken.None);

        await _rwService.CopyAsync("/src/src.bin", "/src/dst.bin", overwrite: true, TestContext.Current.CancellationToken);

        var result = await _rwService.TryReadAllBytesAsync("/src/dst.bin", CancellationToken.None);
        Assert.Equal(new byte[] { 0x42 }, result);
    }

    [Fact]
    public async Task CopyAsync_SourceDenied_Throws()
    {
        // _roService has ReadOnly rights — writing src will be done directly on disk
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "source.bin"), [0x01], TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<FileAccessDeniedException>(() =>
            _roService.CopyAsync("/src/source.bin", "/src/dest.bin", ct: TestContext.Current.CancellationToken));
    }

    // -------------------------------------------------------------------------
    // CopyAsync — across mounts (the stream path) keeps the source's Unix mode (#528)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task CopyAsync_AcrossMounts_KeepsTheSourceMode(UnixFileMode mode)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        var service = BuildTwoMountService(out var from, out var to);
        var source = Path.Combine(from, "settings.json");
        await File.WriteAllTextAsync(source, "{}", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(source, mode);

        await service.CopyAsync("/a/settings.json", "/b/settings.json", ct: TestContext.Current.CancellationToken);

        Assert.Equal(mode, File.GetUnixFileMode(Path.Combine(to, "settings.json")));
    }

    /// <summary>
    /// The copy carries the permission bits alone, as File.Copy does: a set-user-id, set-group-id or sticky bit on
    /// the source is never handed to the copy, created or overwritten.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task CopyAsync_AcrossMounts_DropsTheSpecialModeBits(bool overwrite)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        var service = BuildTwoMountService(out var from, out var to);
        var source = Path.Combine(from, "tool.sh");
        var destination = Path.Combine(to, "tool.sh");
        await File.WriteAllTextAsync(source, "#!/bin/sh", TestContext.Current.CancellationToken);
        const UnixFileMode Permissions = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                          | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        File.SetUnixFileMode(source, Permissions | UnixFileMode.SetUser | UnixFileMode.SetGroup);
        var special = File.GetUnixFileMode(source) & (UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit);
        Assert.SkipWhen(special == 0, "this file system keeps no set-user-id bit.");
        if (overwrite)
            await File.WriteAllTextAsync(destination, "{}", TestContext.Current.CancellationToken);

        await service.CopyAsync("/a/tool.sh", "/b/tool.sh", overwrite, TestContext.Current.CancellationToken);

        Assert.Equal(Permissions, File.GetUnixFileMode(destination));
        Assert.Equal("#!/bin/sh", await File.ReadAllTextAsync(destination, TestContext.Current.CancellationToken));
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task CopyAsync_AcrossMounts_OverwriteAppliesTheSourceModeToTheExistingDestination()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        var service = BuildTwoMountService(out var from, out var to);
        var source = Path.Combine(from, "settings.json");
        var destination = Path.Combine(to, "settings.json");
        await File.WriteAllTextAsync(source, "{ \"new\": 1 }", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(source, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await File.WriteAllTextAsync(destination, "{}", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(destination,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        await service.CopyAsync("/a/settings.json", "/b/settings.json", overwrite: true, TestContext.Current.CancellationToken);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(destination));
        Assert.Equal("{ \"new\": 1 }", await File.ReadAllTextAsync(destination, TestContext.Current.CancellationToken));
    }

    // -------------------------------------------------------------------------
    // Enumeration and redaction (#533)
    // -------------------------------------------------------------------------

    /// <summary>
    /// An entry gone between the listing and its metadata is skipped: it used to throw out of the enumeration, which
    /// ended it there and truncated the forge's survey of a folder others write to.
    /// </summary>
    [Fact]
    public void TryBuildEntry_ReturnsNull_ForAnEntryGoneSinceItWasListed()
    {
        var gone = Path.Combine(_tempDir, "gone.txt");

        Assert.Null(FileSystemService.TryBuildEntry(gone, "/src/gone.txt"));

        File.WriteAllText(gone, "here");
        Assert.Equal(VirtualEntryKind.File, FileSystemService.TryBuildEntry(gone, "/src/gone.txt")?.Kind);
    }

    /// <summary>
    /// An entry whose metadata may not be read - its folder grants no search right, so the system refuses the stat
    /// (EACCES) - is skipped like a vanished one: the real refusal, not a double's.
    /// </summary>
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TryBuildEntry_ReturnsNull_ForAnEntryWhoseMetadataIsRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        var locked = Directory.CreateDirectory(Path.Combine(_tempDir, "locked")).FullName;
        var entry = Path.Combine(locked, "secret.txt");
        File.WriteAllText(entry, "secret");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            var refused = false;
            try
            {
                File.GetAttributes(entry);
            }
            catch (UnauthorizedAccessException)
            {
                refused = true;
            }

            Assert.SkipUnless(refused, "this user reads past a folder without the search right (root).");
            Assert.Null(FileSystemService.TryBuildEntry(entry, "/src/locked/secret.txt"));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// Only a refused mode change lets a copy go on with the destination's own mode (#528): EPERM or EACCES, or the
    /// file system's ENOTSUP. Any other failure - EIO, a volume gone read-only - fails the copy.
    /// </summary>
    [Fact]
    public void IsModeChangeRefused_TakesOnlyTheRefusals()
    {
        var notSupported = OperatingSystem.IsLinux() ? 95 : 45;
        const int Eio = 5;
        const int Erofs = 30;

        Assert.True(FileSystemService.IsModeChangeRefused(new UnauthorizedAccessException("EPERM")));
        Assert.True(FileSystemService.IsModeChangeRefused(new IOException("ENOTSUP", notSupported)));
        Assert.False(FileSystemService.IsModeChangeRefused(new IOException("EIO", Eio)));
        Assert.False(FileSystemService.IsModeChangeRefused(new IOException("EROFS", Erofs)));
        Assert.False(FileSystemService.IsModeChangeRefused(new FileNotFoundException("gone")));
        Assert.False(FileSystemService.IsModeChangeRefused(new InvalidOperationException("other")));
    }

    /// <summary>
    /// A mount of a file-system root is not redacted - every path starts with it, so each separator of a message
    /// turned into "[REDACTED]" - and a mount added after the service was built is redacted like the others.
    /// </summary>
    [Fact]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Disposed at the end of the test.")]
    public void RedactPhysicalPaths_SkipsARootMount_AndCoversAMountAddedLater()
    {
        var root = Path.GetPathRoot(_tempDir)!;
        using var registry = new FileSystemRegistry([new FileSystemMount(root, "/host", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal)]);
        var service = new FileSystemService(
            registry, new StubPathValidator().RespondWith((p, _) => PathValidationResult.Allowed(p)), NullLogger<FileSystemService>.Instance,
            scope: null, internalAccess: true);
        var grown = Directory.CreateDirectory(Path.Combine(_tempDir, "grown")).FullName;
        registry.AddMount(new FileSystemMount(grown, "/grown", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal));

        Assert.Equal("Access denied for '/host/home/me'.", service.RedactPhysicalPaths("Access denied for '/host/home/me'."));
        Assert.Equal("cannot open '[REDACTED]'", service.RedactPhysicalPaths($"cannot open '{grown}'"));
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The registry is captured by the returned FileSystemService and lives for the duration of the test.")]
    private FileSystemService BuildTwoMountService(out string from, out string to)
    {
        from = Directory.CreateDirectory(Path.Combine(_tempDir, "a")).FullName;
        to = Directory.CreateDirectory(Path.Combine(_tempDir, "b")).FullName;
        var registry = new FileSystemRegistry([
            new FileSystemMount(from, "/a", FileAccessRights.ReadWrite),
            new FileSystemMount(to, "/b", FileAccessRights.ReadWrite),
        ]);
        var pathValidator = new StubPathValidator().RespondWith((p, _) => PathValidationResult.Allowed(p));
        return new FileSystemService(registry, pathValidator, NullLogger<FileSystemService>.Instance);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The registry is captured by the returned FileSystemService and must outlive this factory; it lives for the duration of the test.")]
    private static FileSystemService BuildService(string basePath, string virtualPath, FileAccessRights rights)
    {
        var mount = new FileSystemMount(basePath, virtualPath, rights);
        var registry = new FileSystemRegistry([mount]);

        var pathValidator = new StubPathValidator()
            .RespondWith((p, _) => PathValidationResult.Allowed(p));

        return new FileSystemService(registry, pathValidator, NullLogger<FileSystemService>.Instance);
    }
}
