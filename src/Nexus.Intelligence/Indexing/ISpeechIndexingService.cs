namespace Nexus.Intelligence.Indexing;

using Nexus.Intelligence.Models;

/// <summary>Builds local Whisper transcripts for indexed audio/video files.</summary>
public interface ISpeechIndexingService
{
    /// <summary>Checks the local speech runtime.</summary>
    Task<IntelligenceModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs a bounded transcription batch.</summary>
    Task<SpeechIndexingResult> IndexBatchAsync(int candidateLimit, CancellationToken cancellationToken = default);
}

/// <summary>Measured result for a speech transcription pass.</summary>
public sealed record SpeechIndexingResult(
    int CandidatesSeen,
    int FilesTranscribed,
    int SegmentsIndexed,
    int Skipped,
    int Failed,
    TimeSpan Elapsed,
    string Message);
