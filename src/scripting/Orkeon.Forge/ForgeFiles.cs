using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Compliance.Vfs;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools.Security;
using Orkeon.Infrastructure.FileSystem;

namespace Orkeon.Forge;

/// <summary>
/// The forge's file access (#526): every read, write, listing, move and deletion of a session, a trial mount, a team
/// folder or an export goes through an <see cref="IFileSystemService"/>, so a host maps its own roots
/// (<see cref="ForgeWorkshopOptions.FileSystem"/>). The forge's physical paths stay its identities - they are written
/// into the event stream, the session documents, the mount plans and the scheduler's units - so every method takes a
/// physical path and maps it to its virtual path itself; a path outside every mount the host gave is refused with a
/// <see cref="FileAccessDeniedException"/>. The service must be disk-backed (<see cref="ForgeWorkshopOptions.FileSystem"/>):
/// <see cref="MoveDirectory"/>, a <see cref="MoveFile"/> without overwrite and <see cref="MakeExecutable"/> act on the
/// physical paths it resolves and validates, since it offers none of the three (#533).
/// </summary>
/// <remarks>
/// The facade is synchronous on purpose: the forge's session model (load, mutate, save) is synchronous end to end, so
/// it blocks on the service's tasks. That is safe with the bundled <c>FileSystemService</c>, which does plain file I/O
/// and awaits with <c>ConfigureAwait(false)</c> throughout. A host's own service must do the same (#532): one that
/// resumes on a captured synchronization context deadlocks when a forge operation is awaited from that context's
/// thread (a WPF or WinForms UI thread); such a host runs the operation off it (<c>Task.Run</c>).
/// </remarks>
internal sealed class ForgeFiles
{
    private static readonly Lazy<ForgeFiles> HostFiles = new(ForHost, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Creates the facade over <paramref name="fileSystem"/>.</summary>
    public ForgeFiles(IFileSystemService fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        Service = fileSystem;
    }

    /// <summary>
    /// Creates a facade over the host's roots in <paramref name="registry"/>, which grows: a path under a root it does
    /// not mount yet - a UNC share, a drive mapped since - gets that root mounted under <c>/host</c> at first use.
    /// </summary>
#pragma warning disable CA2000 // the service lives as long as the facade, and the registry is the caller's
    internal ForgeFiles(FileSystemRegistry registry)
        : this(new FileSystemService(registry, new ForgeHostPathValidator(), NullLogger<FileSystemService>.Instance, scope: null, internalAccess: true))
#pragma warning restore CA2000
    {
        _growable = registry;
    }

    /// <summary>The registry a host-roots facade grows; null for a file system a host gave, which never grows.</summary>
    private readonly FileSystemRegistry? _growable;

    private readonly Lock _growLock = new();

    /// <summary>The file system underneath.</summary>
    public IFileSystemService Service { get; }

    /// <summary>The machine's roots, read and written with every right (<see cref="ForHost"/>).</summary>
    public static ForgeFiles Default => HostFiles.Value;

    /// <summary>
    /// A file system over the machine's roots, for a host that maps none of its own: on Unix <c>/</c> at
    /// <c>/host</c>, with every right. On Windows no drive is probed up front - a disconnected network drive can block
    /// for seconds (#533) -: each root - a drive <c>X:\</c> at <c>/host/x</c>, a UNC share - is mounted with every
    /// right at its first use (<see cref="TryVirtual"/>), as a root mounted later is on Unix. It is the host's own file
    /// system, never an agent's: the mounts are the boundary, and <see cref="ForgeHostPathValidator"/> refuses only a
    /// malformed path.
    /// </summary>
    // EXCEPTION-BOOTSTRAP: provisions the mounts the forge's file system is made of, before any of it exists.
    public static ForgeFiles ForHost()
    {
        const FileAccessRights All = FileAccessRights.Read | FileAccessRights.Write | FileAccessRights.Create | FileAccessRights.Delete;
        var mounts = new List<FileSystemMount>();
        if (!OperatingSystem.IsWindows())
            mounts.Add(new FileSystemMount("/", "/host", All, visibility: MountVisibility.Internal));

        // The host's drives are one owner's (#529): a junction from one drive to another is followed, as System.IO
        // followed it, and judged by the mount it lands in as well; a facade over a host's own file system never is.
#pragma warning disable CA2000 // the registry lives as long as the file system that holds it: the process, for the default
        return new ForgeFiles(new FileSystemRegistry(mounts) { MountsShareOneTrustDomain = true });
#pragma warning restore CA2000
    }

    /// <summary>Whether a link from one of this facade's mounts into another is followed (<see cref="ForHost"/> only).</summary>
    internal bool FollowsLinksAcrossMounts => _growable?.MountsShareOneTrustDomain ?? false;

    /// <summary>
    /// <paramref name="path"/> made absolute and normalised, as a string. Pure path arithmetic, no disk access: it is
    /// what lets two spellings of one folder compare equal.
    /// </summary>
    [SuppressVfsCompliance("OUT-OF-SCOPE: normalises a host path as a string before it is mapped through the forge's IFileSystemService; it opens nothing.")]
    public static string FullPath(string path) => Path.GetFullPath(path);

    /// <summary>
    /// The virtual path of <paramref name="path"/> as it is spelled, or null when it lies outside every mount or is not a
    /// path at all (blank, with a NUL, one <see cref="Path.GetFullPath(string)"/> rejects). A trailing separator is
    /// dropped, so <c>link/</c> addresses the link as <c>link</c> does and a deletion or a move never reaches what it
    /// leads to. The links on the way are left to the registry, which follows one into another of the host's mounts
    /// (<see cref="FileSystemRegistry.MountsShareOneTrustDomain"/>, #529); a host-roots facade first mounts the root of a
    /// real location no mount holds yet - the drive or the share a junction leads to - so the registry finds it there.
    /// </summary>
    public string? TryVirtual(string path)
    {
        if (TryFullPath(path) is not { } full)
            return null;

        var mapped = Service.ToVirtualPath(full) ?? Grow(full);
        if (mapped is not null && _growable?.FindUnmountedRealPath(mapped) is { } real)
            Grow(real);
        return mapped;
    }

    /// <summary>
    /// <paramref name="path"/> made absolute, normalised and without a trailing separator (a root keeps its own); null
    /// for a blank path, one holding a NUL or one the platform's path rules reject.
    /// </summary>
    private static string? TryFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0', StringComparison.Ordinal))
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(FullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// A host-roots facade mounts the root of <paramref name="fullPath"/> - with every right, under a fresh
    /// <c>/host/...</c> name - and maps the path again; null for a facade a host gave, or a path with no root.
    /// </summary>
    private string? Grow(string fullPath)
    {
        if (_growable is null || Path.GetPathRoot(fullPath) is not { Length: > 0 } root)
            return null;

        lock (_growLock)
        {
            if (Service.ToVirtualPath(fullPath) is { } mapped)
                return mapped;

            var taken = _growable.GetMounts().Select(static m => m.VirtualPath).ToHashSet(StringComparer.Ordinal);
            var name = HostRootName(root);
            var virtualRoot = $"/host/{name}";
            for (var n = 2; taken.Contains(virtualRoot); n++)
                virtualRoot = $"/host/{name}-{n}";

            const FileAccessRights All = FileAccessRights.Read | FileAccessRights.Write | FileAccessRights.Create | FileAccessRights.Delete;
            _growable.AddMount(new FileSystemMount(root, virtualRoot, All, visibility: MountVisibility.Internal));
            return Service.ToVirtualPath(fullPath);
        }
    }

    /// <summary>A path root as one virtual segment: <c>C:\</c> gives <c>c</c>, <c>\\server\share</c> <c>server-share</c>.</summary>
    private static string HostRootName(string root)
    {
        var name = new System.Text.StringBuilder(root.Length);
        foreach (var c in root)
        {
            if (char.IsAsciiLetterOrDigit(c))
                name.Append(char.ToLowerInvariant(c));
            else if (c != ':' && name.Length > 0 && name[^1] != '-')
                name.Append('-');
        }

        var trimmed = name.ToString().Trim('-');
        return trimmed.Length == 0 ? "root" : trimmed;
    }

    /// <summary>The virtual path of <paramref name="path"/>; refused when it lies outside every mount.</summary>
    public string Virtual(string path) =>
        TryVirtual(path) ?? throw new FileAccessDeniedException(
            $"'{path}' lies outside every folder the host's file system maps.",
            path);

    /// <summary>
    /// Whether a file, a directory or a link stands at <paramref name="path"/> - a dangling link or a loop of links
    /// included, as <see cref="System.IO.File.Exists(string)"/> answers on Unix (#533). A malformed path is absent.
    /// </summary>
    public bool Exists(string path) => Inspect(path).Present;

    /// <summary>Whether a file stands at <paramref name="path"/> (a link is followed). A malformed path is absent.</summary>
    public bool FileExists(string path) => Inspect(path).Kind == VirtualEntryKind.File;

    /// <summary>Whether a directory stands at <paramref name="path"/> (a link is followed). A malformed path is absent.</summary>
    public bool DirectoryExists(string path) => Inspect(path).Kind == VirtualEntryKind.Directory;

    /// <summary>The metadata of the entry at <paramref name="path"/>; null when there is none.</summary>
    public VirtualFileEntry? TryGetEntry(string path) => Wait(Service.TryGetEntryAsync(Virtual(path), CancellationToken.None));

    /// <summary>The text of the file at <paramref name="path"/>; null when there is none.</summary>
    public string? TryReadAllText(string path) =>
        FileExists(path) ? Wait(Service.TryReadAllTextAsync(Virtual(path), CancellationToken.None)) : null;

    /// <summary>The text of the file at <paramref name="path"/>; a missing file throws <see cref="FileNotFoundException"/>.</summary>
    public string ReadAllText(string path) =>
        TryReadAllText(path) ?? throw new FileNotFoundException($"Could not find file '{path}'.", path);

    /// <summary>The bytes of the file at <paramref name="path"/>; a missing file throws <see cref="FileNotFoundException"/>.</summary>
    public byte[] ReadAllBytes(string path) =>
        (FileExists(path) ? Wait(Service.TryReadAllBytesAsync(Virtual(path), CancellationToken.None)) : null)
        ?? throw new FileNotFoundException($"Could not find file '{path}'.", path);

    /// <summary>The lines of the file at <paramref name="path"/>, without their line ends.</summary>
    public IEnumerable<string> ReadLines(string path)
    {
        using var reader = new StringReader(ReadAllText(path));
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines;
    }

    /// <summary>Writes <paramref name="text"/> (UTF-8, no byte-order mark), creating the missing parent directories.</summary>
    public void WriteAllText(string path, string text) =>
        Wait(Service.WriteAllTextAsync(Virtual(path), text, CancellationToken.None));

    /// <summary><see cref="WriteAllText"/>, awaited, for a caller that is asynchronous already.</summary>
    public Task WriteAllTextAsync(string path, string text, CancellationToken cancellationToken) =>
        Service.WriteAllTextAsync(Virtual(path), text, cancellationToken);

    /// <summary>Appends <paramref name="text"/> (UTF-8, no byte-order mark), creating the file when it is missing.</summary>
    public void AppendAllText(string path, string text) =>
        Wait(Service.AppendAllTextAsync(Virtual(path), text, CancellationToken.None));

    /// <summary>Writes <paramref name="bytes"/>, creating the missing parent directories.</summary>
    public void WriteAllBytes(string path, byte[] bytes) =>
        Wait(Service.WriteAllBytesAsync(Virtual(path), bytes, CancellationToken.None));

    /// <summary>Creates the directory and its missing parents; nothing when it exists.</summary>
    public void CreateDirectory(string path) =>
        Wait(Service.CreateDirectoryAsync(Virtual(path), CancellationToken.None));

    /// <summary>Deletes the file at <paramref name="path"/>; nothing when there is none.</summary>
    public void DeleteFile(string path)
    {
        if (FileExists(path))
            Wait(Service.DeleteAsync(Virtual(path), recursive: false, CancellationToken.None));
    }

    /// <summary>Deletes the directory at <paramref name="path"/>; nothing when there is none (a file there is left alone).</summary>
    public void DeleteDirectory(string path, bool recursive = true)
    {
        if (DirectoryExists(path))
            Wait(Service.DeleteAsync(Virtual(path), recursive, CancellationToken.None));
    }

    /// <summary>
    /// Moves the file - or the link, dangling or not, which moves as a link - at <paramref name="source"/> to
    /// <paramref name="destination"/>. Without <paramref name="overwrite"/> an existing destination is refused with an
    /// <see cref="IOException"/>, like <see cref="System.IO.File"/>'s move, and the refusal holds against an entry
    /// created there meanwhile: the service's move overwrites, so this one is made on the physical paths the service
    /// resolved and validated, as <see cref="MoveDirectory"/> is (#533).
    /// </summary>
    public void MoveFile(string source, string destination, bool overwrite = false)
    {
        var (present, kind, isLink) = Inspect(source);
        if (!present || (kind == VirtualEntryKind.Directory && !isLink))
            throw new FileNotFoundException($"Could not find file '{source}'.", source);
        if (overwrite)
        {
            Wait(Service.MoveAsync(Virtual(source), Virtual(destination), CancellationToken.None));
            return;
        }

        if (Exists(destination))
            throw new IOException($"Cannot move '{source}': '{destination}' already exists.");
        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(FullPath(destination))) is { } parent)
            CreateDirectory(parent);

        var from = Resolve(source, FileAccessRights.Read | FileAccessRights.Write);
        var to = Resolve(destination, FileAccessRights.Write | FileAccessRights.Create);
        RenameFile(from, to);
    }

