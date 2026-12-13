using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Domain.Constants.Memory;

namespace Orkeon.Application.Configuration;

/// <summary>
/// Configuration options for vector similarity search. Obsolete: no component reads them, and they
/// have no effect.
/// </summary>
/// <remarks>
/// Obsolete: <c>AddOrkeonVectorSearch</c> binds and declares the <c>Orkeon:VectorSearch</c> section,
/// but no component reads its values, not even in a C# host; the search calls take their
/// <c>topK</c> and <c>minScore</c> as arguments. Removed at the next major version.
/// </remarks>
[Obsolete("No component reads these settings (Orkeon:VectorSearch): they are bound and declared, and have no effect; a memory search takes its topK and minScore as arguments (IMemoryProvider.SearchSimilarAsync). Removed at the next major version.")]
public class VectorSearchOptions
{
    /// <summary>
    /// The default similarity metric to use for vector comparisons. Obsolete: no component reads
    /// it, and it has no effect.
    /// </summary>
    public SimilarityMetric DefaultMetric { get; set; } = SimilarityMetric.Cosine;

    /// <summary>
    /// The default number of top results to return. Obsolete: no component reads it, and it has
    /// no effect.
    /// </summary>
    public int DefaultTopK { get; set; } = 10;

    /// <summary>
    /// The default minimum similarity score threshold. Obsolete: no component reads it, and it has
    /// no effect.
    /// </summary>
    public float DefaultMinScore { get; set; } = (float)SearchDefaults.DefaultSimilarityThreshold;

    /// <summary>
    /// Whether to prefer vector search over text-based search when available. Obsolete: no
    /// component reads it, and it has no effect.
    /// </summary>
    public bool PreferVectorSearch { get; set; } = true;
}
