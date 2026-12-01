using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Orkeon.Domain.Attributes;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools;
using Orkeon.Domain.Tools.Protocol;
using Orkeon.Rag.Abstractions;
using Orkeon.Rag.Abstractions.Interfaces;
using Orkeon.Rag.Abstractions.Models;
using ToolCallRequest = Orkeon.Domain.Tools.Protocol.ToolCallRequest;

namespace Orkeon.Tools.Rag;

/// <summary>
/// Ingestion tool exposed to agents (<c>rag_ingest</c>, RAG-03/C3): loads, chunks,
/// embeds and upserts the given sources into a collection through the RAG
/// subsystem's <see cref="IIngestionPipeline"/>, then reports the incremental
/// counters (added / unchanged / re-ingested). Glob patterns in <c>sources</c>
/// are expanded through the virtual file system when one is available
/// (<see cref="SourceGlobExpander"/>) — same semantics as the CLI and scripting
/// surfaces; an http(s) address reaches the web loader as written, its <c>?</c> or
/// <c>*</c> no pattern (GAP-19).
/// </summary>
[ToolContract("rag_ingest", StaysWithCaller = true)]
public class RagIngestTool : IBaseTool
{
    private readonly IIngestionPipeline _ingestionPipeline;
    private readonly IFileSystemService _fileSystem;

    /// <inheritdoc />
    public string Name => "rag_ingest";

    /// <inheritdoc />
    public string Description =>
        "Makes documents searchable by rag_search: ingests the sources (virtual file paths, glob patterns, http(s) addresses) "
        + "into a named collection, chunked and embedded. Incremental: a source unchanged since its last ingestion costs nothing, "
        + "unless reindex is true. Returns a report: sources added, unchanged, re-ingested and pruned, chunks created and embedded.";

    /// <summary>
    /// Ingestion writes into the knowledge index, a store other runs read, never into the workspace: an
    /// edit for the permission gate (#126), accepted by <c>acceptEdits</c>, asked in <c>default</c> and
    /// refused in <c>plan</c>, which promises a turn that changes nothing.
    /// </summary>
    public ToolAccess Access => ToolAccess.Edit;

    /// <inheritdoc />
    public ToolSchema Schema => new(
        Name: Name,
        Description: Description,
        Parameters: new Dictionary<string, ParameterSchema>
        {
            ["collection"] = new ParameterSchema(
                "string",
                "Target collection in the document store",
                Required: true),
            ["sources"] = new ParameterSchema(
                "array",
                "File paths, glob patterns or http(s) addresses to ingest (e.g. '/workspace/docs/**/*.md')",
                Required: true,
                ItemsType: "string"),
            ["chunking_strategy"] = new ParameterSchema(
                "string",
                "Optional chunking strategy name (recursive, sentence, structural, semantic); pipeline default when omitted",
                Required: false),
            ["reindex"] = new ParameterSchema(
                "boolean",
                "Force a full reindex of the collection (required after an embedding model change)",
                Required: false,
                Default: false),
            ["prune"] = new ParameterSchema(
                "boolean",
                "Delete the chunks and manifest entries of previously ingested sources absent from 'sources'",
                Required: false,
                Default: false),
        });

    /// <summary>
    /// Initializes a new instance of <see cref="RagIngestTool"/>. The virtual file
    /// system is a required dependency (VFS rule): it expands glob patterns in
    /// <c>sources</c>; wildcard-free locations pass through to the loaders verbatim.
    /// </summary>
    public RagIngestTool(IIngestionPipeline ingestionPipeline, IFileSystemService fileSystem)
    {
        ArgumentNullException.ThrowIfNull(ingestionPipeline);
        ArgumentNullException.ThrowIfNull(fileSystem);
        _ingestionPipeline = ingestionPipeline;
        _fileSystem = fileSystem;
    }

    /// <inheritdoc />
    public bool UsesFileSystem => true;

    /// <inheritdoc />
    public Task<ToolCallResponse> CallAsync(
        ToolCallRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CallCoreAsync();

        async Task<ToolCallResponse> CallCoreAsync()
        {
            var collection = StringParameter(request, "collection");
            if (string.IsNullOrWhiteSpace(collection))
                return new ToolCallResponse(false, null, "collection parameter is required");

            var locations = ExtractSourceLocations(
                request.Parameters.TryGetValue("sources", out var s) ? s : null);
            if (locations.Count == 0)
                return new ToolCallResponse(false, null, "sources parameter is required (list of paths or globs)");

            var chunkingStrategy = StringParameter(request, "chunking_strategy");

            var reindex = FlagParameter(request, "reindex");

            var prune = FlagParameter(request, "prune");

            // The glob is expanded as the agent's own tool call (#349): its file-system scope bounds
            // what it matches. The pipeline then reads the sources and writes its manifest as the
            // framework, so each source is judged against the scope here, before it runs.
            // A glob rooted where the file system gives nothing to read is an answer the caller can
            // act on (#402), not a fault of the tool: the refusal names the path and the mounts.
            IReadOnlyList<SourceDescriptor> sources;
            try
            {
                using (Orkeon.Domain.Execution.AgentRunScope.EnterToolCall())
                    sources = await ResolveSourcesAsync(locations, cancellationToken).ConfigureAwait(false);
            }
            catch (FileAccessDeniedException denied)
            {
                return new ToolCallResponse(false, null, denied.Message);
            }
            if (sources.Count == 0)
                return new ToolCallResponse(false, null, $"no source matched: {string.Join(", ", locations)}");
            if (ScopeRefusal(sources) is { } refusal)
                return new ToolCallResponse(false, null, refusal);

            var report = await _ingestionPipeline.IngestAsync(
                new IngestionRequest
                {
                    Collection = collection!,
                    Sources = [.. sources],
                    ChunkingStrategy = string.IsNullOrWhiteSpace(chunkingStrategy) ? null : chunkingStrategy,
                    Reindex = reindex,
                    Prune = prune,
                },
                cancellationToken).ConfigureAwait(false);

            return new ToolCallResponse(true, FormatReport(report), null);
        }
    }

