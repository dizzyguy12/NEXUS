namespace Nexus.Intelligence.Indexing;

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Speech;
using Nexus.Storage;

/// <summary>Creates searchable local Whisper transcripts from indexed media files.</summary>
public sealed class SpeechIndexingService : ISpeechIndexingService
{
    private readonly IIndexStore _index;
    private readonly ISpeechTranscriptionService _speech;
    private readonly ITranscriptStore _transcripts;
    private readonly ILogger<SpeechIndexingService> _logger;

    /// <summary>Creates the speech indexing service.</summary>
    public SpeechIndexingService(
        IIndexStore index,
        ISpeechTranscriptionService speech,
        ITranscriptStore transcripts,
        ILogger<SpeechIndexingService> logger)
    {
        _index = index;
        _speech = speech;
        _transcripts = transcripts;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<IntelligenceModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        _speech.GetStatusAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<SpeechIndexingResult> IndexBatchAsync(
        int candidateLimit,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var status = await GetStatusAsync(cancellationToken);
        if (status.State != IntelligenceRuntimeState.Ready)
        {
            return new SpeechIndexingResult(0, 0, 0, 0, 0, stopwatch.Elapsed, status.Message);
        }

        var candidates = await _index.GetAudioVideoFilesAsync(Math.Max(1, candidateLimit), cancellationToken);
        var transcribed = 0;
        var segmentsIndexed = 0;
        var skipped = 0;
        var failed = 0;
        string? blockingPrerequisite = null;
        string? lastFailure = null;

        foreach (var file in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _transcripts.HasCurrentTranscriptAsync(
                file.Path,
                file.Fingerprint,
                _speech.ModelId,
                _speech.ModelVersion,
                cancellationToken))
            {
                skipped++;
                continue;
            }

            try
            {
                var segments = await _speech.TranscribeAsync(file.Path, file.Fingerprint, cancellationToken);
                if (segments.Count == 0)
                {
                    skipped++;
                    continue;
                }

                await _transcripts.UpsertAsync(segments, cancellationToken);
                transcribed++;
                segmentsIndexed += segments.Count;
            }
            catch (MediaToolchainUnavailableException ex)
            {
                // A missing prerequisite is not a per-file failure: it stops the whole
                // batch and is reported as something the user can fix.
                blockingPrerequisite = ex.Message;
                _logger.LogInformation("Speech transcription needs FFmpeg for {Path}.", file.Path);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failed++;
                lastFailure = ex.Message;
                _logger.LogWarning(ex, "Speech transcription failed for {Path}.", file.Path);
            }
        }

        stopwatch.Stop();
        var message = BuildMessage(candidates.Count, segmentsIndexed, skipped, failed, blockingPrerequisite, lastFailure);

        return new SpeechIndexingResult(
            candidates.Count,
            transcribed,
            segmentsIndexed,
            skipped,
            failed,
            stopwatch.Elapsed,
            message);
    }

    /// <summary>
    /// Describes what the batch actually did. "Already current" is only ever reported
    /// when nothing was skipped for a reason the user should know about.
    /// </summary>
    private static string BuildMessage(
        int candidates,
        int segmentsIndexed,
        int skipped,
        int failed,
        string? blockingPrerequisite,
        string? lastFailure)
    {
        if (blockingPrerequisite is { Length: > 0 })
        {
            return blockingPrerequisite;
        }

        if (segmentsIndexed > 0)
        {
            var indexed = $"Indexed {segmentsIndexed:N0} transcript segment{(segmentsIndexed == 1 ? string.Empty : "s")}.";
            return failed == 0
                ? indexed
                : indexed + $" {failed:N0} file{(failed == 1 ? string.Empty : "s")} could not be transcribed.";
        }

        if (failed > 0)
        {
            return $"{failed:N0} file{(failed == 1 ? string.Empty : "s")} could not be transcribed."
                + (lastFailure is { Length: > 0 } ? " Last error: " + lastFailure : string.Empty);
        }

        if (candidates == 0)
        {
            return "No audio or video files are indexed yet.";
        }

        return skipped == candidates
            ? "Transcript index is already current for the scanned batch."
            : "No speech was detected in the scanned batch.";
    }
}
