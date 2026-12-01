using System.Collections.Immutable;
using System.Text.Json;
using System.Xml.Linq;
using Orkeon.Analysis.Abstractions.DTOs.Tools;
using Orkeon.Analysis.Abstractions.Models;
using Orkeon.Domain.FileSystem;

namespace Orkeon.Tools.Analysis.Internal;

/// <summary>What a package's manifest declares, and why nothing was read when nothing was.</summary>
internal sealed record DeclaredManifest(ImmutableArray<PackageDeclaredDependency> Dependencies, string? Note);

/// <summary>
/// #501: reads the packages a manifest declares — the <c>PackageReference</c> items of a csproj, with the
/// versions a <c>Directory.Packages.props</c> above it gives, and the dependency groups of a
/// <c>package.json</c>. Names and versions are returned as written: nothing is resolved, nothing is fetched.
/// A manifest that cannot be read, for whatever I/O reason, gives an empty list and a note, never a failed call;
/// a cancellation goes through. MSBuild is not evaluated: <c>Condition</c> attributes are ignored (every item
/// group is read), items of imported files (<c>Directory.Build.props</c>, <c>GlobalPackageReference</c>) are not
/// read, only the nearest <c>Directory.Packages.props</c> is (not a parent it imports), a property reference
/// such as <c>$(SomeVersion)</c> is returned as written, <c>Update</c>/<c>Remove</c> items are ignored; an
/// <c>Include</c> list (<c>A;B</c>) is several items.
/// </summary>
internal static class ManifestDependencyReader
{
    private const string CentralVersions = "Directory.Packages.props";

    private static readonly string[] NpmGroups =
        ["dependencies", "devDependencies", "peerDependencies", "optionalDependencies"];

    /// <summary>What the manifest of <paramref name="package"/> declares, or an empty list with the reason nothing was read.</summary>
    /// <param name="package">The package node, with the marker the index recorded for it.</param>
    /// <param name="readText">Reads a virtual path through the file system service; null when the tool was built without one.</param>
    /// <param name="ct">The cancellation token.</param>
    public static async Task<DeclaredManifest> ReadAsync(RaggableNode package, Func<string, CancellationToken, Task<string?>>? readText, CancellationToken ct)
    {
        if (readText is null)
            return Nothing("no file system is wired to this tool: the manifest was not read");
        if (!package.Tags.TryGetValue("marker", out var marker) || string.IsNullOrEmpty(marker))
            return Nothing("the index recorded no manifest for this package");

        return marker switch
        {
            "csproj" => await ReadCsprojAsync(package, readText, ct).ConfigureAwait(false),
            "npm" => await ReadPackageJsonAsync(package, readText, ct).ConfigureAwait(false),
            _ => Nothing($"manifest kind '{marker}' is not read: only csproj and package.json are"),
        };
    }

