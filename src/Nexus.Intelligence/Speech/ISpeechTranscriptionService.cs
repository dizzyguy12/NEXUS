namespace Nexus.Intelligence.Speech;

using Nexus.Intelligence.Models;

/// <summary>Local speech transcription service backed by Whisper.net.</summary>
public interface ISpeechTranscriptionService
{
    /// <summary>Stable model id stored with transcript rows.</summary>
    string ModelId { get; }

    /// <summary>Version fingerprint for the loaded GGML model file.</summary>
    string ModelVersion { get; }

    /// <summary>Checks the local Whisper runtime and exact model file.</summary>
    Task<IntelligenceModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Transcribes a local audio or video file into timestamped segments.</summary>
    Task<IReadOnlyList<TranscriptSegment>> TranscribeAsync(
        string mediaPath,
        string sourceFingerprint,
        CancellationToken cancellationToken = default);
}
