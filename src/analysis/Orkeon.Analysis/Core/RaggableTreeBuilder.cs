using System.Diagnostics;
using Orkeon.Analysis.Abstractions;
using Orkeon.Analysis.Abstractions.DTOs.Tools;
using Orkeon.Analysis.Adapters;
using Orkeon.Analysis.Abstractions.Interfaces;
using Orkeon.Analysis.Abstractions.Models;
using Orkeon.Analysis.TreeSitter;
using Orkeon.Analysis.Vectors;
using Orkeon.Domain.FileSystem;

namespace Orkeon.Analysis.Core;

/// <summary>
/// Orchestrates the indexing pipeline that turns a codebase into a RaggableTree.
/// </summary>
public sealed class RaggableTreeBuilder
{
    private readonly Dictionary<string, ILanguageAdapter> _adaptersByLanguage;
    private readonly IFileSystemDiscoverer _discoverer;
    private readonly IFileSystemService _fileSystem;
    private readonly TreeSitterParserPool _pool;
    private readonly IReferenceResolver _resolver;
    private readonly IEmbeddingTextComposer _composer;
    private readonly IReadOnlyList<IFrameworkFingerprinter> _fingerprinters;
    private readonly INodeSummarizer _summarizer;
    private readonly IEmbeddingProvider? _embedder;
    private readonly IVectorStoreProvider? _vectorStore;
    private readonly IProgress<IndexBuildProgress>? _buildProgress;

    internal const string MarkdownLanguage = "markdown";
    internal static readonly MarkdownDocumentMapper MarkdownMapper = new();

    // A Markdown mapper per extraction thread: its YAML deserializer is not documented as thread-safe.
    private static readonly ThreadLocal<MarkdownDocumentMapper> ThreadMarkdownMappers = new(() => new MarkdownDocumentMapper());

    public RaggableTreeBuilder(ILanguageAdapter adapter, IFileSystemService fileSystem)
        : this(
            [adapter ?? throw new ArgumentNullException(nameof(adapter))],
            fileSystem ?? throw new ArgumentNullException(nameof(fileSystem)))
    {
    }

    public RaggableTreeBuilder(IEnumerable<ILanguageAdapter> adapters, IFileSystemService fileSystem)
        : this(adapters,
               new FileSystemDiscoverer(fileSystem ?? throw new ArgumentNullException(nameof(fileSystem))),
               fileSystem,
               new TreeSitterParserPool(),
               new DefaultReferenceResolver(),
               new EmbeddingTextComposer())
    {
    }

    internal RaggableTreeBuilder(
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
        _discoverer = discoverer ?? throw new ArgumentNullException(nameof(discoverer));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _composer = composer ?? throw new ArgumentNullException(nameof(composer));
        _fingerprinters = enrichment.Fingerprinters?.ToList() ?? [];
        _summarizer = enrichment.Summarizer ?? NullNodeSummarizer.Instance;
        _embedder = enrichment.Embedder;
        _vectorStore = enrichment.VectorStore;
        _buildProgress = enrichment.BuildProgress;

        var map = new Dictionary<string, ILanguageAdapter>(StringComparer.OrdinalIgnoreCase);
        foreach (var adapter in adapters)
        {
            ArgumentNullException.ThrowIfNull(adapter);
            map[adapter.LanguageName] = adapter;
        }
        if (map.Count == 0) throw new ArgumentException("At least one adapter must be provided.", nameof(adapters));
        _adaptersByLanguage = map;
    }

    public Task<BuildResult> BuildAsync(
        string virtualRoot,
        IndexCodebaseRequest opts,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(virtualRoot);
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentOutOfRangeException.ThrowIfNegative(opts.MaxParallelism);
        return ReportingDoneAsync(BuildCoreAsync(virtualRoot, opts, ct));
    }

    /// <summary>
    /// Builds from a discovery the caller already ran with the options of <paramref name="opts"/>, so its files are
    /// not enumerated and hashed again.
    /// </summary>
    public Task<BuildResult> BuildAsync(
        DiscoveryResult discovery,
        IndexCodebaseRequest opts,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentOutOfRangeException.ThrowIfNegative(opts.MaxParallelism);
        return ReportingDoneAsync(BuildFromDiscoveryAsync(discovery, opts, ct));
    }

