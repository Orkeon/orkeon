using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Orkeon.Analysis.Abstractions;
using Orkeon.Analysis.Abstractions.DTOs.Queries;
using Orkeon.Analysis.Abstractions.DTOs.Tools;
using Orkeon.Analysis.Abstractions.Interfaces;
using Orkeon.Analysis.Abstractions.Models;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools;
using Orkeon.Tools.Abstractions.Base;
using Orkeon.Tools.Analysis.Internal;
using Orkeon.Domain.Attributes;

namespace Orkeon.Tools.Analysis;

[ToolContract("package_summary", ActsOnWorkspace = true)]
public sealed class PackageSummaryTool : ToolBase<PackageSummaryRequest, PackageSummaryResponse>
{
    private static readonly HashSet<string> EntryPointNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "main", "__main__", "program", "index",
    };

    private readonly IRaggableStore _store;
    // The manifest read of include_declared, through the file system service; null when built without one.
    private readonly Func<string, CancellationToken, Task<string?>>? _readManifest;

    public PackageSummaryTool(IRaggableStore store, ILogger<PackageSummaryTool>? logger = null) : base(logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Creates the tool with the file system <c>include_declared</c> reads manifests through (#501).</summary>
    public PackageSummaryTool(IRaggableStore store, IFileSystemService fileSystem, ILogger<PackageSummaryTool>? logger = null) : this(store, logger)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        _readManifest = fileSystem.TryReadAllTextAsync;
    }

    public override string Name => "package_summary";
    public override string Description => "What is in this package? Returns the file and symbol counts of one package by FQN (an L1_Package entry of codebase_map), its entry points, its public exports and the indexed packages it depends on, at most max_exports exports (50), truncated when the list was cut. dependencies holds indexed packages only. include_external adds the import targets that resolve to no indexed module, as dependency_graph names them (ext::dotnet::…; for TypeScript ext::npm:: and the module specifier as written, such as lodash/fp, node:fs or a sibling workspace package imported by name): not package ids. For package ids and versions, include_declared: what the csproj PackageReference items or the package.json dependency groups declare, as written (MSBuild not evaluated: no Condition, no imported file), each with the FQN of the indexed package of that name in the same ecosystem when exactly one matches. For the dependency edges between packages, dependency_graph.";

    /// <summary>Declared access class for permission gates.</summary>
    public override ToolAccess Access => ToolAccess.Read;

    // A small model fills every optional field and sends 0: refuse it rather than return an empty result.
    protected override string? ValidateTypedRequest(PackageSummaryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxExports < 1)
            return $"max_exports must be at least 1 (got {request.MaxExports}); omit it for the default of 50";
        return null;
    }

    protected override Task<PackageSummaryResponse> ExecuteTypedAsync(PackageSummaryRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ExecuteTypedCoreAsync(request, cancellationToken);
    }

    private async Task<PackageSummaryResponse> ExecuteTypedCoreAsync(PackageSummaryRequest request, CancellationToken cancellationToken)
    {
        var package = await _store.GetAsync(request.Fqn, cancellationToken).ConfigureAwait(false);
        if (package is null) throw await FqnSuggestions.BuildAsync(_store, request.Fqn, cancellationToken).ConfigureAwait(false);

        var children = await _store.GetChildrenAsync(package.Id, cancellationToken).ConfigureAwait(false);
        var modules = children.Where(c => c.Level == NodeLevel.L2_Module).ToList();
        var symbols = await LoadSymbolsAsync(modules, cancellationToken).ConfigureAwait(false);

        var exports = ImmutableArray<string>.Empty;
        var truncated = false;
        if (request.IncludePublicExports)
            (exports, truncated) = SelectExports(symbols, request.MaxExports);

        var deps = ImmutableArray<string>.Empty;
        var external = ImmutableArray<string>.Empty;
        if (request.IncludeDependencies || request.IncludeExternal)
        {
            var collected = await CollectDependenciesAsync(package, modules, cancellationToken).ConfigureAwait(false);
            if (request.IncludeDependencies) deps = collected.Indexed;
            if (request.IncludeExternal) external = collected.External;
        }

        var declared = request.IncludeDeclared
            ? await ReadDeclaredAsync(package, cancellationToken).ConfigureAwait(false)
            : new DeclaredManifest([], null);

        var entryPoints = modules
            .Where(m => EntryPointNames.Contains(Path.GetFileNameWithoutExtension(m.Name)))
            .Select(m => m.Fqn)
            .ToImmutableArray();

        return new PackageSummaryResponse
        {
            Fqn = package.Fqn,
            Name = package.Name,
            FileCount = modules.Count,
            SymbolCount = symbols.Count,
            EntryPoints = entryPoints,
            PublicExports = exports,
            Dependencies = deps,
            ExternalDependencies = external,
            DeclaredDependencies = declared.Dependencies,
            DeclaredNote = declared.Note,
            SummaryShort = package.SemanticSummary,
            Truncated = truncated,
        };
    }

    private async Task<List<RaggableNode>> LoadSymbolsAsync(List<RaggableNode> modules, CancellationToken cancellationToken)
    {
        var symbols = new List<RaggableNode>();
        foreach (var module in modules)
        {
            var moduleSymbols = await _store.GetChildrenAsync(module.Id, cancellationToken).ConfigureAwait(false);
            symbols.AddRange(moduleSymbols.Where(c => c.Level == NodeLevel.L3_Symbol));
        }

        return symbols;
    }

    private static (ImmutableArray<string> Exports, bool Truncated) SelectExports(List<RaggableNode> symbols, int maxExports)
    {
        var publics = symbols
            .Where(s => s.Modifiers.Contains("public") || s.EffectiveKind is UniversalNodeKind.Class
                or UniversalNodeKind.Interface or UniversalNodeKind.Function or UniversalNodeKind.Method)
            .Select(s => s.Fqn)
            .ToList();
        var truncated = publics.Count > maxExports;
        if (truncated)
            publics = publics.Take(maxExports).ToList();
        return ([.. publics], truncated);
    }

    private async Task<DeclaredManifest> ReadDeclaredAsync(RaggableNode package, CancellationToken cancellationToken)
    {
        var declared = await ManifestDependencyReader.ReadAsync(package, _readManifest, cancellationToken).ConfigureAwait(false);
        return declared with { Dependencies = await WithIndexedFqnAsync(package, declared.Dependencies, cancellationToken).ConfigureAwait(false) };
    }

    // Listing the packages of the index, a page at a time.
    private const int PackagePage = 500;

    // The indexed package a declared name stands for, in the ecosystem of the manifest that declares it: a csproj
    // dependency is a csproj package of that name, ignoring case (NuGet ids are); a package.json dependency is an
    // npm package whose own package.json declares that exact name (the index names an npm package after its folder).
    // Two packages answering to one name leave the FQN out rather than pick one. One pass over the index's packages.
    private async Task<ImmutableArray<PackageDeclaredDependency>> WithIndexedFqnAsync(
        RaggableNode package, ImmutableArray<PackageDeclaredDependency> declared, CancellationToken cancellationToken)
    {
        if (declared.IsEmpty || !package.Tags.TryGetValue("marker", out var marker)) return declared;
        var npm = marker == "npm";
        if (npm && _readManifest is null) return declared;

        var byName = await IndexPackagesByNameAsync(marker, npm, cancellationToken).ConfigureAwait(false);

        return [.. declared.Select(d =>
            byName.TryGetValue(d.Name, out var fqns) && fqns.Count == 1
                ? d with { Fqn = fqns[0] }
                : d)];
    }

    private async Task<Dictionary<string, List<string>>> IndexPackagesByNameAsync(string marker, bool npm, CancellationToken cancellationToken)
    {
        var byName = new Dictionary<string, List<string>>(npm ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var tags = new Dictionary<string, string> { ["marker"] = marker }.ToImmutableDictionary();
        for (var skip = 0; ; skip += PackagePage)
        {
            var page = await _store.QueryAsync(
                new NodeQuery { Level = NodeLevel.L1_Package, Tags = tags, Skip = skip, Take = PackagePage }, cancellationToken).ConfigureAwait(false);
            await AddPageAsync(byName, page, marker, npm, cancellationToken).ConfigureAwait(false);
            if (page.Count < PackagePage) break;
        }

        return byName;
    }

    private async Task AddPageAsync(
        Dictionary<string, List<string>> byName, IReadOnlyList<RaggableNode> page, string marker, bool npm, CancellationToken cancellationToken)
    {
        foreach (var candidate in page.Where(p => p.Tags.TryGetValue("marker", out var m) && m == marker))
        {
            var name = npm
                ? await ManifestDependencyReader.ReadPackageNameAsync(candidate, _readManifest!, cancellationToken).ConfigureAwait(false)
                : candidate.Name;
            if (string.IsNullOrEmpty(name)) continue;
            if (!byName.TryGetValue(name, out var fqns)) byName[name] = fqns = [];
            fqns.Add(candidate.Fqn);
        }
    }

    private const string ExternalPrefix = "ext::";

    // The index puts Imports edges between modules, never on a package: a package depends on the
    // packages holding the targets of its modules' imports. External targets have no package: they are
    // returned apart, by their ext:: FQN, whether or not the store keeps a node for them.
    private async Task<(ImmutableArray<string> Indexed, ImmutableArray<string> External)> CollectDependenciesAsync(
        RaggableNode package, IReadOnlyList<RaggableNode> modules, CancellationToken cancellationToken)
    {
        var targetIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            var edges = await _store.GetEdgesAsync(module.Id, EdgeKind.Imports, Direction.Forward, cancellationToken).ConfigureAwait(false);
            foreach (var edge in edges) targetIds.Add(edge.ToId);
        }
        if (targetIds.Count == 0) return ([], []);

        var targets = await _store.GetManyAsync(targetIds, cancellationToken).ConfigureAwait(false);
        var parentIds = targets
            .Select(t => t.ParentId)
            .Where(id => !string.IsNullOrEmpty(id) && id != package.Id)
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var parents = await _store.GetManyAsync(parentIds, cancellationToken).ConfigureAwait(false);
        // A target the store keeps no node for is still named by the id of its edge.
        var kept = targets.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        ImmutableArray<string> external = [.. targets.Select(t => t.Fqn)
            .Concat(targetIds.Where(id => !kept.Contains(id)))
            .Where(fqn => fqn.StartsWith(ExternalPrefix, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
        ImmutableArray<string> indexed = [.. parents
            .Where(p => p.Level == NodeLevel.L1_Package)
            .Select(p => p.Fqn)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
        return (indexed, external);
    }
}