    /// <summary>
    /// The <c>name</c> the <c>package.json</c> of an npm package declares, or null when it has none or cannot be read
    /// or parsed. The index names an npm package after its folder: a dependency is matched on this name instead.
    /// </summary>
    public static async Task<string?> ReadPackageNameAsync(RaggableNode package, Func<string, CancellationToken, Task<string?>> readText, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(readText);
        var (json, _) = await ReadManifestAsync(readText, Combine(package.VirtualFilePath, "package.json"), ct).ConfigureAwait(false);
        if (json is null) return null;
        try
        {
            using var document = JsonDocument.Parse(json, JsonOptions);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(name.GetString())
                ? name.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    private static DeclaredManifest Nothing(string note) => new([], note);

    private static string Combine(string directory, string file) => directory.TrimEnd('/') + "/" + file;

    // Null with a note when the manifest is absent, the mounts refuse it or the read fails. The note names the
    // virtual path only: the exception's message may carry a physical one.
    private static async Task<(string? Text, string? Note)> ReadManifestAsync(Func<string, CancellationToken, Task<string?>> readText, string path, CancellationToken ct)
    {
        var (text, failure) = await TryReadAsync(readText, path, ct).ConfigureAwait(false);
        return failure switch
        {
            ReadFailure.Denied => (null, $"manifest {path} is not readable under the mounts"),
            ReadFailure.Failed => (null, $"manifest {path} could not be read"),
            _ => text is null ? (null, $"manifest {path} was not found") : (text, null),
        };
    }

    private enum ReadFailure { None, Denied, Failed }

    private static async Task<(string? Text, ReadFailure Failure)> TryReadAsync(Func<string, CancellationToken, Task<string?>> readText, string path, CancellationToken ct)
    {
        try
        {
            return (await readText(path, ct).ConfigureAwait(false), ReadFailure.None);
        }
        catch (FileAccessDeniedException)
        {
            return (null, ReadFailure.Denied);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, ReadFailure.Failed);
        }
    }

    private static async Task<DeclaredManifest> ReadCsprojAsync(RaggableNode package, Func<string, CancellationToken, Task<string?>> readText, CancellationToken ct)
    {
        var path = Combine(package.VirtualFilePath, package.Name + ".csproj");
        var (xml, note) = await ReadManifestAsync(readText, path, ct).ConfigureAwait(false);
        if (xml is null) return Nothing(note!);

        List<(string Name, string? Version)> references;
        try
        {
            references = [.. Items(XDocument.Parse(xml), "PackageReference")];
        }
        catch (System.Xml.XmlException)
        {
            return Nothing($"manifest {path} is not well-formed XML");
        }

        Dictionary<string, string>? central = null;
        string? centralNote = null;
        if (references.Exists(r => r.Version is null))
            (central, centralNote) = await ReadCentralVersionsAsync(package.VirtualFilePath, readText, ct).ConfigureAwait(false);

        return new(
            [.. references.Select(r => new PackageDeclaredDependency
            {
                Name = r.Name,
                Version = r.Version ?? (central is not null && central.TryGetValue(r.Name, out var pinned) ? pinned : null),
            })],
            centralNote);
    }

    // The Include and the version of each item with the given name. The version comes from an attribute or a child
    // element, the override first. An Include holding several names yields one item per name, with the same version.
    private static IEnumerable<(string Name, string? Version)> Items(XDocument document, string itemName)
    {
        foreach (var item in document.Descendants().Where(e => e.Name.LocalName == itemName))
        {
            var include = (string?)item.Attribute("Include");
            if (string.IsNullOrWhiteSpace(include)) continue;
            var version = Value(item, "VersionOverride") ?? Value(item, "Version");
            foreach (var name in include.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                yield return (name, version);
        }
    }

    private static string? Value(XElement item, string name)
    {
        var value = (string?)item.Attribute(name)
            ?? item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
        value = value?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    // The nearest Directory.Packages.props at or above the project, as MSBuild finds it; the climb stops at
    // the first folder the mounts refuse (silently: a climb past the mount root is the usual end). A file found
    // that cannot be read or parsed gives no versions and a note.
    private static async Task<(Dictionary<string, string>? Versions, string? Note)> ReadCentralVersionsAsync(string projectDirectory, Func<string, CancellationToken, Task<string?>> readText, CancellationToken ct)
    {
        var segments = projectDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var path = Combine("/" + string.Join('/', segments), CentralVersions);
            var (xml, failure) = await TryReadAsync(readText, path, ct).ConfigureAwait(false);
            if (failure == ReadFailure.Denied) return (null, null);
            if (failure == ReadFailure.Failed)
                return (null, $"{path} could not be read: the versions it gives are missing");

            if (xml is not null)
            {
                try
                {
                    var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (name, version) in Items(XDocument.Parse(xml), "PackageVersion"))
                        if (version is not null) versions[name] = version;
                    return (versions, null);
                }
                catch (System.Xml.XmlException)
                {
                    return (null, $"{path} is not well-formed XML: the versions it gives are missing");
                }
            }

            if (segments.Count == 0) return (null, null);
            segments.RemoveAt(segments.Count - 1);
        }
    }

    private static async Task<DeclaredManifest> ReadPackageJsonAsync(RaggableNode package, Func<string, CancellationToken, Task<string?>> readText, CancellationToken ct)
    {
        var path = Combine(package.VirtualFilePath, "package.json");
        var (json, note) = await ReadManifestAsync(readText, path, ct).ConfigureAwait(false);
        if (json is null) return Nothing(note!);

        try
        {
            using var document = JsonDocument.Parse(json, JsonOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Nothing($"manifest {path} is not a JSON object");

            var declared = ImmutableArray.CreateBuilder<PackageDeclaredDependency>();
            foreach (var group in NpmGroups)
            {
                if (!document.RootElement.TryGetProperty(group, out var entries) || entries.ValueKind != JsonValueKind.Object) continue;
                foreach (var entry in entries.EnumerateObject())
                {
                    var version = entry.Value.ValueKind == JsonValueKind.String ? entry.Value.GetString() : null;
                    declared.Add(new PackageDeclaredDependency
                    {
                        Name = entry.Name,
                        Version = string.IsNullOrWhiteSpace(version) ? null : version,
                        Group = group,
                    });
                }
            }
            return new(declared.ToImmutable(), null);
        }
        catch (JsonException)
        {
            return Nothing($"manifest {path} is not well-formed JSON");
        }
    }
}
