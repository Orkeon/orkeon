using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools.Security;

namespace Orkeon.Forge.Tests.Doubles;

/// <summary>
/// An <see cref="IFileSystemService"/> that hands every call to <c>inner</c>, except a call on a virtual path
/// <see cref="Refuses"/> matches: that one throws <see cref="FileAccessDeniedException"/>, as a mount that denies the
/// access would, so a test makes the forge meet a refused path in the middle of an operation (#532).
/// </summary>
internal sealed class StubFileSystemService(IFileSystemService inner) : IFileSystemService
{
    /// <summary>Which virtual paths are refused; none when null.</summary>
    public Func<string, bool>? Refuses;

    /// <summary>Which virtual paths are refused to a write (a file written, moved or copied there); none when null.</summary>
    public Func<string, bool>? RefusesWrite;

    /// <summary>The virtual paths refused so far, in order.</summary>
    public readonly List<string> Refused = [];

    private void Check(string virtualPath, bool write = false)
    {
        if (Refuses?.Invoke(virtualPath) != true && !(write && RefusesWrite?.Invoke(virtualPath) == true))
            return;

        lock (Refused)
            Refused.Add(virtualPath);
        throw new FileAccessDeniedException($"access to '{virtualPath}' is denied by the stub file system.");
    }

    private T Guard<T>(string virtualPath, Func<T> call)
    {
        Check(virtualPath);
        return call();
    }

    private T GuardWrite<T>(string virtualPath, Func<T> call)
    {
        Check(virtualPath, write: true);
        return call();
    }

    public PathValidationResult ResolveAndValidate(string virtualPath, FileAccessRights requiredRight) =>
        inner.ResolveAndValidate(virtualPath, requiredRight);

    public string? ToVirtualPath(string physicalPath) => inner.ToVirtualPath(physicalPath);

    public IReadOnlyList<MountInfo> GetAvailableMounts() => inner.GetAvailableMounts();

    public IAsyncEnumerable<VirtualFileEntry> EnumerateFilesAsync(string virtualRoot, VirtualEnumerationOptions? options, CancellationToken ct) =>
        Guard(virtualRoot, () => inner.EnumerateFilesAsync(virtualRoot, options, ct));

    public Task<Stream> OpenReadStreamAsync(string virtualPath, CancellationToken ct) =>
        Guard(virtualPath, () => inner.OpenReadStreamAsync(virtualPath, ct));

    public Task<byte[]?> TryReadAllBytesAsync(string virtualPath, CancellationToken ct) =>
        Guard(virtualPath, () => inner.TryReadAllBytesAsync(virtualPath, ct));

    public Task<string?> TryReadAllTextAsync(string virtualPath, CancellationToken ct) =>
        Guard(virtualPath, () => inner.TryReadAllTextAsync(virtualPath, ct));

    public Task<VirtualEntryKind> GetEntryKindAsync(string virtualPath, CancellationToken ct) =>
        Guard(virtualPath, () => inner.GetEntryKindAsync(virtualPath, ct));

    public Task<int> WriteAllTextAsync(string virtualPath, string content, CancellationToken ct) =>
        GuardWrite(virtualPath, () => inner.WriteAllTextAsync(virtualPath, content, ct));

    public Task<bool> ExistsAsync(string virtualPath, CancellationToken ct) => Guard(virtualPath, () => inner.ExistsAsync(virtualPath, ct));

    public Task CreateDirectoryAsync(string virtualPath, CancellationToken ct) =>
        Guard(virtualPath, () => inner.CreateDirectoryAsync(virtualPath, ct));

    public Task<bool> DeleteAsync(string virtualPath, bool recursive, CancellationToken ct) =>
        Guard(virtualPath, () => inner.DeleteAsync(virtualPath, recursive, ct));

    public Task<int> WriteAllBytesAsync(string virtualPath, byte[] content, CancellationToken ct) =>
        GuardWrite(virtualPath, () => inner.WriteAllBytesAsync(virtualPath, content, ct));

    public Task<int> AppendAllTextAsync(string virtualPath, string content, CancellationToken ct) =>
        Guard(virtualPath, () => inner.AppendAllTextAsync(virtualPath, content, ct));

    public Task<VirtualFileEntry?> TryGetEntryAsync(string virtualPath, CancellationToken ct) =>
        Guard(virtualPath, () => inner.TryGetEntryAsync(virtualPath, ct));

    public Task<Stream> OpenWriteStreamAsync(string virtualPath, CancellationToken ct = default) =>
        GuardWrite(virtualPath, () => inner.OpenWriteStreamAsync(virtualPath, ct));

    public Task<Stream> OpenAppendStreamAsync(string virtualPath, CancellationToken ct = default) =>
        Guard(virtualPath, () => inner.OpenAppendStreamAsync(virtualPath, ct));

    public Task CopyAsync(string srcVirtualPath, string dstVirtualPath, bool overwrite = false, CancellationToken ct = default) =>
        Guard(srcVirtualPath, () => inner.CopyAsync(srcVirtualPath, dstVirtualPath, overwrite, ct));

    public Task MoveAsync(string srcVirtualPath, string dstVirtualPath, CancellationToken ct = default) =>
        Guard(srcVirtualPath, () => inner.MoveAsync(srcVirtualPath, dstVirtualPath, ct));
}