    [SuppressVfsCompliance("OUT-OF-SCOPE: moves a file between two physical paths the forge's IFileSystemService resolved and validated (Read and Write on the source, Write and Create on the destination); the service's move always overwrites.")]
    private static void RenameFile(string physicalSource, string physicalDestination) =>
        File.Move(physicalSource, physicalDestination, overwrite: false);

    /// <summary>
    /// Moves the directory at <paramref name="source"/> to <paramref name="destination"/>, which must not exist yet: one
    /// rename, so a failure leaves the folder whole where it was, and a link inside it moves as a link. The service
    /// moves files alone, so the rename is made on the physical paths the service resolved and validated - the source
    /// for its deletion, the destination for its creation.
    /// </summary>
    public void MoveDirectory(string source, string destination)
    {
        if (!DirectoryExists(source))
            throw new DirectoryNotFoundException($"Could not find a part of the path '{source}'.");
        if (Exists(destination))
            throw new IOException($"Cannot move '{source}': '{destination}' already exists.");
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(FullPath(destination)));
        if (parent is not null && !DirectoryExists(parent))
            throw new DirectoryNotFoundException($"Could not find a part of the path '{destination}'.");

        var from = Resolve(source, FileAccessRights.Delete);
        var to = Resolve(destination, FileAccessRights.Create);
        RenameDirectory(from, to);
    }

    /// <summary>The physical path the service resolves <paramref name="path"/> to for <paramref name="right"/>; refused when denied.</summary>
    private string Resolve(string path, FileAccessRights right)
    {
        var virtualPath = Virtual(path);
        var resolved = Service.ResolveAndValidate(virtualPath, right);
        if (!resolved.IsAllowed)
            throw new FileAccessDeniedException(resolved.DenialReason ?? $"'{path}' may not be accessed.", virtualPath, right);
        return resolved.ResolvedPath!;
    }

    [SuppressVfsCompliance("OUT-OF-SCOPE: renames a directory between two physical paths the forge's IFileSystemService resolved and validated (Delete on the source, Create on the destination); the service has no directory rename.")]
    private static void RenameDirectory(string physicalSource, string physicalDestination) =>
        Directory.Move(physicalSource, physicalDestination);

    /// <summary>
    /// Makes the file at <paramref name="path"/> executable by everyone and writable by its owner (<c>rwxr-xr-x</c>), on
    /// a system with Unix file modes; nothing elsewhere. The service has no operation for a file's mode: the file's
    /// physical path is the one the service resolves for a write, so the mounts and their rights still decide.
    /// </summary>
    public void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        var virtualPath = Virtual(path);
        var resolved = Service.ResolveAndValidate(virtualPath, FileAccessRights.Write);
        if (!resolved.IsAllowed)
            throw new FileAccessDeniedException(resolved.DenialReason ?? $"'{path}' may not be written.", virtualPath, FileAccessRights.Write);
        SetExecutableMode(resolved.ResolvedPath!);
    }

    [SuppressVfsCompliance("OUT-OF-SCOPE: sets the Unix mode bits of a file the forge's IFileSystemService resolved and validated for a write; the service has no operation for a file's mode.")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void SetExecutableMode(string physicalPath) =>
        File.SetUnixFileMode(physicalPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

    /// <summary>Copies the file at <paramref name="source"/> to <paramref name="destination"/>.</summary>
    public void CopyFile(string source, string destination, bool overwrite = false) =>
        Wait(Service.CopyAsync(Virtual(source), Virtual(destination), overwrite, CancellationToken.None));

    /// <summary>The directories directly under <paramref name="path"/>, as physical paths under it.</summary>
    public IEnumerable<string> EnumerateDirectories(string path) =>
        [.. EntriesWithKind(path).Where(static e => e.Kind == VirtualEntryKind.Directory).Select(static e => e.Path)];

    /// <summary>
    /// The files under <paramref name="path"/> - directly under it, or at any depth with
    /// <paramref name="recursive"/> - as physical paths under it, optionally matching <paramref name="searchPattern"/>.
    /// </summary>
    /// <remarks>The pattern matches as the platform's file system does: case-insensitively on Windows only.</remarks>
    public IEnumerable<string> EnumerateFiles(string path, bool recursive = false, string? searchPattern = null)
    {
        if (!recursive)
        {
            return [.. EntriesWithKind(path)
                .Where(e => e.Kind == VirtualEntryKind.File
                    && (searchPattern is null || System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                        searchPattern, Path.GetFileName(e.Path), IgnoreCase)))
                .Select(static e => e.Path)];
        }

        var files = new List<string>();
        foreach (var (entry, kind) in EntriesWithKind(path))
        {
            if (kind == VirtualEntryKind.Directory)
                files.AddRange(EnumerateFiles(entry, recursive: true, searchPattern));
            else if (kind == VirtualEntryKind.File
                     && (searchPattern is null || System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                         searchPattern, Path.GetFileName(entry), IgnoreCase)))
                files.Add(entry);
        }

        return files;
    }

    /// <summary>
    /// Every entry under <paramref name="path"/> at any depth, lazily, each spelled as <paramref name="path"/> joined
    /// with its relative path, with its kind (a link resolved to what it leads to) and its size in bytes. An entry the
    /// process cannot read is skipped; nothing when the directory is gone.
    /// </summary>
    public IEnumerable<(string Path, VirtualEntryKind? Kind, long Bytes)> Walk(string path)
    {
        if (!DirectoryExists(path))
            yield break;

        var root = Virtual(path).TrimEnd('/');
        var options = new VirtualEnumerationOptions(Recursive: true, FollowSymlinks: true);
        var enumerator = Service.EnumerateFilesAsync(root, options, CancellationToken.None).GetAsyncEnumerator();
        try
        {
            while (enumerator.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
            {
                var entry = enumerator.Current;
                var relative = entry.VirtualPath.Length > root.Length ? entry.VirtualPath[(root.Length + 1)..] : string.Empty;
                if (relative.Length == 0)
                    continue;
                var physical = Path.Combine(path, relative.Replace('/', Path.DirectorySeparatorChar));
                if (Describe(entry, physical) is { } described)
                    yield return (physical, described.Kind, described.Bytes);
            }
        }
        finally
        {
            enumerator.DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// The kind and size of a walked entry, a link followed; null when it vanished or may not be read since it was
    /// listed - it is skipped, never the end of the walk (#533).
    /// </summary>
    private (VirtualEntryKind? Kind, long Bytes)? Describe(VirtualFileEntry entry, string physical)
    {
        if (entry.Kind != VirtualEntryKind.SymLink)
            return (entry.Kind, entry.SizeBytes);

        try
        {
            var kind = Follow(entry.VirtualPath);
            return (kind, kind == VirtualEntryKind.File ? TryGetEntry(physical)?.SizeBytes ?? 0 : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileAccessDeniedException)
        {
            return null;
        }
    }

    /// <summary>The entries directly under <paramref name="path"/> - files, directories and links - as physical paths.</summary>
    public IEnumerable<string> EnumerateEntries(string path) => [.. EntriesWithKind(path).Select(static e => e.Path)];

    /// <summary>
    /// The entries directly under <paramref name="path"/>, each spelled as <paramref name="path"/> joined with its name
    /// (the caller's spelling is kept, never the virtual one), with its kind - a link resolved to what it leads to.
    /// </summary>
    private List<(string Path, VirtualEntryKind? Kind)> EntriesWithKind(string path)
    {
        if (!DirectoryExists(path))
            return [];

        var root = Virtual(path).TrimEnd('/');
        var entries = new List<(string, VirtualEntryKind?)>();
        // Links are listed (FollowSymlinks), not walked: the listing is one level deep.
        var options = new VirtualEnumerationOptions(Recursive: false, FollowSymlinks: true);
        foreach (var entry in WaitAll(Service.EnumerateFilesAsync(root, options, CancellationToken.None)))
        {
            var name = entry.VirtualPath[(entry.VirtualPath.LastIndexOf('/') + 1)..];
            var kind = entry.Kind == VirtualEntryKind.SymLink ? Follow(entry.VirtualPath) : entry.Kind;
            entries.Add((Path.Combine(path, name), kind));
        }

        return entries;
    }

    /// <summary>
    /// What stands at <paramref name="path"/>: whether anything does - a dangling link or a loop of links included -,
    /// its kind with a link resolved (null when there is nothing, or a link that leads nowhere), and whether it is a
    /// link. A path the service may not read is refused, never reported absent: an absence would let a move overwrite
    /// it. A malformed path - blank, with a NUL, one <see cref="Path.GetFullPath(string)"/> rejects, longer than the
    /// forge's host accepts - is absent, and a path whose links never end is answered as <see cref="Path.Exists"/>
    /// answers it: present when its last component is the loop, absent when the loop is a folder on the way (#533).
    /// </summary>
    private (bool Present, VirtualEntryKind? Kind, bool IsLink) Inspect(string path)
    {
        if (TryFullPath(path) is not { } full || full.Length > ForgeHostPathValidator.MaxPathLength)
            return (false, null, false);

        var entry = TryGetEntry(full);
        if (entry is null)
        {
            try
            {
                Resolve(full, FileAccessRights.Read);
            }
            catch (FileAccessDeniedException) when (LinksNeverEnd(full) is { } loopIsLast)
            {
                return (loopIsLast, null, loopIsLast);
            }

            return (false, null, false);
        }

        return entry.Kind == VirtualEntryKind.SymLink
            ? (true, Follow(entry.VirtualPath), true)
            : (true, entry.Kind, false);
    }

    /// <summary>
    /// Whether the links on <paramref name="fullPath"/> never end - a loop, or a chain past the kernel's bound, in any
    /// component - and if so whether its last component is the link that loops (System.IO then sees the link itself):
    /// null when they end, so the registry's refusal of the path stands. The service refuses such a path without saying
    /// why, so the forge asks the system, as 1.5.0's System.IO did.
    /// </summary>
    [SuppressVfsCompliance("OUT-OF-SCOPE: probes whether the links on a host path the forge's IFileSystemService refused never end, to answer as System.IO did; it opens nothing.")]
    private static bool? LinksNeverEnd(string fullPath)
    {
        try
        {
            File.ResolveLinkTarget(fullPath, returnFinalTarget: true);
            return null;
        }
        catch (IOException ex) when (ex is not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException))
        {
            return Path.Exists(fullPath);
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What a link at <paramref name="virtualPath"/> leads to, a few hops deep; null for a dangling one.</summary>
    private VirtualEntryKind? Follow(string virtualPath)
    {
        var current = virtualPath;
        for (var hop = 0; hop < 16; hop++)
        {
            var entry = Wait(Service.TryGetEntryAsync(current, CancellationToken.None));
            if (entry is null)
                return null;
            if (entry.Kind != VirtualEntryKind.SymLink)
                return entry.Kind;
            if (entry.LinkTarget is not { } target || !target.StartsWith('/'))
                return null;
            current = target;
        }

        return null;
    }

    private static bool IgnoreCase => OperatingSystem.IsWindows();

    private static T Wait<T>(Task<T> task) => task.ConfigureAwait(false).GetAwaiter().GetResult();

    private static void Wait(Task task) => task.ConfigureAwait(false).GetAwaiter().GetResult();

    private static List<VirtualFileEntry> WaitAll(IAsyncEnumerable<VirtualFileEntry> entries)
    {
        var list = new List<VirtualFileEntry>();
        var enumerator = entries.GetAsyncEnumerator();
        try
        {
            while (enumerator.MoveNextAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult())
                list.Add(enumerator.Current);
        }
        finally
        {
            enumerator.DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
        }

        return list;
    }
}

/// <summary>
/// The path validator of the forge's own file system over the host's roots (<see cref="ForgeFiles.ForHost"/>): it
/// refuses an empty path or one longer than the system opens (<see cref="MaxPathLength"/>) and allows the rest. The agent-facing validator refuses writing a
/// shell script and anything outside a workspace root; the forge writes launchers into team folders anywhere on the
/// machine, and this file system is the host's, not an agent's - the mounts are the boundary.
/// </summary>
internal sealed class ForgeHostPathValidator : IPathValidator
{
    /// <summary>
    /// The longest path accepted: Windows' long-path ceiling (32,767 characters), which System.IO accepts there, and
    /// elsewhere the 4096 bytes of Linux's <c>PATH_MAX</c> (#533).
    /// </summary>
    public static int MaxPathLength => OperatingSystem.IsWindows() ? 32_767 : 4096;

    /// <inheritdoc />
    public PathValidationResult ValidatePath(string requestedPath, string? workspaceRoot = null)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
            return PathValidationResult.Denied("Path is empty.");
        if (requestedPath.Length > MaxPathLength)
            return PathValidationResult.Denied($"Path exceeds maximum allowed length of {MaxPathLength} characters");
        return PathValidationResult.Allowed(requestedPath);
    }

    /// <inheritdoc />
    public PathValidationResult ValidatePath(string requestedPath, FileAccessRights requiredRight, string? workspaceRoot = null) =>
        ValidatePath(requestedPath, workspaceRoot);
}