    /// <summary>The discovery request <see cref="BuildAsync(string, IndexCodebaseRequest, CancellationToken)"/> runs.</summary>
    public static DiscoveryRequest DiscoveryRequestOf(string virtualRoot, IndexCodebaseRequest opts)
    {
        ArgumentException.ThrowIfNullOrEmpty(virtualRoot);
        ArgumentNullException.ThrowIfNull(opts);
        return new DiscoveryRequest
        {
            RootPath = virtualRoot,
            Languages = opts.Languages,
            Exclude = opts.Exclude,
            RespectGitignore = opts.RespectGitignore,
        };
    }

    // A Markdown file is mapped on its own; a file of a supported language is mapped and kept with its source for
    // its graph. Touches no shared state: files are extracted in parallel, then merged in discovery order.
    private async Task<ExtractedFile?> ExtractFileAsync(DiscoveredFile file, CancellationToken ct)
    {
        PrivateMountGuard.ThrowIfReached(_fileSystem, file.VirtualPath);
        if (file.Language == MarkdownLanguage)
        {
            var markdown = await _fileSystem.TryReadAllTextAsync(file.VirtualPath, ct).ConfigureAwait(false);
            return markdown is null
                ? null
                : new ExtractedFile(file, ThreadMarkdownMappers.Value!.Map(file.VirtualPath, markdown), null, null);
        }

        if (!_adaptersByLanguage.TryGetValue(file.Language, out var adapter)) return null;

        var source = await _fileSystem.TryReadAllTextAsync(file.VirtualPath, ct).ConfigureAwait(false);
        if (source is null) return null;

        var mapper = new UniversalSemanticMapper(adapter, _pool);
        return new ExtractedFile(file, mapper.ExtractNodes(file.VirtualPath, source), source, adapter);
    }

    // Sequential: the node list and the graph builders keep the order of discovery, so the index does not depend
    // on the degree of parallelism.
    private void MergeFile(
        ExtractedFile extracted,
        List<RaggableNode> allNodes,
        List<RaggableNode> packageNodes,
        RaggableNode monorepo,
        Dictionary<string, DependencyGraphBuilder> graphBuildersByGroup)
    {
        if (extracted.Adapter is null)
        {
            allNodes.AddRange(extracted.Nodes);
            return;
        }

        TreeAssembly.LinkToPackage(extracted.Nodes, packageNodes, monorepo);
        allNodes.AddRange(extracted.Nodes);

        GetOrCreateBuilder(graphBuildersByGroup, extracted.Adapter)
            .RegisterFile(extracted.File.VirtualPath, extracted.Source!, extracted.Nodes, extracted.Adapter);
    }

    // Reports Done once the build has ended, however it ended, so a progress bar never outlives the build (#515).
    // A failed build keeps its own exception: a sink throwing on Done then is ignored rather than hiding it.
    private async Task<BuildResult> ReportingDoneAsync(Task<BuildResult> build)
    {
        BuildResult result;
        try
        {
            result = await build.ConfigureAwait(false);
        }
        catch
        {
            try
            {
                ReportDone();
            }
            catch (Exception sinkFailure) when (sinkFailure is not OutOfMemoryException)
            {
                // The build's exception is the one the caller must see.
            }
            throw;
        }
        ReportDone();
        return result;
    }

    private void ReportDone() => _buildProgress?.Report(new IndexBuildProgress(IndexBuildPhase.Done, 0, 0));

    private async Task<BuildResult> BuildCoreAsync(
        string virtualRoot,
        IndexCodebaseRequest opts,
        CancellationToken ct)
    {
        // Phase 1 — Discover (RootPath is a virtual path, resolved by FileSystemDiscoverer via VFS)
        _buildProgress?.Report(new IndexBuildProgress(IndexBuildPhase.Discovery, 0, 0));
        var discovery = await _discoverer.DiscoverAllAsync(DiscoveryRequestOf(virtualRoot, opts), ct).ConfigureAwait(false);
        return await BuildFromDiscoveryAsync(discovery, opts, ct).ConfigureAwait(false);
    }

