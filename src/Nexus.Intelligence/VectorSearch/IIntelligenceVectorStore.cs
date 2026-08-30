namespace Nexus.Intelligence.VectorSearch;

using Nexus.Core.Query;
using Nexus.Intelligence.Models;

/// <summary>Persistent local vector index for derived intelligence embeddings.</summary>
public interface IIntelligenceVectorStore
{
    /// <summary>Upserts vectors for semantic/visual/transcript chunks.</summary>
    Task UpsertAsync(
        string module,
        string modelId,
        string modelVersion,
        IReadOnlyList<(SemanticChunk Chunk, float[] Embedding)> embeddings,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes derived vectors for a module or model.</summary>
    Task<int> ClearAsync(string? module = null, string? modelId = null, CancellationToken cancellationToken = default);

    /// <summary>Checks whether the exact chunk fingerprint has already been embedded.</summary>
    Task<bool> HasCurrentChunkAsync(
        string module,
        string sourceKind,
        string sourceId,
        int chunkId,
        string modelId,
        string modelVersion,
        string sourceFingerprint,
        string extractionVersion,
        CancellationToken cancellationToken = default);

    /// <summary>Searches the persisted vector index with filter compatibility.</summary>
    Task<IReadOnlyList<IntelligenceVectorHit>> SearchAsync(
        string module,
        string modelId,
        string modelVersion,
        float[] queryEmbedding,
        SearchQuery query,
        int limit,
        double minimumSimilarity,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Scores already-embedded local paths against a query vector. This is the hybrid-search
    /// path: it re-uses persisted chunk vectors instead of embedding candidates on the fly,
    /// so semantic re-ranking costs one query embedding rather than one per result.
    /// </summary>
    /// <returns>Best cosine similarity per path; paths with no stored vector are absent.</returns>
    Task<IReadOnlyDictionary<string, double>> ScorePathsAsync(
        string module,
        string modelId,
        string modelVersion,
        float[] queryEmbedding,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default);

    /// <summary>Measured counts and storage for the intelligence data set.</summary>
    Task<IntelligenceIndexStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default);
}