    // Every source but a web address is a file: a Windows-rooted, relative or backslashed spelling
    // resolves through the mounts too, and is judged like any virtual path (the scope's entries are
    // all '/'-rooted, so a spelling no entry covers is refused).
    private static string? ScopeRefusal(IReadOnlyList<SourceDescriptor> sources)
    {
        if (Orkeon.Domain.Execution.AgentRunScope.Current?.FileSystem is not { } scope)
            return null;
        var outside = sources.FirstOrDefault(source => !SourceGlobExpander.IsWebAddress(source.Location) && !scope.Allows(source.Location, FileAccessRights.Read));
        return outside is null ? null : scope.DescribeDenial(outside.Location, FileAccessRights.Read);
    }

    private static string? StringParameter(ToolCallRequest request, string name) =>
        request.Parameters.TryGetValue(name, out var value) ? value?.ToString() : null;

    private static bool FlagParameter(ToolCallRequest request, string name) =>
        request.Parameters.TryGetValue(name, out var value) && ToBool(value);

    /// <inheritdoc />
    public Task<ToolResult> ExecuteAsync(string input, CancellationToken cancellationToken = default)
        // The legacy single-string entrypoint carries no collection/sources structure  —
        // rag_ingest is only meaningful through the structured protocol.
        => Task.FromResult(new ToolResult
        {
            Success = false,
            Error = "rag_ingest requires structured parameters: { collection, sources[, chunking_strategy, reindex, prune] }",
        });

    /// <inheritdoc />
    public bool ValidateInput(string input) => false;

    /// <summary>
    /// Formats an <see cref="IngestionReport"/> as the agent-facing text block:
    /// the incremental source counters, chunk counters, duration, then a
    /// trailing <c>Errors:</c> block when the run was not clean. Public so the
    /// CLI (<c>orkeon rag ingest</c>) prints the exact same report.
    /// </summary>
    public static string FormatReport(IngestionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Ingestion report for collection '{report.Collection}':"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- Sources: {report.SourcesAdded} added, {report.SourcesUnchanged} unchanged, {report.SourcesReingested} re-ingested, {report.SourcesPruned} pruned"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- Documents loaded: {report.DocumentsLoaded}"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- Chunks: {report.ChunksCreated} created, {report.ChunksEmbedded} embedded, {report.ChunksSkipped} skipped"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- Duration: {report.Duration.TotalSeconds:F2}s"));

        if (report.Errors.Count > 0)
        {
            sb.AppendLine("Errors:");
            foreach (var error in report.Errors)
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {error}");
        }

        return sb.ToString();
    }

    private async Task<IReadOnlyList<SourceDescriptor>> ResolveSourcesAsync(
        IReadOnlyList<string> locations, CancellationToken ct)
    {
        foreach (var location in locations.Where(l => !SourceGlobExpander.IsWebAddress(l) && !SourceGlobExpander.HasWildcard(l)))
            PrivateMountGuard.ThrowIfReached(_fileSystem, location);

        if (!locations.Any(SourceGlobExpander.HasWildcard))
            return locations.Select(l => new SourceDescriptor { Location = l }).ToList();

        return await SourceGlobExpander.ExpandAsync(_fileSystem, locations, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Tolerant extraction of the <c>sources</c> parameter: a plain string, any
    /// enumerable of values, or a JSON array (the structured tool-calling protocol
    /// hands arrays over as <see cref="JsonElement"/>).
    /// </summary>
    internal static IReadOnlyList<string> ExtractSourceLocations(object? raw) => raw switch
    {
        null => [],
        string single => SingleLocation(single),
        JsonElement { ValueKind: JsonValueKind.Array } array => LocationsFromJsonArray(array),
        JsonElement { ValueKind: JsonValueKind.String } str => SingleLocation(str.GetString()),
        IEnumerable enumerable => LocationsFromEnumerable(enumerable),
        _ => SingleLocation(raw.ToString()),
    };

    /// <summary>A one-location list, empty when the value carries nothing usable.</summary>
    private static List<string> SingleLocation(string? value)
        => string.IsNullOrWhiteSpace(value) ? [] : [value];

    private static List<string> LocationsFromJsonArray(JsonElement array)
    {
        var locations = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            var value = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
            if (!string.IsNullOrWhiteSpace(value))
                locations.Add(value);
        }

        return locations;
    }

    private static List<string> LocationsFromEnumerable(IEnumerable enumerable)
    {
        var locations = new List<string>();
        foreach (var item in enumerable)
        {
            var value = item?.ToString();
            if (!string.IsNullOrWhiteSpace(value))
                locations.Add(value);
        }

        return locations;
    }

    private static bool ToBool(object? value) => value switch
    {
        null => false,
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        JsonElement { ValueKind: JsonValueKind.String } s => bool.TryParse(s.GetString(), out var parsed) && parsed,
        string text => bool.TryParse(text, out var parsed) && parsed,
        _ => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
    };
}
