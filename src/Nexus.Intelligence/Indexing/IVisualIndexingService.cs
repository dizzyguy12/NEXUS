namespace Nexus.Intelligence.Indexing;

using Nexus.Intelligence.Models;

/// <summary>Indexes visual embeddings for images and representative video frames.</summary>
public interface IVisualIndexingService
{
    /// <summary>Checks the local visual runtime.</summary>
    Task<IntelligenceModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs a bounded image indexing batch.</summary>
    Task<VisualIndexingResult> IndexImageBatchAsync(int candidateLimit, CancellationToken cancellationToken = default);

    /// <summary>Runs a bounded representative video-frame indexing batch.</summary>
    Task<VisualIndexingResult> IndexVideoFrameBatchAsync(int candidateLimit, CancellationToken cancellationToken = default);
}

/// <summary>Measured result for a visual indexing pass.</summary>
public sealed record VisualIndexingResult(
    int CandidatesSeen,
    int VectorsIndexed,
    int Skipped,
    int Failed,
    TimeSpan Elapsed,
    string Message);
