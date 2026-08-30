namespace Nexus.Intelligence.Speech;

using Nexus.Core.Query;
using Nexus.Intelligence.Models;

/// <summary>Persistence and search surface for local Whisper transcripts.</summary>
public interface ITranscriptStore
{
    /// <summary>Checks whether the transcript for a source fingerprint/model is already current.</summary>
    Task<bool> HasCurrentTranscriptAsync(
        string sourcePath,
        string sourceFingerprint,
        string modelId,
        string modelVersion,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces transcript segments for a source/model pair and updates transcript FTS rows.</summary>
    Task UpsertAsync(
        IReadOnlyList<TranscriptSegment> segments,
        CancellationToken cancellationToken = default);

    /// <summary>Searches local transcripts with NEXUS query filters.</summary>
    Task<IReadOnlyList<TranscriptSearchHit>> SearchAsync(
        SearchQuery query,
        int limit,
        CancellationToken cancellationToken = default);
}
