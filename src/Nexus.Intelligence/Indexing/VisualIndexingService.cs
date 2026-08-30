namespace Nexus.Intelligence.Indexing;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Nexus.Core;
using Nexus.Core.Media;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Runtime;
using Nexus.Intelligence.VectorSearch;
using Nexus.Intelligence.Vision;
using Nexus.Storage;

/// <summary>Creates persisted SigLIP vectors for indexed local images and video frames.</summary>
public sealed class VisualIndexingService : IVisualIndexingService
{
    private const string ModuleName = "visual";
    private const string ImageSourceKind = "image";
    private const string VideoFrameSourceKind = "video-frame";

    /// <summary>Most frames NEXUS will embed for one video, however long it runs.</summary>
    public const int MaximumFramesPerVideo = 12;
    private const string ExtractionVersion = "siglip-visual-v1";

    private readonly IIndexStore _index;
    private readonly IVisualEmbeddingService _visual;
    private readonly IIntelligenceVectorStore _vectors;
    private readonly ILogger<VisualIndexingService> _logger;

    /// <summary>Creates the visual indexing service.</summary>
    public VisualIndexingService(
        IIndexStore index,
        IVisualEmbeddingService visual,
        IIntelligenceVectorStore vectors,
        ILogger<VisualIndexingService> logger)
    {
        _index = index;
        _visual = visual;
        _vectors = vectors;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<IntelligenceModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        _visual.GetStatusAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<VisualIndexingResult> IndexImageBatchAsync(
        int candidateLimit,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var status = await GetStatusAsync(cancellationToken);
        if (status.State != IntelligenceRuntimeState.Ready)
        {
            return new VisualIndexingResult(0, 0, 0, 0, stopwatch.Elapsed, status.Message);
        }

        var candidates = await _index.GetImageFilesAsync(Math.Max(1, candidateLimit), cancellationToken);
        var indexed = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var file in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = CreateImageChunk(file);
            if (await _vectors.HasCurrentChunkAsync(
                ModuleName,
                chunk.SourceKind,
                chunk.SourceId,
                chunk.ChunkId,
                _visual.ModelId,
                _visual.ModelVersion,
                chunk.SourceFingerprint,
                chunk.ExtractionVersion,
                cancellationToken))
            {
                skipped++;
                continue;
            }

            try
            {
                var embedding = await _visual.EmbedImageAsync(file.Path, cancellationToken);
                await _vectors.UpsertAsync(
                    ModuleName,
                    _visual.ModelId,
                    _visual.ModelVersion,
                    [(chunk, embedding)],
                    cancellationToken);
                indexed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or ExternalException)
            {
                failed++;
                _logger.LogDebug(ex, "Visual image indexing skipped {Path}.", file.Path);
            }
        }

        stopwatch.Stop();
        var message = indexed == 0
            ? "Visual image index is already current for the scanned batch."
            : $"Indexed {indexed:N0} image vector{(indexed == 1 ? string.Empty : "s")}.";

        return new VisualIndexingResult(candidates.Count, indexed, skipped, failed, stopwatch.Elapsed, message);
    }

