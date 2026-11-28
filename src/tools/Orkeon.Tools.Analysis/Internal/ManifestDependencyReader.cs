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
/// </summary>
internal static class ManifestDependencyReader
{
    private const string CentralVersions = "Directory.Packages.props";

    private static readonly string[] NpmGroups =
        ["dependencies", "devDependencies", "peerDependencies", "optionalDependencies"];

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

    private static DeclaredManifest Nothing(string note) => new([], note);

    private static string Combine(string directory, string file) => directory.TrimEnd('/') + "/" + file;

    // Null with a note when the manifest is absent or the mounts refuse it.
    private static async Task<(string? Text, string? Note)> ReadManifestAsync(Func<string, CancellationToken, Task<string?>> readText, string path, CancellationToken ct)
    {
        try
        {
            var text = await readText(path, ct).ConfigureAwait(false);
            return text is null ? (null, $"manifest {path} was not found") : (text, null);
        }
        catch (FileAccessDeniedException)
        {
            return (null, $"manifest {path} is not readable under the mounts");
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
        if (references.Exists(r => r.Version is null))
            central = await ReadCentralVersionsAsync(package.VirtualFilePath, readText, ct).ConfigureAwait(false);

        return new(
            [.. references.Select(r => new PackageDeclaredDependency
            {
                Name = r.Name,
                Version = r.Version ?? (central is not null && central.TryGetValue(r.Name, out var pinned) ? pinned : null),
            })],
            null);
    }

    // The Include and the version (attribute or child element, VersionOverride first) of each item named itemName.
    private static IEnumerable<(string Name, string? Version)> Items(XDocument document, string itemName)
    {
        foreach (var item in document.Descendants().Where(e => e.Name.LocalName == itemName))
        {
            var name = ((string?)item.Attribute("Include"))?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            var version = Value(item, "VersionOverride") ?? Value(item, "Version");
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
    // the first folder the mounts refuse.
    private static async Task<Dictionary<string, string>?> ReadCentralVersionsAsync(string projectDirectory, Func<string, CancellationToken, Task<string?>> readText, CancellationToken ct)
    {
        var segments = projectDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var directory = "/" + string.Join('/', segments);
            string? xml;
            try
            {
                xml = await readText(Combine(directory, CentralVersions), ct).ConfigureAwait(false);
            }
            catch (FileAccessDeniedException)
            {
                return null;
            }

            if (xml is not null)
            {
                try
                {
                    var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (name, version) in Items(XDocument.Parse(xml), "PackageVersion"))
                        if (version is not null) versions[name] = version;
                    return versions;
                }
                catch (System.Xml.XmlException)
                {
                    return null;
                }
            }

            if (segments.Count == 0) return null;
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
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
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
