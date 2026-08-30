namespace Nexus.Intelligence.Indexing;

using Nexus.Intelligence.Models;

/// <summary>Manual/background semantic enrichment service.</summary>
public interface ISemanticIndexingService
{
    /// <summary>Current semantic module health and measured index summary.</summary>
    Task<IntelligenceModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Indexes a bounded batch of extracted local text chunks.</summary>
    Task<SemanticIndexingResult> IndexBatchAsync(
        int candidateLimit,
        CancellationToken cancellationToken = default);
}

/// <summary>Outcome of a semantic indexing pass.</summary>
public sealed record SemanticIndexingResult(
    int CandidatesRead,
    int ChunksSeen,
    int ChunksIndexed,
    int ChunksSkipped,
    TimeSpan Elapsed,
    string Message);
