using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Orkeon.Analysis.Abstractions;
using Orkeon.Analysis.Adapters;
using Orkeon.Analysis.Abstractions.DTOs.Tools;
using Orkeon.Analysis.Abstractions.Interfaces;
using Orkeon.Analysis.Abstractions.Models;
using Orkeon.Analysis.TreeSitter;
using Orkeon.Analysis.Vectors;
using Orkeon.Domain.FileSystem;

namespace Orkeon.Analysis.Core;

public sealed class IncrementalReindexEngine
{
    private readonly Dictionary<string, ILanguageAdapter> _adaptersByLanguage;
    private readonly IFileSystemService _fileSystem;
    private readonly TreeSitterParserPool _pool;
    private readonly IReferenceResolver _resolver;
    private readonly IEmbeddingTextComposer _composer;
    private readonly IReadOnlyList<IFrameworkFingerprinter> _fingerprinters;
    private readonly INodeSummarizer _summarizer;
    private readonly IEmbeddingProvider? _embedder;
    private readonly IVectorStoreProvider? _vectorStore;

    public IncrementalReindexEngine(ILanguageAdapter adapter, IFileSystemService fileSystem)
        : this(
            [adapter ?? throw new ArgumentNullException(nameof(adapter))],
            fileSystem ?? throw new ArgumentNullException(nameof(fileSystem)))
    {
    }

    public IncrementalReindexEngine(IEnumerable<ILanguageAdapter> adapters, IFileSystemService fileSystem)
        : this(adapters,
               new FileSystemDiscoverer(fileSystem ?? throw new ArgumentNullException(nameof(fileSystem))),
               fileSystem,
               new TreeSitterParserPool(),
               new DefaultReferenceResolver(),
               new EmbeddingTextComposer())
    {
    }

    internal IncrementalReindexEngine(
        IEnumerable<ILanguageAdapter> adapters,
        IFileSystemDiscoverer discoverer,
        IFileSystemService fileSystem,
        TreeSitterParserPool pool,
        IReferenceResolver resolver,
        IEmbeddingTextComposer composer,
        RaggableEnrichmentServices? enrichment = null)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        enrichment ??= RaggableEnrichmentServices.None;
        ArgumentNullException.ThrowIfNull(discoverer);
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _composer = composer ?? throw new ArgumentNullException(nameof(composer));
        _fingerprinters = enrichment.Fingerprinters?.ToList() ?? [];
        _summarizer = enrichment.Summarizer ?? NullNodeSummarizer.Instance;
        _embedder = enrichment.Embedder;
        _vectorStore = enrichment.VectorStore;