    /// <inheritdoc />
    public async Task<VisualIndexingResult> IndexVideoFrameBatchAsync(
        int candidateLimit,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var status = await GetStatusAsync(cancellationToken);
        if (status.State != IntelligenceRuntimeState.Ready)
        {
            return new VisualIndexingResult(0, 0, 0, 0, stopwatch.Elapsed, status.Message);
        }

        if (MediaToolchain.Ffmpeg.Path is not { Length: > 0 } ffmpeg)
        {
            return new VisualIndexingResult(
                0,
                0,
                0,
                0,
                stopwatch.Elapsed,
                "Video frame indexing needs FFmpeg. Install it from Diagnostics or Settings.");
        }

        var candidates = await _index.GetVideoFilesAsync(Math.Max(1, candidateLimit), cancellationToken);
        var indexed = 0;
        var skipped = 0;
        var failed = 0;
        Directory.CreateDirectory(Path.Combine(NexusPaths.IntelligenceDataDirectory, "frames"));

        foreach (var file in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var durationMs = await ProbeDurationMsAsync(file.Path, cancellationToken);
            var offsets = PlanFrameOffsets(durationMs);
            var chunks = offsets.Select((offset, index) => CreateVideoFrameChunk(file, offset, index)).ToList();

            var pending = new List<SemanticChunk>(chunks.Count);
            foreach (var chunk in chunks)
            {
                if (await _vectors.HasCurrentChunkAsync(
                    ModuleName,
                    chunk.SourceKind,
                    chunk.SourceId,
                    chunk.ChunkId,
                    _visual.ModelId,
                    _visual.ModelVersion,
                    chunk.SourceFingerprint,
                    chunk.ExtractionVersion,
                    cancellationToken))
                {
                    continue;
                }

                pending.Add(chunk);
            }

            if (pending.Count == 0)
            {
                skipped++;
                continue;
            }

            var embedded = new List<(SemanticChunk Chunk, float[] Embedding)>(pending.Count);
            var frameFailures = 0;

            foreach (var chunk in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var framePath = Path.Combine(
                    NexusPaths.IntelligenceDataDirectory,
                    "frames",
                    HashPath(file.Path) + "-" + chunk.ChunkId.ToString(CultureInfo.InvariantCulture) + ".jpg");

                try
                {
                    if (!await ExtractFrameAsync(
                        ffmpeg, file.Path, framePath, chunk.TimestampStartMs ?? 0, cancellationToken))
                    {
                        frameFailures++;
                        continue;
                    }

                    embedded.Add((chunk, await _visual.EmbedImageAsync(framePath, cancellationToken)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or ArgumentException or InvalidOperationException)
                {
                    frameFailures++;
                    _logger.LogDebug(ex, "Visual video-frame indexing skipped {Path}.", file.Path);
                }
                finally
                {
                    TryDelete(framePath);
                }
            }

            if (embedded.Count == 0)
            {
                failed++;
                continue;
            }

            await _vectors.UpsertAsync(
                ModuleName,
                _visual.ModelId,
                _visual.ModelVersion,
                embedded,
                cancellationToken);
            indexed += embedded.Count;

            if (frameFailures > 0)
            {
                _logger.LogDebug(
                    "{Failures} of {Total} frames could not be read from {Path}.",
                    frameFailures, pending.Count, file.Path);
            }
        }

        stopwatch.Stop();
        var message = indexed == 0
            ? "Video-frame index is already current for the scanned batch."
            : $"Indexed {indexed:N0} video frame{(indexed == 1 ? string.Empty : "s")}.";

        return new VisualIndexingResult(candidates.Count, indexed, skipped, failed, stopwatch.Elapsed, message);
    }

    private static SemanticChunk CreateImageChunk(IndexedFile file) =>
        new(
            ImageSourceKind,
            file.Id.ToString(CultureInfo.InvariantCulture),
            file.Id,
            file.Path,
            file.Name,
            ResultKind.Image,
            file.Extension,
            file.ProjectId,
            ProjectName: null,
            file.ModifiedUtc.ToUnixTimeMilliseconds(),
            file.SizeBytes,
            "image/" + file.Extension,
            ChunkId: 0,
            BuildVisualText(file, "Image"),
            StartLine: null,
            EndLine: null,
            Page: null,
            TimestampStartMs: null,
            TimestampEndMs: null,
            file.Fingerprint,
            ExtractionVersion);

    private static SemanticChunk CreateVideoFrameChunk(IndexedFile file, long timestampMs, int chunkId) =>
        new(
            VideoFrameSourceKind,
            file.Id.ToString(CultureInfo.InvariantCulture),
            file.Id,
            file.Path,
            file.Name,
            ResultKind.Video,
            file.Extension,
            file.ProjectId,
            ProjectName: null,
            file.ModifiedUtc.ToUnixTimeMilliseconds(),
            file.SizeBytes,
            "video/" + file.Extension,
            chunkId,
            BuildVisualText(file, "Video frame at " + FormatTimestamp(timestampMs)),
            StartLine: null,
            EndLine: null,
            Page: null,
            TimestampStartMs: timestampMs,
            TimestampEndMs: timestampMs,
            file.Fingerprint + ":frame:" + timestampMs.ToString(CultureInfo.InvariantCulture),
            ExtractionVersion);

    /// <summary>
    /// Chooses which moments of a video to embed.
    ///
    /// Every frame is far too many: a minute of video is well over a thousand frames and
    /// neighbouring frames are nearly identical, so embedding them buys nothing. NEXUS
    /// samples evenly across the running time, skipping the very start and end where fades
    /// and title cards make poor thumbnails, and caps the count so a feature-length file
    /// costs a bounded amount of work.
    /// </summary>
    /// <param name="durationMs">Running time, or null when it could not be read.</param>
    public static IReadOnlyList<long> PlanFrameOffsets(long? durationMs)
    {
        if (durationMs is not { } duration || duration <= 0)
        {
            // Duration unknown: take one frame just past the start, which is where a
            // usable image almost always exists.
            return [1_000];
        }

        if (duration <= 4_000)
        {
            return [Math.Max(0, duration / 2)];
        }

        // One frame per 30 seconds, between 2 and MaximumFramesPerVideo.
        var count = (int)Math.Clamp(duration / 30_000, 2, MaximumFramesPerVideo);
        var usableStart = duration * 5 / 100;
        var usableEnd = duration * 95 / 100;
        var span = usableEnd - usableStart;

        var offsets = new List<long>(count);
        for (var i = 0; i < count; i++)
        {
            offsets.Add(usableStart + (span * i / Math.Max(1, count - 1)));
        }

        return offsets;
    }

    /// <summary>Reads a media file's running time in milliseconds using ffprobe.</summary>
    private static async Task<long?> ProbeDurationMsAsync(string path, CancellationToken cancellationToken)
    {
        if (MediaToolchain.Ffprobe.Path is not { Length: > 0 } ffprobe)
        {
            return null;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-show_entries");
        startInfo.ArgumentList.Add("format=duration");
        startInfo.ArgumentList.Add("-of");
        startInfo.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        startInfo.ArgumentList.Add(path);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);

            return process.ExitCode == 0
                && double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                && double.IsFinite(seconds)
                && seconds > 0
                ? (long)(seconds * 1000)
                : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Formats a millisecond offset as h:mm:ss for display and for ffmpeg seeking.</summary>
    public static string FormatTimestamp(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.Hours > 0
            ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : time.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }

    private static string BuildVisualText(IndexedFile file, string label)
    {
        var builder = new StringBuilder();
        builder.Append(label).Append(": ").Append(file.Name).AppendLine();
        builder.Append("Path: ").Append(file.Path).AppendLine();
        builder.Append("Extension: ").Append(file.Extension);
        return builder.ToString();
    }

    /// <summary>
    /// Extracts one frame at the requested offset, falling back to the first frame when
    /// the seek lands past the end of a file whose duration was reported incorrectly.
    /// </summary>
    private static async Task<bool> ExtractFrameAsync(
        string ffmpeg,
        string videoPath,
        string framePath,
        long offsetMs,
        CancellationToken cancellationToken)
    {
        var seek = TimeSpan.FromMilliseconds(Math.Max(0, offsetMs))
            .ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

        if (await RunFfmpegAsync(ffmpeg, videoPath, framePath, seek, cancellationToken))
        {
            return true;
        }

        return offsetMs > 0
            && await RunFfmpegAsync(ffmpeg, videoPath, framePath, "00:00:00.000", cancellationToken);
    }

    private static async Task<bool> RunFfmpegAsync(
        string ffmpeg,
        string videoPath,
        string framePath,
        string seek,
        CancellationToken cancellationToken)
    {
        TryDelete(framePath);
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-ss");
        startInfo.ArgumentList.Add(seek);
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(videoPath);
        startInfo.ArgumentList.Add("-frames:v");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-vf");
        startInfo.ArgumentList.Add("scale=224:224");
        startInfo.ArgumentList.Add(framePath);

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return false;
        }

        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode == 0 && File.Exists(framePath) && new FileInfo(framePath).Length > 0;
    }

    private static string HashPath(string path)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
