using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools.Security;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>
/// An <see cref="IFileSystemService"/> that hands every call to <c>inner</c> and records the virtual path of each, so a
/// test proves the forge went through the file system it was given rather than one of its own.
/// </summary>
internal sealed class RecordingFileSystemService(IFileSystemService inner) : IFileSystemService
{
    /// <summary>The virtual (or, for <see cref="ToVirtualPath"/>, physical) path of every call, in order.</summary>
    public readonly List<string> Calls = [];

    private T Record<T>(string path, T result)
    {
        lock (Calls)
            Calls.Add(path);
        return result;
    }

    public PathValidationResult ResolveAndValidate(string virtualPath, FileAccessRights requiredRight) =>
        Record(virtualPath, inner.ResolveAndValidate(virtualPath, requiredRight));

    public string? ToVirtualPath(string physicalPath) => Record(physicalPath, inner.ToVirtualPath(physicalPath));

    public IReadOnlyList<MountInfo> GetAvailableMounts() => inner.GetAvailableMounts();

    public IAsyncEnumerable<VirtualFileEntry> EnumerateFilesAsync(string virtualRoot, VirtualEnumerationOptions? options, CancellationToken ct) =>
        Record(virtualRoot, inner.EnumerateFilesAsync(virtualRoot, options, ct));

    public Task<Stream> OpenReadStreamAsync(string virtualPath, CancellationToken ct) =>
        Record(virtualPath, inner.OpenReadStreamAsync(virtualPath, ct));

    public Task<byte[]?> TryReadAllBytesAsync(string virtualPath, CancellationToken ct) =>
        Record(virtualPath, inner.TryReadAllBytesAsync(virtualPath, ct));

    public Task<string?> TryReadAllTextAsync(string virtualPath, CancellationToken ct) =>
        Record(virtualPath, inner.TryReadAllTextAsync(virtualPath, ct));

    public Task<VirtualEntryKind> GetEntryKindAsync(string virtualPath, CancellationToken ct) =>
        Record(virtualPath, inner.GetEntryKindAsync(virtualPath, ct));

    public Task<int> WriteAllTextAsync(string virtualPath, string content, CancellationToken ct) =>
        Record(virtualPath, inner.WriteAllTextAsync(virtualPath, content, ct));

    public Task<bool> ExistsAsync(string virtualPath, CancellationToken ct) => Record(virtualPath, inner.ExistsAsync(virtualPath, ct));

    /// <summary>Runs before each directory creation is handed on, with its virtual path: a test's way to race the forge.</summary>
    public Action<string>? BeforeCreateDirectory;

    public Task CreateDirectoryAsync(string virtualPath, CancellationToken ct)
    {
        BeforeCreateDirectory?.Invoke(virtualPath);
        return Record(virtualPath, inner.CreateDirectoryAsync(virtualPath, ct));
    }

    public Task<bool> DeleteAsync(string virtualPath, bool recursive, CancellationToken ct) =>
        Record(virtualPath, inner.DeleteAsync(virtualPath, recursive, ct));

    public Task<int> WriteAllBytesAsync(string virtualPath, byte[] content, CancellationToken ct) =>
        Record(virtualPath, inner.WriteAllBytesAsync(virtualPath, content, ct));

    public Task<int> AppendAllTextAsync(string virtualPath, string content, CancellationToken ct) =>
        Record(virtualPath, inner.AppendAllTextAsync(virtualPath, content, ct));

    /// <summary>A virtual path whose metadata read fails with <see cref="UnauthorizedAccessException"/>: an entry the process may not read.</summary>
    public string? UnreadableEntry;

    public Task<VirtualFileEntry?> TryGetEntryAsync(string virtualPath, CancellationToken ct) =>
        string.Equals(virtualPath, UnreadableEntry, StringComparison.Ordinal)
            ? throw new UnauthorizedAccessException($"Access to the path '{virtualPath}' is denied.")
            : Record(virtualPath, inner.TryGetEntryAsync(virtualPath, ct));

    public Task<Stream> OpenWriteStreamAsync(string virtualPath, CancellationToken ct = default) =>
        Record(virtualPath, inner.OpenWriteStreamAsync(virtualPath, ct));

    public Task<Stream> OpenAppendStreamAsync(string virtualPath, CancellationToken ct = default) =>
        Record(virtualPath, inner.OpenAppendStreamAsync(virtualPath, ct));

    public Task CopyAsync(string srcVirtualPath, string dstVirtualPath, bool overwrite = false, CancellationToken ct = default) =>
        Record(srcVirtualPath, inner.CopyAsync(srcVirtualPath, dstVirtualPath, overwrite, ct));

    public Task MoveAsync(string srcVirtualPath, string dstVirtualPath, CancellationToken ct = default) =>
        Record(srcVirtualPath, inner.MoveAsync(srcVirtualPath, dstVirtualPath, ct));
}