    private async Task<BuildResult> BuildFromDiscoveryAsync(
        DiscoveryResult discovery,
        IndexCodebaseRequest opts,
        CancellationToken ct)
    {
        var allNodes = new List<RaggableNode>();
        var monorepo = TreeAssembly.BuildMonorepoNode(discovery.RootPath);
        allNodes.Add(monorepo);
        var packageNodes = TreeAssembly.BuildPackageNodes(monorepo, discovery.Packages, discovery.RootPath);
        allNodes.AddRange(packageNodes);
        await GoModuleFile.TagPackagesAsync(packageNodes, _fileSystem, ct).ConfigureAwait(false);

        // Phase 2/3 — Parse + Extract per file
        var graphBuildersByGroup = new Dictionary<string, DependencyGraphBuilder>(StringComparer.OrdinalIgnoreCase);
        var files = discovery.Files;
        var extracted = new ExtractedFile?[files.Length];
        var progressGate = new object();
        var reportedFiles = 0;
        var parallelism = new ParallelOptions
        {
            MaxDegreeOfParallelism = opts.MaxParallelism == 0 ? Environment.ProcessorCount : opts.MaxParallelism,
            CancellationToken = ct,
        };
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Length), parallelism, async (i, token) =>
        {
            // The count and its report share one lock: values reach the sink in increasing order, each once.
            if (_buildProgress is not null)
            {
                lock (progressGate)
                {
                    _buildProgress.Report(new IndexBuildProgress(IndexBuildPhase.Parse, ++reportedFiles, files.Length));
                }
            }

            extracted[i] = await ExtractFileAsync(files[i], token).ConfigureAwait(false);
        }).ConfigureAwait(false);
        foreach (var file in extracted)
        {
            if (file is { } f) MergeFile(f, allNodes, packageNodes, monorepo, graphBuildersByGroup);
        }

        ResolveMarkdownLinks(allNodes, new MarkdownLinkIndex(allNodes));

        // Phase 3b — Resolve dependencies per graph group (DependencyGraphBuilder.GraphGroupOf)
        _buildProgress?.Report(new IndexBuildProgress(IndexBuildPhase.Resolve, 0, 0));
        var allEdges = new List<RaggableEdge>();
        foreach (var gb in graphBuildersByGroup.Values)
        {
            gb.RegisterPackages(packageNodes);
            var edges = await gb.BuildDependenciesAsync(_resolver, ct).ConfigureAwait(false);
            allEdges.AddRange(edges);
        }
        allEdges.AddRange(await ProjectGraphBuilder.BuildEdgesAsync(allNodes, _fileSystem, ct).ConfigureAwait(false));
        allEdges.AddRange(TestEdgeLinker.Link(allNodes, allEdges));
        allEdges.AddRange(DocumentsEdgeLinker.Link(allNodes, allEdges));

        // Phase 3c — Fingerprinters
        foreach (var fp in _fingerprinters)
        {
            fp.Apply(allNodes, allEdges);
        }

        // Phase 3d — Apply RootAlias (optional): rewrite virtual-root prefix in every FQN.
        // Makes FQN independent of the mount alias and cleaner to display.
        if (!string.IsNullOrEmpty(opts.RootAlias))
        {
            ApplyRootAlias(allNodes, monorepo.VirtualFilePath, opts.RootAlias);
        }

        // Phase 4 — LLM enrichment (optional)
        var index = allNodes
            .Where(n => !string.IsNullOrEmpty(n.Fqn))
            .GroupBy(n => n.Fqn)
            .ToDictionary(g => g.Key, g => g.First());

        if (opts.EnrichWithLlm)
        {
            _buildProgress?.Report(new IndexBuildProgress(IndexBuildPhase.Enrich, 0, 0));
            await _summarizer.SummarizeAsync(allNodes, index, ct).ConfigureAwait(false);
        }

        // Phase 5a — Compose embedding text
        _composer.ApplyToAll(allNodes, index);

        // Phase 5b — Embed (optional)
        if (_embedder is not null)
            _buildProgress?.Report(new IndexBuildProgress(IndexBuildPhase.Embed, 0, 0));
        var embeddingStats = await EmbedAndCollectStatsAsync(allNodes, opts, ct).ConfigureAwait(false);

        var tree = new RaggableTree(allNodes, allEdges, index);

        // Phase 6 — Persist (optional)
        if (_vectorStore is not null)
        {
            _buildProgress?.Report(new IndexBuildProgress(IndexBuildPhase.Persist, 0, 0));
            var documents = VectorDocumentFactory.FromTree(tree);
            if (documents.Count > 0)
            {
                await _vectorStore.IndexAsync(documents, ct).ConfigureAwait(false);
            }
        }

        var indexId = TreeAssembly.ComputeIndexId(discovery.Files);
        return new BuildResult(tree, indexId, discovery.Files.Length, embeddingStats, discovery.FilterStats);
    }

    internal static void ResolveMarkdownLinks(IEnumerable<RaggableNode> nodes, MarkdownLinkIndex index)
    {
        foreach (var file in nodes.Where(n => n.Kind == UniversalNodeKind.Link).GroupBy(n => n.VirtualFilePath, StringComparer.Ordinal))
            MarkdownDocumentMapper.ResolveLinks(file, file.Key, index);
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

    private async System.Threading.Tasks.Task<EmbeddingStats?> EmbedAndCollectStatsAsync(
        List<RaggableNode> allNodes, IndexCodebaseRequest opts, CancellationToken ct)
    {
        if (_embedder is null) return null;

        var embedSw = Stopwatch.StartNew();
        await _embedder.EmbedAsync(allNodes, opts.EmbeddingModel, ct).ConfigureAwait(false);
        embedSw.Stop();

        var nodesEmbedded = allNodes.Count(n => n.Embedding is not null);
        var eligibleNodes = allNodes.Count(n => !string.IsNullOrEmpty(n.EmbeddingText));
        var nodesSkipped = eligibleNodes - nodesEmbedded;

        // The provider name is the implementation type name without its "EmbeddingProvider"
        // suffix; the model is the one the provider names, else the one the request asked for.
        var providerName = _embedder.GetType().Name.Replace("EmbeddingProvider", "", StringComparison.Ordinal);
        return new EmbeddingStats
        {
            Provider = string.IsNullOrEmpty(providerName) ? "Unknown" : providerName,
            Model = _embedder.ModelName ?? opts.EmbeddingModel ?? "",
            Dimensions = _embedder.Dimensions,
            NodesEmbedded = nodesEmbedded,
            NodesSkipped = nodesSkipped < 0 ? 0 : nodesSkipped,
            Elapsed = embedSw.Elapsed,
        };
    }

    private static void ApplyRootAlias(List<RaggableNode> nodes, string virtualRoot, string alias)
    {
        var prefix = virtualRoot.TrimEnd('/');
        foreach (var node in nodes)
        {
            if (string.IsNullOrEmpty(node.Fqn)) continue;
            if (node.Fqn.Equals(prefix, StringComparison.Ordinal))
            {
                node.Fqn = alias;
            }
            else if (node.Fqn.StartsWith(prefix, StringComparison.Ordinal))
            {
                node.Fqn = string.Concat(alias, node.Fqn.AsSpan(prefix.Length));
            }
        }
    }

}

/// <summary>Outcome of building a <see cref="RaggableTree"/> from a codebase.</summary>
public sealed record BuildResult(
    RaggableTree Tree,
    string IndexId,
    int FileCount,
    EmbeddingStats? EmbeddingStats,
    DiscoveryFilterStats FilterStats);

// One file's extraction, merged in discovery order: Source and Adapter are null for a Markdown file.
internal readonly record struct ExtractedFile(
    DiscoveredFile File, IReadOnlyList<RaggableNode> Nodes, string? Source, ILanguageAdapter? Adapter);
