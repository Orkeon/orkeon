using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Logging;
using Orkeon.Domain.FileSystem;

namespace Orkeon.Infrastructure.FileSystem;

/// <summary>
/// VFS v2.2 additions: enumeration and streaming APIs.
/// All disk access is encapsulated here — callers only see virtual paths.
/// </summary>
public sealed partial class FileSystemService
{
    /// <inheritdoc />
    public async IAsyncEnumerable<VirtualFileEntry> EnumerateFilesAsync(
        string virtualRoot,
        VirtualEnumerationOptions? options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualRoot);

        var physicalRoot = ResolveOrThrow(virtualRoot, FileAccessRights.Read);
        options ??= new VirtualEnumerationOptions();
        // #349: the root's check does not cover what lies below it; an entry the agent's scope does not
        // let it read (a narrower entry below a wider one) is not listed.
        var scope = EnforcedScope;

        if (!Directory.Exists(physicalRoot))
            yield break;

        var matcher = BuildExcludeMatcher(options.Exclude);
        var maxDepth = options.MaxDepth ?? int.MaxValue;

        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = options.Recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = options.FollowSymlinks
                ? FileAttributes.None
                : FileAttributes.ReparsePoint,
            MaxRecursionDepth = maxDepth,
            ReturnSpecialDirectories = false
        };

        foreach (var physicalEntry in Directory.EnumerateFileSystemEntries(physicalRoot, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();

            var relative = Path
                .GetRelativePath(physicalRoot, physicalEntry)
                .Replace(Path.DirectorySeparatorChar, '/');

            if (matcher is not null && !matcher.Match(relative).HasMatches)
                continue;

            if (options.SearchPattern is not null &&
                !System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                    options.SearchPattern, Path.GetFileName(physicalEntry), ignoreCase: true))
                continue;

            var virtualPath = ToVirtualPath(physicalEntry);
            if (virtualPath is null)
                continue;
            // Under a scope each entry gets the full check a read would: the scope's entries and the
            // mount's own sub-path overrides (a folder the mount withholds is not listed either).
            if (scope is not null && !ResolveAndValidate(virtualPath, FileAccessRights.Read, listing: true).IsAllowed)
                continue;

            // An entry gone between the listing and its metadata is skipped, never the end of the
            // enumeration: a folder others write to keeps the rest of its listing (#533).
            if (TryBuildEntry(physicalEntry, virtualPath) is { } entry)
                yield return entry;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Stream> OpenReadStreamAsync(string virtualPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ct.ThrowIfCancellationRequested();

        var physical = ResolveOrThrow(virtualPath, FileAccessRights.Read);

        if (!File.Exists(physical))
            throw new FileNotFoundException(
                $"Virtual path '{virtualPath}' does not point to an existing file.");

        Stream stream = new FileStream(
            physical,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);

        return Task.FromResult(stream);
    }

    /// <inheritdoc />
    public Task<Stream> OpenWriteStreamAsync(string virtualPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ct.ThrowIfCancellationRequested();

        var v = ResolveAndValidate(virtualPath, FileAccessRights.Write | FileAccessRights.Create);
        if (!v.IsAllowed)
            throw new FileAccessDeniedException(v.DenialReason!, virtualPath, FileAccessRights.Write | FileAccessRights.Create);

        var physical = v.ResolvedPath!;
        var dir = Path.GetDirectoryName(physical);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        Stream stream = new FileStream(physical, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true);
        return Task.FromResult(stream);
    }

    /// <inheritdoc />
    public Task<Stream> OpenAppendStreamAsync(string virtualPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ct.ThrowIfCancellationRequested();

        var v = ResolveAndValidate(virtualPath, FileAccessRights.Write | FileAccessRights.Create);
        if (!v.IsAllowed)
            throw new FileAccessDeniedException(v.DenialReason!, virtualPath, FileAccessRights.Write | FileAccessRights.Create);

        var physical = v.ResolvedPath!;
        var dir = Path.GetDirectoryName(physical);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        Stream stream = new FileStream(physical, FileMode.Append, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true);
        return Task.FromResult(stream);
    }

    /// <inheritdoc />
    public async Task CopyAsync(string srcVirtualPath, string dstVirtualPath, bool overwrite = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(srcVirtualPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dstVirtualPath);

        var srcV = ResolveAndValidate(srcVirtualPath, FileAccessRights.Read);
        if (!srcV.IsAllowed)
            throw new FileAccessDeniedException(srcV.DenialReason!, srcVirtualPath, FileAccessRights.Read);

        var dstV = ResolveAndValidate(dstVirtualPath, FileAccessRights.Write | FileAccessRights.Create);
        if (!dstV.IsAllowed)
            throw new FileAccessDeniedException(dstV.DenialReason!, dstVirtualPath, FileAccessRights.Write | FileAccessRights.Create);

        var srcPhysical = srcV.ResolvedPath!;
        var dstPhysical = dstV.ResolvedPath!;

        if (!overwrite && File.Exists(dstPhysical))
            throw new IOException($"Destination file already exists: '{dstVirtualPath}'.");

        var dstDir = Path.GetDirectoryName(dstPhysical);
        if (!string.IsNullOrEmpty(dstDir) && !Directory.Exists(dstDir))
            Directory.CreateDirectory(dstDir);

        // Intra-mount fast path: check if both physical paths are under the same mount
        var srcVirtual = ToVirtualPath(srcPhysical);
        var dstVirtual = ToVirtualPath(dstPhysical);
        var srcMountRoot = srcVirtual is not null ? GetMountVirtualRoot(srcVirtual) : null;
        var dstMountRoot = dstVirtual is not null ? GetMountVirtualRoot(dstVirtual) : null;

        if (srcMountRoot is not null && string.Equals(srcMountRoot, dstMountRoot, StringComparison.Ordinal))
        {
            File.Copy(srcPhysical, dstPhysical, overwrite);
        }
        else
        {
            const int bufferSize = 64 * 1024;
            // `await using var __x = stream.ConfigureAwait(false)` disposes each stream on scope
            // exit (incl. exceptions) while staying CA2007-compliant — the repo's standard idiom
            // (see PostgresStateStore/SqliteStateStore). SonarQube 9.9's S2930 cannot track any
            // async disposal (neither this idiom nor an explicit DisposeAsync in a finally) and
            // flags srcStream as leaked.
            //
            // Suppressed locally rather than marked false-positive server-side: the server-side
            // marking was silently lost once (server reset), leaving a BLOCKER pinning
            // reliability_rating to E. A pragma survives any server reinitialisation.
#pragma warning disable S2930 // Disposed by `await using` below — S2930 cannot see async disposal
            var srcStream = new FileStream(srcPhysical, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
            await using var __srcStream = srcStream.ConfigureAwait(false);

            var dstStream = new FileStream(dstPhysical, DestinationOptions(srcStream, overwrite, bufferSize));
            await using var __dstStream = dstStream.ConfigureAwait(false);
#pragma warning restore S2930

            // The copy keeps the source's Unix mode, as File.Copy does (#528): a settings file kept
            // owner-only stays owner-only, an executable stays executable. The mode is created with
            // the file and applied again on the open handle, before any byte is written, so an
            // overwritten destination takes the source's mode too and the umask cannot widen it.
            if (!OperatingSystem.IsWindows())
                TryApplyMode(dstStream, CopiedMode(srcStream), dstVirtualPath);

            await srcStream.CopyToAsync(dstStream, bufferSize, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The permission bits a copy carries over: read, write and execute for the owner, the group and the others,
    /// never the set-user-id, set-group-id or sticky bit. That is what File.Copy hands its destination on Unix
    /// (measured on .NET 10: a 4740 source gives a 0740 copy), and a copy that granted the copier's identity to
    /// whoever runs the file would be a privilege the source never gave.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static UnixFileMode CopiedMode(FileStream source) =>
        File.GetUnixFileMode(source.SafeFileHandle) & PermissionBits;

    /// <summary>Owner, group and others' read, write and execute bits (0777).</summary>
    private const UnixFileMode PermissionBits =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>
    /// Applies <paramref name="mode"/> to the open destination. A file system or an owner that refuses the change
    /// (EPERM or EACCES on a file another user owns in a shared folder, ENOTSUP on a FAT, exFAT or CIFS volume) leaves
    /// the mode the file has and the copy goes on, as File.Copy goes on there: the bytes matter more than the mode, and
    /// a new file was already created with the source's mode, so only an overwritten one keeps its own. That is said
    /// as a warning on the service's logger, under the destination's virtual path and with the reason's physical paths
    /// redacted. Any other failure (EIO, a volume gone read-only) is no refused mode change: it fails the copy.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private void TryApplyMode(FileStream destination, UnixFileMode mode, string dstVirtualPath)
    {
        try
        {
            File.SetUnixFileMode(destination.SafeFileHandle, mode);
        }
        catch (Exception ex) when (IsModeChangeRefused(ex))
        {
            // the mode the destination has stands
            LogCopyModeNotApplied(dstVirtualPath, mode, RedactPhysicalPaths(ex.Message));
        }
    }

    /// <summary>
    /// Whether <paramref name="exception"/> is a mode change the file system or the owner refused: EPERM and EACCES
    /// (an <see cref="UnauthorizedAccessException"/>), or ENOTSUP / EOPNOTSUPP, which .NET raises as an
    /// <see cref="IOException"/> carrying the errno as its HResult (95 on Linux, 45 and 102 on macOS and BSD).
    /// </summary>
    internal static bool IsModeChangeRefused(Exception exception) => exception switch
    {
        UnauthorizedAccessException => true,
        IOException io when io.GetType() == typeof(IOException) => OperatingSystem.IsLinux()
            ? io.HResult == ErrnoNotSupportedLinux
            : io.HResult is ErrnoNotSupportedBsd or ErrnoOperationNotSupportedBsd,
        _ => false,
    };

    private const int ErrnoNotSupportedLinux = 95;
    private const int ErrnoNotSupportedBsd = 45;
    private const int ErrnoOperationNotSupportedBsd = 102;

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The copy to '{VirtualPath}' keeps the destination's own mode: applying {Mode} was refused ({Reason})")]
    private partial void LogCopyModeNotApplied(string virtualPath, UnixFileMode mode, string reason);

    /// <summary>
    /// The options of a copy's destination stream: created with the source's Unix mode where there is one, so the
    /// new file is never readable more widely than the source, even before its mode is applied again.
    /// </summary>
    private static FileStreamOptions DestinationOptions(FileStream source, bool overwrite, int bufferSize)
    {
        var options = new FileStreamOptions
        {
            Mode = overwrite ? FileMode.Create : FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = bufferSize,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = CopiedMode(source);
        return options;
    }

    /// <inheritdoc />
    public async System.Threading.Tasks.Task MoveAsync(string srcVirtualPath, string dstVirtualPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(srcVirtualPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dstVirtualPath);
        ct.ThrowIfCancellationRequested();

        var srcV = ResolveAndValidate(srcVirtualPath, FileAccessRights.Read | FileAccessRights.Write);
        if (!srcV.IsAllowed)
            throw new FileAccessDeniedException(srcV.DenialReason!, srcVirtualPath, FileAccessRights.Read | FileAccessRights.Write);

        var dstV = ResolveAndValidate(dstVirtualPath, FileAccessRights.Write | FileAccessRights.Create);
        if (!dstV.IsAllowed)
            throw new FileAccessDeniedException(dstV.DenialReason!, dstVirtualPath, FileAccessRights.Write | FileAccessRights.Create);

        var dstDir = Path.GetDirectoryName(dstV.ResolvedPath!);
        if (!string.IsNullOrEmpty(dstDir) && !Directory.Exists(dstDir))
            Directory.CreateDirectory(dstDir);

        try
        {
            File.Move(srcV.ResolvedPath!, dstV.ResolvedPath!, overwrite: true);
        }
        catch (IOException) when (File.Exists(srcV.ResolvedPath!))
        {
            // Another volume: no rename is possible, so copy then delete.
            await CopyAsync(srcVirtualPath, dstVirtualPath, overwrite: true, ct).ConfigureAwait(false);
            File.Delete(srcV.ResolvedPath!);
        }
    }

    private string? GetMountVirtualRoot(string virtualPath)
    {
        return GetAvailableMounts()
            .FirstOrDefault(mount =>
                string.Equals(virtualPath, mount.VirtualPath, StringComparison.Ordinal) ||
                virtualPath.StartsWith(mount.VirtualPath + "/", StringComparison.Ordinal))
            ?.VirtualPath;
    }

    /// <inheritdoc />
    public async Task<byte[]?> TryReadAllBytesAsync(string virtualPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        var physical = ResolveOrThrow(virtualPath, FileAccessRights.Read);

        if (!File.Exists(physical))
            return null;

        return await File.ReadAllBytesAsync(physical, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> TryReadAllTextAsync(string virtualPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        var physical = ResolveOrThrow(virtualPath, FileAccessRights.Read);

        if (!File.Exists(physical))
            return null;

        return await File.ReadAllTextAsync(physical, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<int> WriteAllTextAsync(string virtualPath, string content, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(content);
        return WriteAllTextCoreAsync(virtualPath, content, ct);
    }

    private async Task<int> WriteAllTextCoreAsync(string virtualPath, string content, CancellationToken ct)
    {
        var physical = ResolveOrThrow(virtualPath, FileAccessRights.Write | FileAccessRights.Create);

        var dir = Path.GetDirectoryName(physical);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await File.WriteAllTextAsync(physical, content, utf8NoBom, ct).ConfigureAwait(false);
        return utf8NoBom.GetByteCount(content);
    }

    /// <inheritdoc />
    public Task<VirtualEntryKind> GetEntryKindAsync(string virtualPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ct.ThrowIfCancellationRequested();

        var physical = ResolveOrThrow(virtualPath, FileAccessRights.Read);

        if (!File.Exists(physical) && !Directory.Exists(physical))
            throw new FileNotFoundException(
                $"Virtual path '{virtualPath}' does not point to an existing entry.");

        return Task.FromResult(ResolveKind(physical));
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string virtualPath, CancellationToken ct)
    {
        try
        {
            _ = await GetEntryKindAsync(virtualPath, ct).ConfigureAwait(false);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (FileAccessDeniedException) { return false; }
    }

    /// <inheritdoc />
    public Task CreateDirectoryAsync(string virtualPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ct.ThrowIfCancellationRequested();

        var v = ResolveAndValidate(virtualPath, FileAccessRights.Create);
        if (!v.IsAllowed)
            throw new FileAccessDeniedException(
                v.DenialReason ?? "Create denied", virtualPath, FileAccessRights.Create);

        Directory.CreateDirectory(v.ResolvedPath!);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string virtualPath, bool recursive, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ct.ThrowIfCancellationRequested();

        var v = ResolveAndValidate(virtualPath, FileAccessRights.Delete);
        if (!v.IsAllowed)
            throw new FileAccessDeniedException(
                v.DenialReason ?? "Delete denied", virtualPath, FileAccessRights.Delete);

        var physical = v.ResolvedPath!;

        if (File.Exists(physical))
        {
            File.Delete(physical);
            return Task.FromResult(true);
        }

        if (Directory.Exists(physical))
        {
            if (recursive)
            {
                EnsureNoOutOfMountSymlinks(physical);
                EnsureScopeDeletesSubtree(physical);
            }

            Directory.Delete(physical, recursive);
            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }

    /// <summary>
    /// The agent's file-system scope (#349) applies below a directory deleted recursively, not only at it:
    /// a narrower entry under it (<c>/output</c> rw, <c>/output/report</c> ro) keeps its subtree, so the
    /// whole delete is refused before anything is removed.
    /// </summary>
    private void EnsureScopeDeletesSubtree(string physicalDir)
    {
        if (EnforcedScope is not { } scope)
            return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(physicalDir, "*",
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.None, ReturnSpecialDirectories = false }))
        {
            var virtualPath = ToVirtualPath(entry);
            if (virtualPath is null || !scope.Allows(virtualPath, FileAccessRights.Delete))
                throw new FileAccessDeniedException(
                    "Recursive delete aborted: " + scope.DescribeDenial(virtualPath ?? "(outside every mount)", FileAccessRights.Delete),
                    virtualPath ?? string.Empty,
                    FileAccessRights.Delete);
        }
    }

    /// <summary>The agent's file-system scope while one of its tool calls runs; never for the privileged instance.</summary>
    private AgentFileSystemScope? EnforcedScope
        => _internalAccess ? null : Orkeon.Domain.Execution.AgentRunScope.EnforcedFileSystem;

    private void EnsureNoOutOfMountSymlinks(string physicalDir)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(physicalDir, "*",
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.None, ReturnSpecialDirectories = false }))
        {
            var attrs = File.GetAttributes(entry);
            if ((attrs & FileAttributes.ReparsePoint) == 0) continue;

            var virtualTarget = ToVirtualPath(entry);
            if (virtualTarget is null)
                throw new FileAccessDeniedException(
                    "Recursive delete aborted: subtree contains a symlink pointing outside all mounts.",
                    physicalDir, FileAccessRights.Delete);
        }
    }

    /// <inheritdoc />
    public Task<int> WriteAllBytesAsync(string virtualPath, byte[] content, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(content);
        return WriteAllBytesCoreAsync(virtualPath, content, ct);
    }

    private async Task<int> WriteAllBytesCoreAsync(string virtualPath, byte[] content, CancellationToken ct)
    {
        var v = ResolveAndValidate(virtualPath, FileAccessRights.Write | FileAccessRights.Create);
        if (!v.IsAllowed) throw new FileAccessDeniedException(v.DenialReason!, virtualPath, FileAccessRights.Write | FileAccessRights.Create);

        var physical = v.ResolvedPath!;
        var dir = Path.GetDirectoryName(physical);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllBytesAsync(physical, content, ct).ConfigureAwait(false);
        return content.Length;
    }

    /// <inheritdoc />
    public Task<int> AppendAllTextAsync(string virtualPath, string content, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(content);
        return AppendAllTextCoreAsync(virtualPath, content, ct);
    }

    private async Task<int> AppendAllTextCoreAsync(string virtualPath, string content, CancellationToken ct)
    {
        var v = ResolveAndValidate(virtualPath, FileAccessRights.Write | FileAccessRights.Create);
        if (!v.IsAllowed) throw new FileAccessDeniedException(v.DenialReason!, virtualPath, FileAccessRights.Write | FileAccessRights.Create);

        var physical = v.ResolvedPath!;
        var dir = Path.GetDirectoryName(physical);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await File.AppendAllTextAsync(physical, content, utf8NoBom, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetByteCount(content);
    }

    /// <summary>
    /// Where a link leads, as a virtual path, or its text behind <c>ext::</c> when that is under no mount. A
    /// relative target is read from the link's own folder, as the system reads it, not from the working directory.
    /// </summary>
    private string? LinkTargetOf(string physicalLink, string? target)
    {
        if (target is null)
            return null;
        var folder = Path.GetDirectoryName(physicalLink);
        var full = folder is null ? target : Path.GetFullPath(target, folder);
        return ToVirtualPath(full) ?? $"ext::{target}";
    }

    /// <inheritdoc />
    public Task<VirtualFileEntry?> TryGetEntryAsync(string virtualPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ct.ThrowIfCancellationRequested();

        var v = ResolveAndValidate(virtualPath, FileAccessRights.Read);
        if (!v.IsAllowed) return Task.FromResult<VirtualFileEntry?>(null);

        var physical = v.ResolvedPath!;

        if (File.Exists(physical))
        {
            var fi = new FileInfo(physical);
            var linkTarget = LinkTargetOf(physical, fi.LinkTarget);
            return Task.FromResult<VirtualFileEntry?>(new VirtualFileEntry(
                virtualPath,
                fi.Length,
                fi.LastWriteTimeUtc,
                fi.LinkTarget != null ? VirtualEntryKind.SymLink : VirtualEntryKind.File,
                fi.CreationTimeUtc,
                linkTarget));
        }

        if (Directory.Exists(physical))
        {
            var di = new DirectoryInfo(physical);
            var linkTarget = LinkTargetOf(physical, di.LinkTarget);
            return Task.FromResult<VirtualFileEntry?>(new VirtualFileEntry(
                virtualPath,
                0,
                di.LastWriteTimeUtc,
                di.LinkTarget != null ? VirtualEntryKind.SymLink : VirtualEntryKind.Directory,
                di.CreationTimeUtc,
                linkTarget));
        }

        return Task.FromResult<VirtualFileEntry?>(null);
    }

    private string ResolveOrThrow(string virtualPath, FileAccessRights required)
    {
        var validation = ResolveAndValidate(virtualPath, required);
        if (!validation.IsAllowed)
            throw new FileAccessDeniedException(
                validation.DenialReason ?? $"Access denied for virtual path '{virtualPath}'.",
                virtualPath,
                required);

        return validation.ResolvedPath!;
    }

    private static Matcher? BuildExcludeMatcher(IReadOnlyList<string>? excludes)
    {
        if (excludes is null || excludes.Count == 0)
            return null;

        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddInclude("**/*");
        foreach (var pattern in excludes)
        {
            if (!string.IsNullOrWhiteSpace(pattern))
                matcher.AddExclude(pattern);
        }

        return matcher;
    }

    /// <summary>
    /// <see cref="BuildEntry"/>, or null when the entry vanished since it was listed or its metadata may not be read:
    /// that entry is skipped, never the end of the enumeration (#533).
    /// </summary>
    internal static VirtualFileEntry? TryBuildEntry(string physicalPath, string virtualPath)
    {
        try
        {
            return BuildEntry(physicalPath, virtualPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static VirtualFileEntry BuildEntry(string physicalPath, string virtualPath)
    {
        var kind = ResolveKind(physicalPath);

        long size = 0;
        DateTimeOffset lastMod;

        if (kind == VirtualEntryKind.File)
        {
            var fi = new FileInfo(physicalPath);
            size = fi.Length;
            lastMod = fi.LastWriteTimeUtc;
        }
        else
        {
            var di = new DirectoryInfo(physicalPath);
            lastMod = di.LastWriteTimeUtc;
        }

        return new VirtualFileEntry(virtualPath, size, lastMod, kind);
    }

    private static VirtualEntryKind ResolveKind(string physicalPath)
    {
        var attrs = File.GetAttributes(physicalPath);

        if ((attrs & FileAttributes.ReparsePoint) != 0)
            return VirtualEntryKind.SymLink;

        if ((attrs & FileAttributes.Directory) != 0)
            return VirtualEntryKind.Directory;

        return VirtualEntryKind.File;
    }
}
