using Orkeon.Domain.FileSystem;

namespace Orkeon.Domain.Tests.FileSystem;

public sealed class FileSystemRegistryTests : IDisposable
{
    private readonly string _tempDir;

    public FileSystemRegistryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"orkeon-vfs-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private string CreateSubDir(string name)
    {
        var path = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void Constructor_DuplicateVirtualPaths_ThrowsInvalidOperationException()
    {
        var mounts = new[]
        {
            new FileSystemMount("/a", "/workspace", FileAccessRights.ReadWrite),
            new FileSystemMount("/b", "/workspace", FileAccessRights.ReadOnly)
        };

        var ex = Assert.Throws<InvalidOperationException>(() => new FileSystemRegistry(mounts));
        Assert.Contains("/workspace", ex.Message);
    }

    [Fact]
    public void Constructor_DuplicateIds_ThrowsInvalidOperationException()
    {
        // VFS-90: an id names one entry; two mounts carrying the same one is a copied line.
        var id = Orkeon.Domain.Common.MountId.Create();
        var mounts = new[]
        {
            new FileSystemMount("/a", "/workspace", FileAccessRights.ReadWrite, id: id),
            new FileSystemMount("/b", "/output", FileAccessRights.ReadOnly, id: id)
        };

        var ex = Assert.Throws<InvalidOperationException>(() => new FileSystemRegistry(mounts));
        Assert.Contains("Duplicate mount ids", ex.Message, StringComparison.Ordinal);
        Assert.Contains(id.ToString(), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GetAvailableMounts_CarriesTheIdButTheDenialMessageDoesNot()
    {
        var id = Orkeon.Domain.Common.MountId.Create();
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount("/a", "/workspace", FileAccessRights.ReadOnly, id: id),
            new FileSystemMount("/b", "/output", FileAccessRights.ReadWrite),
        ]);

        var listed = registry.GetAvailableMounts();
        Assert.Equal(id, listed.Single(m => m.VirtualPath == "/workspace").Id);
        Assert.Null(listed.Single(m => m.VirtualPath == "/output").Id);

        // Agents deal in virtual paths alone (ADR-008): the id stays out of what they read.
        var denied = Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("/nowhere/file.txt", FileAccessRights.Read));
        Assert.DoesNotContain(id.ToString(), denied.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("|", denied.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveAndCheckRights_ValidPath_ReturnsPhysicalPath()
    {
        var baseDir = CreateSubDir("ws");
        var srcDir = CreateSubDir("ws/src");
        File.WriteAllText(Path.Combine(srcDir, "file.cs"), "");

        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadWrite);
        using var registry = new FileSystemRegistry([mount]);

        var physicalPath = registry.ResolveAndCheckRights("/workspace/src/file.cs", FileAccessRights.Read);

        var expected = Path.GetFullPath(Path.Combine(baseDir, "src", "file.cs"));
        Assert.Equal(expected, physicalPath);
    }

    [Fact]
    public void ResolveAndCheckRights_UnknownMount_ThrowsFileAccessDeniedException()
    {
        var baseDir = CreateSubDir("ws");
        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadWrite);
        using var registry = new FileSystemRegistry([mount]);

        var ex = Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("/unknown/file.txt", FileAccessRights.Read));

        Assert.Equal("/unknown/file.txt", ex.VirtualPath);
        Assert.Equal(FileAccessRights.Read, ex.RequiredRight);
        Assert.NotNull(ex.AlternativeMounts);
        Assert.Contains("/workspace", ex.AlternativeMounts!);
    }

    [Fact]
    public void ResolveAndCheckRights_InsufficientRights_ThrowsFileAccessDeniedException()
    {
        var baseDir = CreateSubDir("ws");
        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadOnly);
        using var registry = new FileSystemRegistry([mount]);