        var map = new Dictionary<string, ILanguageAdapter>(StringComparer.OrdinalIgnoreCase);
        foreach (var adapter in adapters)
        {
            ArgumentNullException.ThrowIfNull(adapter);
            map[adapter.LanguageName] = adapter;
        }
        if (map.Count == 0) throw new ArgumentException("At least one adapter must be provided.", nameof(adapters));
        _adaptersByLanguage = map;
    }

    public Task<IncrementalReindexResult> ReindexAsync(
        RaggableTree currentTree,
        string virtualRoot,
        IReadOnlyList<string> changedFilePaths,
        IndexCodebaseRequest opts,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(currentTree);
        ArgumentException.ThrowIfNullOrEmpty(virtualRoot);
        ArgumentNullException.ThrowIfNull(changedFilePaths);
        ArgumentNullException.ThrowIfNull(opts);
        return ReindexCoreAsync(currentTree, virtualRoot, changedFilePaths, opts, ct);
    }

    private async Task<IncrementalReindexResult> ReindexCoreAsync(
        RaggableTree currentTree,
        string virtualRoot,
        IReadOnlyList<string> changedFilePaths,
        IndexCodebaseRequest opts,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var root = virtualRoot.TrimEnd('/');
        PrivateMountGuard.ThrowIfReached(_fileSystem, virtualRoot);
        var changedVirtual = NormalizeChangedPaths(changedFilePaths, root);
        foreach (var path in changedVirtual)
            PrivateMountGuard.ThrowIfReached(_fileSystem, path);
        changedVirtual.UnionWith(GoImportersOfChangedPackages(currentTree, changedVirtual));
        changedVirtual.UnionWith(PythonImportersOfNewFiles(currentTree, changedVirtual, root));

        var (keptNodes, removedNodeIds) = PartitionNodes(currentTree, changedVirtual);
        var removedIds = new HashSet<string>(removedNodeIds, StringComparer.Ordinal);
        var packageNodes = keptNodes.Where(n => n.Level == NodeLevel.L1_Package).ToList();
        var monorepo = keptNodes.FirstOrDefault(n => n.Level == NodeLevel.L0_Monorepo)
            ?? TreeAssembly.BuildMonorepoNode(root);
        foreach (var parent in keptNodes.Where(n => n.Level <= NodeLevel.L1_Package))
        {
            parent.ChildrenIdsMutable.RemoveAll(removedIds.Contains);
        }

        var unchangedNodes = keptNodes.Where(n => n.Level > NodeLevel.L1_Package).ToList();
        PurgeLinks(unchangedNodes, removedIds);
        var reusedFileCount = unchangedNodes.Select(n => n.VirtualFilePath).Distinct(StringComparer.Ordinal).Count();

        var parsed = new ChangedFiles();
        var ignore = opts.RespectGitignore
            ? await IgnoreFiles.LoadAsync(_fileSystem, root, GitignoreCandidates(changedVirtual, root), ct).ConfigureAwait(false)
            : null;
        foreach (var path in changedVirtual)
        {
            ct.ThrowIfCancellationRequested();
            await ParseChangedFileAsync(path, new ParseScope(root, opts, ignore, packageNodes, monorepo), parsed, ct).ConfigureAwait(false);
        }

        var newNodes = parsed.NewNodes;
        var filesParsed = parsed.FilesParsed;
        var newEdges = new List<RaggableEdge>();
        foreach (var (group, gb) in parsed.GraphBuildersByGroup)
        {
            var groupNodes = unchangedNodes.Where(n => string.Equals(DependencyGraphBuilder.GraphGroupOf(n.Language), group, StringComparison.OrdinalIgnoreCase));
            gb.RegisterPackages(packageNodes);
            newEdges.AddRange(await gb.BuildForFilesAsync(parsed.ChangedByGroup[group], groupNodes, _resolver, ct).ConfigureAwait(false));
        }

        foreach (var fp in _fingerprinters)
        {
            fp.Apply(newNodes, newEdges);
        }

        var allNodes = new List<RaggableNode>(keptNodes);
        allNodes.AddRange(newNodes);
        var nodesById = allNodes
            .GroupBy(n => n.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var newIds = new HashSet<string>(newNodes.Select(n => n.Id), StringComparer.Ordinal);

        // Edges held by the other files survive unless they point at a node that is gone; a target that never was
        // a node (an `ext::` id: a package, an unresolved call) stays. The changed files' own outgoing edges are the
        // ones just rebuilt.
        var keptEdges = currentTree.Edges
            .Where(e => nodesById.ContainsKey(e.FromId) && !newIds.Contains(e.FromId)
                && (nodesById.ContainsKey(e.ToId) || !removedIds.Contains(e.ToId)))
            .ToList();
        var changedCsprojs = changedVirtual.ToHashSet(StringComparer.Ordinal);
        var editedProjectIds = allNodes
            .Where(n => n.Kind == UniversalNodeKind.Package && changedCsprojs.Contains(ProjectGraphBuilder.CsprojPath(n)))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.Ordinal);
        keptEdges.RemoveAll(e => e.Kind == EdgeKind.ProjectDepends && editedProjectIds.Contains(e.FromId));
        newEdges.AddRange(await ProjectGraphBuilder.BuildProjectDependsAsync(
            allNodes,
            _fileSystem, changedCsprojs, ct).ConfigureAwait(false));
        keptEdges.RemoveAll(e => e.Kind is EdgeKind.Tests or EdgeKind.Documents);
        var keptIds = keptEdges.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        newEdges.AddRange(ProjectGraphBuilder.BuildContainsEdges(newNodes).Where(e => !keptIds.Contains(e.Id)));
        var addedSymbols = newNodes.Where(n => n.Level == NodeLevel.L3_Symbol).ToDictionary(n => n.Id, n => n.Name, StringComparer.Ordinal);
        var removedSymbols = currentTree.Nodes.Where(n => removedIds.Contains(n.Id) && n.Level == NodeLevel.L3_Symbol).ToList();
        var changedNames = addedSymbols.Where(p => !removedIds.Contains(p.Key)).Select(p => p.Value)
            .Concat(removedSymbols.Where(n => !addedSymbols.ContainsKey(n.Id)).Select(n => n.Name))
            .ToHashSet(StringComparer.Ordinal);
        newEdges.AddRange(await RelinkInboundCallsAsync(root, unchangedNodes, allNodes, nodesById, changedNames, keptEdges, ct).ConfigureAwait(false));
        ResolveMarkdownLinks(unchangedNodes, newNodes, allNodes, removedIds, changedVirtual, changedNames);
        var linkable = new List<RaggableEdge>(keptEdges);
        linkable.AddRange(newEdges);
        newEdges.AddRange(TestEdgeLinker.Link(allNodes, linkable));
        newEdges.AddRange(DocumentsEdgeLinker.Link(allNodes, linkable));
        foreach (var edge in keptEdges.Where(e => newIds.Contains(e.ToId)))
        {
            DependencyGraphBuilder.LinkNodes(edge.Kind, nodesById[edge.FromId], nodesById[edge.ToId]);
        }

        var allEdges = new List<RaggableEdge>(keptEdges);
        allEdges.AddRange(newEdges);

        var index = allNodes
            .Where(n => !string.IsNullOrEmpty(n.Fqn))
            .GroupBy(n => n.Fqn)
            .ToDictionary(g => g.Key, g => g.First());

        await EnrichNewNodesAsync(newNodes, index, opts, ct).ConfigureAwait(false);

        var tree = new RaggableTree(allNodes, allEdges, index);

        await SyncVectorStoreAsync(newNodes, removedNodeIds, index, ct).ConfigureAwait(false);

        return new IncrementalReindexResult(
            tree,
            ComputeIndexId(unchangedNodes, newNodes),
            filesParsed,
            reusedFileCount,
            newNodes.Count,
            removedNodeIds.Count)
        {
            AddedEdgeCount = newEdges.Count,
            RemovedEdgeCount = currentTree.Edges.Count - keptEdges.Count,
            FilesParsed = filesParsed,
            Elapsed = Stopwatch.GetElapsedTime(started),
            TotalNodeCount = allNodes.Count,
            TotalEdgeCount = allEdges.Count,
        };
    }

    // The .gitignore files that can govern a changed path: one per folder from the root down to the file's own.
    private static IEnumerable<string> GitignoreCandidates(IEnumerable<string> changedVirtual, string root)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal) { string.Empty };
        foreach (var path in changedVirtual)
        {
            var relative = path.StartsWith(root + "/", StringComparison.Ordinal) ? path[(root.Length + 1)..] : path;
            var parts = relative.Split('/');
            for (var depth = 1; depth < parts.Length; depth++)
                folders.Add(string.Join('/', parts[..depth]));
        }
        return folders.Select(f => f.Length == 0 ? ".gitignore" : $"{f}/.gitignore");
    }

    // A changed file of an indexed language is read and mapped; one that is excluded, ignored, unsupported or gone is skipped.
    private async Task ParseChangedFileAsync(
        string path,
        ParseScope scope,
        ChangedFiles parsed,
        CancellationToken ct)
    {
        var (root, opts, ignore, packageNodes, monorepo) = scope;
        if (ignore is not null && path.StartsWith(root + "/", StringComparison.Ordinal) && ignore.IsIgnored(path[(root.Length + 1)..])) return;
        var language = FileSystemDiscoverer.IndexableLanguage(root, path, opts.Exclude, opts.Languages);
        if (language is null) return;
        var isMarkdown = language == RaggableTreeBuilder.MarkdownLanguage;
        if (!isMarkdown && !_adaptersByLanguage.ContainsKey(language)) return;

        var source = await _fileSystem.TryReadAllTextAsync(path, ct).ConfigureAwait(false);
        if (source is null) return;

        parsed.FilesParsed++;
        if (isMarkdown)
        {
            parsed.NewNodes.AddRange(RaggableTreeBuilder.MarkdownMapper.Map(path, source));
            return;
        }

        var adapter = _adaptersByLanguage[language];
        var fileNodes = new UniversalSemanticMapper(adapter, _pool).ExtractNodes(path, source).ToList();
        parsed.NewNodes.AddRange(fileNodes);
        TreeAssembly.LinkToPackage(fileNodes, packageNodes, monorepo);
        GetOrCreateBuilder(parsed.GraphBuildersByGroup, adapter).RegisterFile(path, source, fileNodes, adapter);
        var group = DependencyGraphBuilder.GraphGroupOf(adapter.LanguageName);
        if (!parsed.ChangedByGroup.TryGetValue(group, out var paths))
        {
            paths = [];
            parsed.ChangedByGroup[group] = paths;
        }
        paths.Add(path);
    }

    // Unchanged files are not read: their calls come from the `calls:<name>` tags of their module nodes,
    // resolved through the injected resolver against the caller's own language, in the file order of the tree.
    private async Task<List<RaggableEdge>> RelinkInboundCallsAsync(
        string root,
        List<RaggableNode> unchangedNodes,
        List<RaggableNode> allNodes,
        Dictionary<string, RaggableNode> nodesById,
        HashSet<string> changedNames,
        List<RaggableEdge> keptEdges,
        CancellationToken ct)
    {
        var relinked = new List<RaggableEdge>();
        if (changedNames.Count == 0) return relinked;

        var fileRank = await FileRanksAsync(root, ct).ConfigureAwait(false);
        var knownIds = keptEdges.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var group in unchangedNodes.Where(n => n.Level == NodeLevel.L2_Module).GroupBy(n => DependencyGraphBuilder.GraphGroupOf(n.Language), StringComparer.OrdinalIgnoreCase))
        {
            var refs = InboundCallRefs(group, changedNames, nodesById);
            if (refs.Count == 0) continue;

            var symbols = SymbolsInFileOrder(allNodes, group.Key, fileRank);
            var resolved = await _resolver.ResolveAsync(refs, symbols, ct).ConfigureAwait(false);
            foreach (var edge in resolved.Where(e => knownIds.Add(e.Id)))
                relinked.Add(Relink(edge, keptEdges, nodesById));
        }

        return relinked;
    }

    // One resolved inbound edge, not seen before: the calls it supersedes are dropped and its two nodes linked.
    private static RaggableEdge Relink(RaggableEdge edge, List<RaggableEdge> keptEdges, Dictionary<string, RaggableNode> nodesById)
    {
        if (edge.Kind == EdgeKind.Calls) DropSupersededCalls(edge, keptEdges, nodesById);
        if (nodesById.TryGetValue(edge.FromId, out var from) && nodesById.TryGetValue(edge.ToId, out var to))
            DependencyGraphBuilder.LinkNodes(edge.Kind, from, to);
        return new RaggableEdge(edge.Id, edge.FromId, edge.ToId, edge.Kind);
    }

    // The calls the modules of one graph group make to a changed name, read from their `calls:<name>` tags.
    private static List<UnresolvedRef> InboundCallRefs(
        IEnumerable<RaggableNode> modules, HashSet<string> changedNames, Dictionary<string, RaggableNode> nodesById)
    {
        var refs = new List<UnresolvedRef>();
        foreach (var module in modules)
        {
            foreach (var name in changedNames)
            {
                if (!module.Tags.TryGetValue(DependencyGraphBuilder.CallsTagPrefix + name, out var owners)) continue;
                refs.AddRange(owners.Split('\n')
                    .Select(ownerId => nodesById.GetValueOrDefault(ownerId))
                    .Where(owner => owner is not null && !string.IsNullOrEmpty(owner.Fqn))
                    .Select(owner => new UnresolvedRef(owner!.Fqn, name, ReferenceKind.Call, new SourceLocation(owner.VirtualFilePath, 0, 0, string.Empty))));
            }
        }
        return refs;
    }

    // The named nodes of a graph group by Fqn: on a clash, the file listed last by the file system wins.
    private static Dictionary<string, RaggableNode> SymbolsInFileOrder(
        List<RaggableNode> allNodes, string group, Dictionary<string, int> fileRank)
    {
        var symbols = new Dictionary<string, RaggableNode>(StringComparer.Ordinal);
        foreach (var node in allNodes
            .Where(n => string.Equals(DependencyGraphBuilder.GraphGroupOf(n.Language), group, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(n.Fqn))
            .OrderBy(n => fileRank.GetValueOrDefault(n.VirtualFilePath, int.MaxValue)))
            symbols[node.Fqn] = node;
        return symbols;
    }

    // A caller holds one Calls edge per name: the resolver's new pick replaces the kept one, a node of that name or
    // the unresolved call the name was before it resolved.
    private static void DropSupersededCalls(RaggableEdge edge, List<RaggableEdge> keptEdges, Dictionary<string, RaggableNode> nodesById)
    {
        if (!nodesById.TryGetValue(edge.ToId, out var target) || !nodesById.TryGetValue(edge.FromId, out var caller)) return;
        foreach (var stale in keptEdges
            .Where(e => e.Kind == EdgeKind.Calls && e.FromId == edge.FromId && e.ToId != edge.ToId
                && (nodesById.TryGetValue(e.ToId, out var old) ? old.Name == target.Name : NamesUnresolved(e.ToId, target.Name)))
            .ToList())
        {
            keptEdges.Remove(stale);
            caller.CallIdsMutable.Remove(stale.ToId);
            if (nodesById.TryGetValue(stale.ToId, out var old)) old.CalledByIdsMutable.Remove(caller.Id);
        }
    }

    // `ext::unresolved::<raw name>`, whose raw name ends with this simple name (`trim`, `s.trim`, `A::trim`).
    private static bool NamesUnresolved(string targetId, string name)
    {
        const string Prefix = "ext::unresolved::";
        if (!targetId.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var raw = targetId.AsSpan(Prefix.Length);
        if (!raw.EndsWith(name, StringComparison.Ordinal)) return false;
        if (raw.Length == name.Length) return true;
        var before = raw[raw.Length - name.Length - 1];
        return before is '.' or ':';
    }

    // The order a full build discovers the files in is the file system's listing (no file is read).
    private async Task<Dictionary<string, int>> FileRanksAsync(string root, CancellationToken ct)
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        await foreach (var entry in _fileSystem.EnumerateFilesAsync(root, new VirtualEnumerationOptions(Recursive: true), ct).ConfigureAwait(false))
        {
            if (entry.Kind == VirtualEntryKind.File) ranks.TryAdd(entry.VirtualPath, ranks.Count);
        }
        return ranks;
    }

    // Unchanged files are not read: their links come from the `target:` tags, and only those whose target
    // file or name is added or removed by the changed set are resolved again.
    private static void ResolveMarkdownLinks(
        List<RaggableNode> unchangedNodes,
        List<RaggableNode> newNodes,
        List<RaggableNode> allNodes,
        HashSet<string> removedIds,
        IReadOnlyCollection<string> changedPaths,
        HashSet<string> changedNames)
    {
        var changedFiles = changedPaths.Select(p => p[(p.LastIndexOf('/') + 1)..]).ToHashSet(StringComparer.Ordinal);
        var affected = new List<RaggableNode>();
        foreach (var link in unchangedNodes.Where(n => n.Kind == UniversalNodeKind.Link))
        {
            foreach (var key in link.Tags.Keys.Where(k => k.StartsWith("resolved:", StringComparison.Ordinal) && removedIds.Contains(k["resolved:".Length..])).ToList())
                link.TagsMutable.Remove(key);

            var target = link.Tags.Keys.Single(k => k.StartsWith("target:", StringComparison.Ordinal))["target:".Length..].Split('#')[0];
            var name = target[(target.LastIndexOf('/') + 1)..];
            if (!link.Tags.Keys.Any(k => k.StartsWith("resolved:", StringComparison.Ordinal))
                && (changedFiles.Contains(name) || changedNames.Contains(name)))
                affected.Add(link);
        }

        affected.AddRange(newNodes);
        if (!affected.Any(n => n.Kind == UniversalNodeKind.Link)) return;
        RaggableTreeBuilder.ResolveMarkdownLinks(affected, new MarkdownLinkIndex(allNodes));
    }

    private static string ComputeIndexId(List<RaggableNode> unchangedNodes, List<RaggableNode> newNodes)
    {
        var sb = new StringBuilder();
        foreach (var node in unchangedNodes.Concat(newNodes).OrderBy(n => n.Id, StringComparer.Ordinal))
        {
            sb.Append(node.Id).Append(':').Append(node.Sha256).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private async System.Threading.Tasks.Task EnrichNewNodesAsync(
        List<RaggableNode> newNodes,
        Dictionary<string, RaggableNode> index,
        IndexCodebaseRequest opts,
        CancellationToken ct)
    {
        if (newNodes.Count == 0) return;

        if (opts.EnrichWithLlm)
        {
            await _summarizer.SummarizeAsync(newNodes, index, ct).ConfigureAwait(false);
        }

        _composer.ApplyToAll(newNodes, index);

        if (_embedder is not null)
        {
            await _embedder.EmbedAsync(newNodes, opts.EmbeddingModel, ct).ConfigureAwait(false);
        }
    }

    private DependencyGraphBuilder GetOrCreateBuilder(
        Dictionary<string, DependencyGraphBuilder> builders, ILanguageAdapter adapter)
    {
        var group = DependencyGraphBuilder.GraphGroupOf(adapter.LanguageName);
        if (!builders.TryGetValue(group, out var gb))
        {
            gb = new DependencyGraphBuilder(adapter, _pool);
            builders[group] = gb;
        }
        return gb;
    }

    private async System.Threading.Tasks.Task SyncVectorStoreAsync(
        List<RaggableNode> newNodes,
        List<string> removedNodeIds,
        Dictionary<string, RaggableNode> index,
        CancellationToken ct)
    {
        if (_vectorStore is null) return;

        if (removedNodeIds.Count > 0)
        {
            await _vectorStore.DeleteAsync(removedNodeIds, ct).ConfigureAwait(false);
        }
        if (newNodes.Count > 0)
        {
            var newDocs = VectorDocumentFactory.FromTree(new RaggableTree(newNodes, [], index));
            if (newDocs.Count > 0)
            {
                await _vectorStore.IndexAsync(newDocs, ct).ConfigureAwait(false);
            }
        }
    }

    // A Go import edge reaches every file of the imported package: when a package gains or loses a file, the
    // files importing it are re-resolved with the changed ones.
    private static IEnumerable<string> GoImportersOfChangedPackages(RaggableTree tree, HashSet<string> changed)
    {
        var changedGo = changed.Where(p => p.EndsWith(".go", StringComparison.Ordinal)).ToList();
        if (changedGo.Count == 0) return [];
        var knownFiles = tree.Nodes
            .Where(n => n.Level == NodeLevel.L2_Module && n.Language == "go")
            .Select(n => n.VirtualFilePath)
            .ToHashSet(StringComparer.Ordinal);
        var dirs = changedGo.Where(p => !knownFiles.Contains(p)).Select(DirectoryOf).ToHashSet(StringComparer.Ordinal);
        if (dirs.Count == 0) return [];
        var packageModules = tree.Nodes
            .Where(n => n.Level == NodeLevel.L2_Module && n.Language == "go" && dirs.Contains(DirectoryOf(n.VirtualFilePath)))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (packageModules.Count == 0) return [];
        var importerModules = tree.Edges
            .Where(e => e.Kind == EdgeKind.Imports && packageModules.Contains(e.ToId))
            .Select(e => e.FromId)
            .ToHashSet(StringComparer.Ordinal);
        return tree.Nodes
            .Where(n => n.Level == NodeLevel.L2_Module && importerModules.Contains(n.Id))
            .Select(n => n.VirtualFilePath);
    }

    // A Python import is resolved against the files of the index (#406): a file that joins the tree may be
    // the module an import already names. The importers re-resolved with it are those the tree lets us
    // find: a module whose import went to the external node of a name the new path holds (a folder or the
    // file itself: `import pkg.new` drew `ext::pypi::pkg`), or to the `__init__.py` of a package above the
    // new file (`from pkg import new` drew the package). An import that drew no edge is not found here.
    private static IEnumerable<string> PythonImportersOfNewFiles(RaggableTree tree, HashSet<string> changed, string root)
    {
        var changedPython = changed.Where(p => p.EndsWith(".py", StringComparison.Ordinal)).ToList();
        if (changedPython.Count == 0) return [];
        var modules = tree.Nodes
            .Where(n => n.Level == NodeLevel.L2_Module && n.Language == "python")
            .ToDictionary(n => n.VirtualFilePath, StringComparer.Ordinal);
        var added = changedPython.Where(p => !modules.ContainsKey(p)).ToList();
        if (added.Count == 0) return [];

        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in added) CollectPythonImportTargets(path, root, modules, targets);

        var importers = tree.Edges
            .Where(e => e.Kind == EdgeKind.Imports && targets.Contains(e.ToId))
            .Select(e => e.FromId)
            .ToHashSet(StringComparer.Ordinal);
        return modules.Values.Where(n => importers.Contains(n.Id)).Select(n => n.VirtualFilePath);
    }

    // The external-node ids and the enclosing packages' `__init__.py` modules an import of the new file may have drawn.
    private static void CollectPythonImportTargets(
        string path,
        string root,
        Dictionary<string, RaggableNode> modules,
        HashSet<string> targets)
    {
        // Only the part of the path below the indexed root can be a module name of the project.
        var below = path.StartsWith(root + "/", StringComparison.Ordinal) ? path[(root.Length + 1)..] : path;
        var segments = below.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            var name = segment.EndsWith(".py", StringComparison.Ordinal) ? segment[..^3] : segment;
            targets.Add($"ext::pypi::{name}");
        }
        for (var dir = DirectoryOf(path); dir.Length >= root.Length && dir.Length > 0; dir = DirectoryOf(dir))
        {
            if (modules.TryGetValue($"{dir}/__init__.py", out var package)) targets.Add(package.Id);
        }
    }

    private static string DirectoryOf(string path) => path[..Math.Max(path.LastIndexOf('/'), 0)];

    private static HashSet<string> NormalizeChangedPaths(IReadOnlyList<string> paths, string rootVirtual)
    {
        var root = rootVirtual.TrimEnd('/');
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            var normalized = path.Replace('\\', '/');
            if (normalized.StartsWith('/'))
            {
                set.Add(normalized.TrimEnd('/'));
            }
            else
            {
                set.Add($"{root}/{normalized.TrimStart('/').TrimEnd('/')}");
            }
        }
        return set;
    }

    private static (List<RaggableNode> Kept, List<string> RemovedIds) PartitionNodes(
        RaggableTree currentTree,
        HashSet<string> changedVirtual)
    {
        var kept = new List<RaggableNode>();
        var removed = new List<string>();
        foreach (var node in currentTree.Nodes)
        {
            if (node.Level > NodeLevel.L1_Package && changedVirtual.Contains(node.VirtualFilePath)) removed.Add(node.Id);
            else kept.Add(node);
        }
        return (kept, removed);
    }

    private static void PurgeLinks(List<RaggableNode> nodes, HashSet<string> removedIds)
    {
        foreach (var node in nodes)
        {
            node.ImportIdsMutable.RemoveAll(removedIds.Contains);
            node.ImportedByIdsMutable.RemoveAll(removedIds.Contains);
            node.CallIdsMutable.RemoveAll(removedIds.Contains);
            node.CalledByIdsMutable.RemoveAll(removedIds.Contains);
            node.ExtendsIdsMutable.RemoveAll(removedIds.Contains);
            node.ImplementsIdsMutable.RemoveAll(removedIds.Contains);
        }
    }

    // What every changed file of one reindex is parsed against.
    private sealed record ParseScope(
        string Root,
        IndexCodebaseRequest Opts,
        IgnoreFiles? Ignore,
        List<RaggableNode> PackageNodes,
        RaggableNode Monorepo);

    // What the parse of the changed files collects for the graph rebuild.
    private sealed class ChangedFiles
    {
        public Dictionary<string, DependencyGraphBuilder> GraphBuildersByGroup { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string>> ChangedByGroup { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<RaggableNode> NewNodes { get; } = [];
        public int FilesParsed { get; set; }
    }
}

public sealed record IncrementalReindexResult(
    RaggableTree Tree,
    string IndexId,
    int ChangedFileCount,
    int ReusedFileCount,
    int AddedNodeCount,
    int RemovedNodeCount)
{
    public int AddedEdgeCount { get; init; }
    public int RemovedEdgeCount { get; init; }
    public int FilesParsed { get; init; }
    public TimeSpan Elapsed { get; init; }
    public int TotalNodeCount { get; init; }
    public int TotalEdgeCount { get; init; }
}