        var ex = Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("/workspace/file.txt", FileAccessRights.Write));

        Assert.Equal("/workspace/file.txt", ex.VirtualPath);
        Assert.Equal(FileAccessRights.Write, ex.RequiredRight);
    }

    [Fact]
    public void ResolveAndCheckRights_PathTraversal_ThrowsFileAccessDeniedException()
    {
        var baseDir = CreateSubDir("ws");
        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadWrite);
        using var registry = new FileSystemRegistry([mount]);

        var ex = Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("/workspace/../../etc/passwd", FileAccessRights.Read));

        Assert.Contains("path traversal", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveAndCheckRights_LongestPrefixMatch_SelectsCorrectMount()
    {
        var wsDir = CreateSubDir("ws");
        var vendorDir = CreateSubDir("vendor");

        var mounts = new[]
        {
            new FileSystemMount(wsDir, "/workspace", FileAccessRights.ReadWrite),
            new FileSystemMount(vendorDir, "/workspace/vendor", FileAccessRights.ReadOnly)
        };
        using var registry = new FileSystemRegistry(mounts);

        // /workspace/vendor/lib.dll should match /workspace/vendor, not /workspace
        var ex = Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("/workspace/vendor/lib.dll", FileAccessRights.Write));

        Assert.Equal(FileAccessRights.Write, ex.RequiredRight);
    }

    [Fact]
    public void ResolveAndCheckRights_BoundaryCheck_DoesNotMatchSimilarPrefix()
    {
        var wsDir = CreateSubDir("ws");
        var toolsDir = CreateSubDir("tools");

        var mounts = new[]
        {
            new FileSystemMount(wsDir, "/workspace", FileAccessRights.ReadOnly),
            new FileSystemMount(toolsDir, "/workspace-tools", FileAccessRights.ReadWrite)
        };
        using var registry = new FileSystemRegistry(mounts);

        // /workspace-tools/file.txt should match /workspace-tools, not /workspace
        var physicalPath = registry.ResolveAndCheckRights("/workspace-tools/file.txt", FileAccessRights.Write);

        var expected = Path.GetFullPath(Path.Combine(toolsDir, "file.txt"));
        Assert.Equal(expected, physicalPath);
    }

    [Fact]
    public void ToVirtualPath_ValidPhysicalPath_ReturnsVirtualPath()
    {
        var baseDir = CreateSubDir("ws");
        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadWrite);
        using var registry = new FileSystemRegistry([mount]);

        var physicalPath = Path.Combine(baseDir, "src", "file.cs");
        var virtualPath = registry.ToVirtualPath(physicalPath);

        Assert.Equal("/workspace/src/file.cs", virtualPath);
    }

    [Fact]
    public void ToVirtualPath_ExactBaseDir_ReturnsMountVirtualPath()
    {
        var baseDir = CreateSubDir("ws");
        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadWrite);
        using var registry = new FileSystemRegistry([mount]);

        var virtualPath = registry.ToVirtualPath(baseDir);

        Assert.Equal("/workspace", virtualPath);
    }

    /// <summary>
    /// Coming back from a physical path, the mount that wins is the one whose BASE PATH is
    /// most specific. The registry orders its list by virtual-path length — the ordering the
    /// other direction needs — and taking the first list hit answered with whichever mount
    /// happened to have the longer virtual spelling. Here the nested mount has the shorter
    /// one, so the two orderings disagree and only the physical answer is right: a file in
    /// the vendor directory named "/workspace/vendor/lib.dll" re-resolves through the
    /// read-write parent instead of the read-only mount it actually lives in.
    /// </summary>
    [Fact]
    public void ToVirtualPath_NestedBasePaths_PrefersTheMostSpecificMount()
    {
        var wsDir = CreateSubDir("ws");
        var vendorDir = Path.Combine(wsDir, "vendor");
        Directory.CreateDirectory(vendorDir);

        var mounts = new[]
        {
            new FileSystemMount(wsDir, "/workspace", FileAccessRights.ReadWrite),
            new FileSystemMount(vendorDir, "/vd", FileAccessRights.ReadOnly),
        };
        using var registry = new FileSystemRegistry(mounts);

        Assert.Equal("/vd/lib.dll", registry.ToVirtualPath(Path.Combine(vendorDir, "lib.dll")));
        Assert.Equal("/vd", registry.ToVirtualPath(vendorDir));
        Assert.Equal("/workspace/src/a.cs", registry.ToVirtualPath(Path.Combine(wsDir, "src", "a.cs")));
    }

    /// <summary>The boundary is a separator, in this direction too.</summary>
    [Fact]
    public void ToVirtualPath_SiblingWhoseNameExtendsTheMount_IsUnmapped()
    {
        var wsDir = CreateSubDir("ws");
        CreateSubDir("ws-old");

        using var registry = new FileSystemRegistry(
            [new FileSystemMount(wsDir, "/workspace", FileAccessRights.ReadWrite)]);

        Assert.Null(registry.ToVirtualPath(Path.Combine(_tempDir, "ws-old", "a.cs")));
    }

    [Fact]
    public void ToVirtualPath_UnmappedPath_ReturnsNull()
    {
        var baseDir = CreateSubDir("ws");
        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadWrite);
        using var registry = new FileSystemRegistry([mount]);

        var virtualPath = registry.ToVirtualPath("/some/other/path");

        Assert.Null(virtualPath);
    }

    [Fact]
    public void GetAvailableMounts_NeverExposesPhysicalPaths()
    {
        var baseDir = CreateSubDir("ws");
        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadWrite);
        using var registry = new FileSystemRegistry([mount]);

        var mountInfos = registry.GetAvailableMounts();

        Assert.Single(mountInfos);
        Assert.Equal("/workspace", mountInfos[0].VirtualPath);
        Assert.Equal(FileAccessRights.ReadWrite, mountInfos[0].DefaultRights);

        // MountInfo record should NOT have a BasePath property
        var properties = typeof(MountInfo).GetProperties();
        Assert.DoesNotContain(properties, p => p.Name == "BasePath");
    }

    [Fact]
    public void GetAvailableMounts_ReturnsAllMounts()
    {
        var dir1 = CreateSubDir("a");
        var dir2 = CreateSubDir("b");

        var mounts = new[]
        {
            new FileSystemMount(dir1, "/alpha", FileAccessRights.ReadWrite),
            new FileSystemMount(dir2, "/beta", FileAccessRights.ReadOnly)
        };
        using var registry = new FileSystemRegistry(mounts);

        var infos = registry.GetAvailableMounts();

        Assert.Equal(2, infos.Count);
        var virtualPaths = infos.Select(i => i.VirtualPath).ToList();
        Assert.Contains("/alpha", virtualPaths);
        Assert.Contains("/beta", virtualPaths);
    }

    [Fact]
    public void ErrorMessages_NeverContainPhysicalPaths()
    {
        var baseDir = CreateSubDir("secret-location");
        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadOnly);
        using var registry = new FileSystemRegistry([mount]);

        // Insufficient rights error
        var ex = Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("/workspace/file.txt", FileAccessRights.Write));

        Assert.DoesNotContain(baseDir, ex.Message);
        Assert.DoesNotContain("secret-location", ex.Message);
    }

    [Fact]
    public void ErrorMessages_UnknownMount_NeverContainPhysicalPaths()
    {
        var baseDir = CreateSubDir("secret-dir");
        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadWrite);
        using var registry = new FileSystemRegistry([mount]);

        var ex = Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("/unknown/file.txt", FileAccessRights.Read));

        Assert.DoesNotContain(baseDir, ex.Message);
        Assert.DoesNotContain("secret-dir", ex.Message);
    }

    [Fact]
    public void CaseSensitivity_DataNotEqualdata()
    {
        var dir1 = CreateSubDir("upper");
        var dir2 = CreateSubDir("lower");

        var mounts = new[]
        {
            new FileSystemMount(dir1, "/Data", FileAccessRights.ReadWrite),
            new FileSystemMount(dir2, "/data", FileAccessRights.ReadOnly)
        };
        // Should not throw duplicate error - they are different virtual paths
        using var registry = new FileSystemRegistry(mounts);

        // /Data should match /Data mount (rw)
        var path1 = registry.ResolveAndCheckRights("/Data/file.txt", FileAccessRights.Write);
        Assert.Contains("upper", path1);

        // /data should match /data mount (ro) - writing should fail
        var ex = Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("/data/file.txt", FileAccessRights.Write));
        Assert.Equal(FileAccessRights.Write, ex.RequiredRight);
    }

    [Fact]
    public void Constructor_NullMounts_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new FileSystemRegistry(null!));
    }

    [Fact]
    public void Constructor_EmptyMounts_CreatesEmptyRegistry()
    {
        using var registry = new FileSystemRegistry(Enumerable.Empty<FileSystemMount>());

        Assert.Empty(registry.GetAvailableMounts());
    }

    [Fact]
    public void ResolveAndCheckRights_NullPath_ThrowsArgumentException()
    {
        var baseDir = CreateSubDir("ws");
        var mount = new FileSystemMount(baseDir, "/workspace", FileAccessRights.ReadWrite);
        using var registry = new FileSystemRegistry([mount]);

        Assert.ThrowsAny<ArgumentException>(() =>
            registry.ResolveAndCheckRights(null!, FileAccessRights.Read));
    }

    [Fact]
    [Trait("BR", "CH-199")]
    public void ShouldDefaultToWorkspace_WhenAnAgentFacingWorkspaceIsMounted()
    {
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(CreateSubDir("history"), "/session-history", FileAccessRights.ReadOnly),
            new FileSystemMount(CreateSubDir("ws"), "/workspace", FileAccessRights.ReadWrite),
        ]);

        Assert.Equal("/workspace", registry.WorkingDirectory);
    }

    [Fact]
    [Trait("BR", "CH-199")]
    public void ShouldHaveNoWorkingDirectory_WhenNoWorkspaceIsMounted()
    {
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(CreateSubDir("history"), "/session-history", FileAccessRights.ReadOnly),
            new FileSystemMount(CreateSubDir("ws"), "/workspace", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
        ]);

        Assert.Null(registry.WorkingDirectory);
    }

    [Theory]
    [Trait("BR", "CH-199")]
    [InlineData("/data/src/", "/data/src")]
    [InlineData("/data", "/data")]
    public void ShouldDesignateTheWorkingDirectory_WhenItIsInsideAnAgentFacingMount(string requested, string expected)
    {
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(CreateSubDir("ws"), "/workspace", FileAccessRights.ReadWrite),
            new FileSystemMount(CreateSubDir("data"), "/data", FileAccessRights.ReadOnly),
        ]);

        registry.SetWorkingDirectory(requested);

        Assert.Equal(expected, registry.WorkingDirectory);
    }

    [Theory]
    [Trait("BR", "CH-199")]
    [InlineData("data")]
    [InlineData("/nowhere")]
    [InlineData("/logs")]
    public void ShouldRefuseTheWorkingDirectory_WhenItIsRelativeUnmountedOrInternal(string requested)
    {
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(CreateSubDir("data"), "/data", FileAccessRights.ReadWrite),
            new FileSystemMount(CreateSubDir("logs"), "/logs", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
        ]);

        Assert.Throws<ArgumentException>(() => registry.SetWorkingDirectory(requested));
        Assert.Null(registry.WorkingDirectory);
    }

    [Theory]
    [Trait("BR", "CH-199")]
    [InlineData("/output/../workspace")]
    [InlineData("/output/./sub")]
    [InlineData("/output/..")]
    public void ShouldRefuseTheWriteDirectory_WhenItHoldsADotSegment(string requested)
    {
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(CreateSubDir("ws"), "/workspace", FileAccessRights.ReadWrite),
            new FileSystemMount(CreateSubDir("out"), "/output", FileAccessRights.ReadWrite),
        ]);

        Assert.Throws<ArgumentException>(() => registry.SetWriteDirectory(requested));
        Assert.Equal(FileSystemRegistry.DefaultWriteDirectory, registry.WriteDirectory);
    }

    [Theory]
    [Trait("BR", "CH-199")]
    [InlineData("/workspace/../output")]
    [InlineData("/workspace/./src")]
    public void ShouldRefuseTheWorkingDirectory_WhenItHoldsADotSegment(string requested)
    {
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(CreateSubDir("ws"), "/workspace", FileAccessRights.ReadWrite),
            new FileSystemMount(CreateSubDir("out"), "/output", FileAccessRights.ReadWrite),
        ]);

        Assert.Throws<ArgumentException>(() => registry.SetWorkingDirectory(requested));
        Assert.Equal(FileSystemRegistry.DefaultWorkingDirectory, registry.WorkingDirectory);
    }

    [Fact]
    [Trait("BR", "CH-199")]
    public void ShouldRefuseTheWriteDirectory_WhenASubtreeOverrideRemovesWrite()
    {
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(CreateSubDir("out"), "/output", FileAccessRights.ReadWrite,
                [new SubPathOverride("ro", FileAccessRights.ReadOnly)]),
        ]);

        Assert.Throws<ArgumentException>(() => registry.SetWriteDirectory("/output/ro"));
        Assert.Equal(FileSystemRegistry.DefaultWriteDirectory, registry.WriteDirectory);
    }

    [Fact]
    [Trait("BR", "CH-199")]
    public void ShouldAcceptTheWriteDirectory_WhenASubtreeOverrideGrantsWriteOnAReadOnlyMount()
    {
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(CreateSubDir("docs"), "/docs", FileAccessRights.ReadOnly,
                [new SubPathOverride("drafts", FileAccessRights.ReadWrite)]),
        ]);

        registry.SetWriteDirectory("/docs/drafts");

        Assert.Equal("/docs/drafts", registry.WriteDirectory);
    }

    [Fact]
    [Trait("BR", "CH-199")]
    public void ShouldShowTheShapeOfAnAddress_WhenNoMountMatches()
    {
        using var registry = new FileSystemRegistry(
            [new FileSystemMount(CreateSubDir("ws"), "/workspace", FileAccessRights.ReadWrite)]);

        var ex = Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("src/stats.js", FileAccessRights.Read));

        Assert.Contains("a path starts with a mount: /workspace/src/stats.js", ex.Message, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // MountsShareOneTrustDomain (#529): a link from one mount into another
    // -------------------------------------------------------------------------

    /// <summary>Two mounts, <c>/a</c> holding <c>link</c> to the folder <c>target</c> of <c>/b</c>; null without symbolic links.</summary>
    private (string A, string B, string Target)? LinkedMounts()
    {
        var a = CreateSubDir("a");
        var b = CreateSubDir("b");
        var target = CreateSubDir(Path.Combine("b", "target"));
        File.WriteAllText(Path.Combine(target, "kept.txt"), "kept");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(a, "link"), target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }

        return (a, b, target);
    }

    [Fact]
    public void ShouldRefuseALinkIntoAnotherMount_WhenTheMountsDoNotShareOneTrustDomain()
    {
        var maybeLinked = LinkedMounts();
        Assert.SkipUnless(maybeLinked is not null, "symbolic links cannot be created here");
        var linked = maybeLinked.Value;
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(linked.A, "/a", FileAccessRights.ReadWrite),
            new FileSystemMount(linked.B, "/b", FileAccessRights.ReadWrite),
        ]);

        Assert.False(registry.MountsShareOneTrustDomain);
        var ex = Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("/a/link/kept.txt", FileAccessRights.Read));
        Assert.Contains("leads outside its mount", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldFollowALinkIntoAnotherMount_WhenTheMountsShareOneTrustDomain()
    {
        var maybeLinked = LinkedMounts();
        Assert.SkipUnless(maybeLinked is not null, "symbolic links cannot be created here");
        var linked = maybeLinked.Value;
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(linked.A, "/a", FileAccessRights.ReadWrite),
            new FileSystemMount(linked.B, "/b", FileAccessRights.ReadWrite),
        ])
        { MountsShareOneTrustDomain = true };

        var physical = registry.ResolveAndCheckRights("/a/link/kept.txt", FileAccessRights.Read | FileAccessRights.Write);

        Assert.Equal(Path.Combine(linked.A, "link", "kept.txt"), physical);
        Assert.Null(registry.FindUnmountedRealPath("/a/link/kept.txt"));
    }

    [Fact]
    public void ShouldRefuseALinkToAPlaceNoMountHolds_EvenUnderOneTrustDomain()
    {
        var a = CreateSubDir("a");
        var outside = CreateSubDir("outside");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(a, "link"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("symbolic links cannot be created here");
        }

        using var registry = new FileSystemRegistry([new FileSystemMount(a, "/a", FileAccessRights.ReadWrite)])
        {
            MountsShareOneTrustDomain = true,
        };

        Assert.Throws<FileAccessDeniedException>(() =>
            registry.ResolveAndCheckRights("/a/link/note.txt", FileAccessRights.Write));
        Assert.Equal(Path.Combine(outside, "note.txt"), registry.FindUnmountedRealPath("/a/link/note.txt"));
        Assert.Null(registry.FindUnmountedRealPath("/a/note.txt"));
    }

    [Fact]
    public void ShouldNeverWriteThroughALinkIntoAReadOnlyMount_UnderOneTrustDomain()
    {
        var maybeLinked = LinkedMounts();
        Assert.SkipUnless(maybeLinked is not null, "symbolic links cannot be created here");
        var linked = maybeLinked.Value;
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(linked.A, "/a", FileAccessRights.ReadWrite),
            new FileSystemMount(linked.B, "/b", FileAccessRights.ReadOnly),
        ])
        { MountsShareOneTrustDomain = true };

        Assert.Equal(
            Path.Combine(linked.A, "link", "kept.txt"),
            registry.ResolveAndCheckRights("/a/link/kept.txt", FileAccessRights.Read));
        foreach (var right in new[] { FileAccessRights.Write, FileAccessRights.Create, FileAccessRights.Delete })
        {
            Assert.Throws<FileAccessDeniedException>(() => registry.ResolveAndCheckRights("/a/link/kept.txt", right));
            Assert.Throws<FileAccessDeniedException>(() => registry.ResolveAndCheckRights("/a/link/new.txt", right));
        }
    }

    /// <summary>
    /// The landing mount judges the access with its sub-path overrides too: a link from a writable mount into a sub-path
    /// the landing mount makes read-only never writes there, while the rest of that mount stays writable through it.
    /// </summary>
    [Fact]
    public void ShouldNeverWriteThroughALinkIntoAReadOnlySubPathOfTheLandingMount_UnderOneTrustDomain()
    {
        var maybeLinked = LinkedMounts();
        Assert.SkipUnless(maybeLinked is not null, "symbolic links cannot be created here");
        var linked = maybeLinked.Value;
        var writable = CreateSubDir(Path.Combine("b", "open"));
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(linked.A, "open-link"), writable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("symbolic links cannot be created here");
        }

        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(linked.A, "/a", FileAccessRights.ReadWrite),
            new FileSystemMount(linked.B, "/b", FileAccessRights.ReadWrite, [new SubPathOverride("target", FileAccessRights.ReadOnly)]),
        ])
        { MountsShareOneTrustDomain = true };

        Assert.Equal(
            Path.Combine(linked.A, "link", "kept.txt"),
            registry.ResolveAndCheckRights("/a/link/kept.txt", FileAccessRights.Read));
        foreach (var right in new[] { FileAccessRights.Write, FileAccessRights.Create, FileAccessRights.Delete })
        {
            Assert.Throws<FileAccessDeniedException>(() => registry.ResolveAndCheckRights("/a/link/kept.txt", right));
            Assert.Throws<FileAccessDeniedException>(() => registry.ResolveAndCheckRights("/a/link/new.txt", right));
        }

        // The same mount outside the override still takes a write through a link.
        Assert.Equal(
            Path.Combine(linked.A, "open-link", "new.txt"),
            registry.ResolveAndCheckRights("/a/open-link/new.txt", FileAccessRights.Write));
    }

    [Fact]
    public void ShouldKeepTheInternalBoundaryAndTheReservedFolder_UnderOneTrustDomain()
    {
        var maybeLinked = LinkedMounts();
        Assert.SkipUnless(maybeLinked is not null, "symbolic links cannot be created here");
        var linked = maybeLinked.Value;
        using var hidden = new FileSystemRegistry(
        [
            new FileSystemMount(linked.A, "/a", FileAccessRights.ReadWrite),
            new FileSystemMount(linked.B, "/b", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
        ])
        { MountsShareOneTrustDomain = true };
        using var reserved = new FileSystemRegistry(
        [
            new FileSystemMount(linked.A, "/a", FileAccessRights.ReadWrite),
            new FileSystemMount(linked.B, "/b", FileAccessRights.ReadWrite),
        ])
        { MountsShareOneTrustDomain = true, ReservedFolder = linked.Target };

        Assert.Throws<FileAccessDeniedException>(() => hidden.ResolveAndCheckRights("/a/link/kept.txt", FileAccessRights.Read));
        Assert.NotNull(hidden.ResolveAndCheckRights("/a/link/kept.txt", FileAccessRights.Read, includeInternal: true));
        Assert.Throws<FileAccessDeniedException>(() => reserved.ResolveAndCheckRights("/a/link/kept.txt", FileAccessRights.Read));
    }
}
