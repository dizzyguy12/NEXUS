namespace Nexus.Intelligence.Speech;

using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Nexus.Core;
using Nexus.Core.Media;
using Nexus.Core.Settings;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Runtime;
using Whisper.net;

/// <summary>Local Whisper.net transcription runtime over the exact GGML Small model.</summary>
public sealed class WhisperSpeechTranscriptionService : ISpeechTranscriptionService, IDisposable
{
    private const string RuntimeName = "Whisper.net / whisper.cpp";
    private readonly ISettingsService _settings;
    private readonly ILogger<WhisperSpeechTranscriptionService> _logger;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private WhisperFactory? _factory;
    private string? _loadedPath;
    private string _modelVersion = "unknown";

    /// <summary>Creates the speech transcription service.</summary>
    public WhisperSpeechTranscriptionService(
        ISettingsService settings,
        ILogger<WhisperSpeechTranscriptionService> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    /// <inheritdoc />
    public string ModelId => IntelligenceDefaults.WhisperModelId;

    /// <inheritdoc />
    public string ModelVersion => _modelVersion;

    /// <inheritdoc />
    public async Task<IntelligenceModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var intelligence = _settings.Current.Intelligence;
        if (!intelligence.Enabled || !intelligence.SpeechTranscription.Enabled)
        {
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Speech,
                IntelligenceRuntimeState.Disabled,
                RuntimeName,
                IntelligenceDefaults.DefaultWhisperModelFile,
                "Speech transcription is disabled.",
                CheckedUtc: DateTimeOffset.UtcNow);
        }

        try
        {
            var stopwatch = Stopwatch.StartNew();
            var path = ResolveModelPath();
            var info = WhisperModelInspector.Inspect(path);
            if (!string.Equals(info.Architecture, "small", StringComparison.OrdinalIgnoreCase))
            {
                return new IntelligenceModuleStatus(
                    IntelligenceModuleKind.Speech,
                    IntelligenceRuntimeState.ModelMissing,
                    RuntimeName,
                    path,
                    "The configured GGML file is not Whisper Small.",
                    $"Detected architecture: {info.Architecture}; expected small.",
                    CheckedUtc: DateTimeOffset.UtcNow);
            }

            await EnsureLoadedAsync(cancellationToken);
            stopwatch.Stop();
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Speech,
                IntelligenceRuntimeState.Ready,
                RuntimeName,
                path,
                "Whisper Small runtime is ready.",
                $"Architecture small, ftype {info.FileType.ToString(CultureInfo.InvariantCulture)}, {info.SizeBytes:N0} bytes.",
                stopwatch.Elapsed,
                DateTimeOffset.UtcNow);
        }
        catch (FileNotFoundException ex)
        {
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Speech,
                IntelligenceRuntimeState.ModelMissing,
                RuntimeName,
                IntelligenceDefaults.DefaultWhisperModelFile,
                "Whisper Small model file is missing.",
                ex.Message,
                CheckedUtc: DateTimeOffset.UtcNow);
        }
        catch (DllNotFoundException ex)
        {
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Speech,
                IntelligenceRuntimeState.RuntimeMissing,
                RuntimeName,
                IntelligenceDefaults.DefaultWhisperModelFile,
                "Whisper native runtime could not be loaded.",
                ex.Message,
                CheckedUtc: DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Whisper runtime validation failed.");
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Speech,
                IntelligenceRuntimeState.Error,
                RuntimeName,
                IntelligenceDefaults.DefaultWhisperModelFile,
                "Whisper runtime validation failed.",
                ex.Message,
                CheckedUtc: DateTimeOffset.UtcNow);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TranscriptSegment>> TranscribeAsync(
        string mediaPath,
        string sourceFingerprint,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFingerprint);

        await EnsureLoadedAsync(cancellationToken);
        var factory = _factory ?? throw new InvalidOperationException("Whisper runtime is not loaded.");
        var samples = await LoadSamplesAsync(mediaPath, cancellationToken);
        var segments = new List<TranscriptSegment>();

        await using var processor = factory.CreateBuilder()
            .WithLanguageDetection()
            .WithThreads(ResolveThreadCount())
            .Build();

        var segmentId = 0;
        await foreach (var segment in processor.ProcessAsync(samples, cancellationToken))
        {
            var text = segment.Text.Trim();
            if (text.Length == 0)
            {
                processor.Return(segment);
                continue;
            }

            segments.Add(new TranscriptSegment(
                mediaPath,
                sourceFingerprint,
                segmentId++,
                segment.Start,
                segment.End,
                text,
                string.IsNullOrWhiteSpace(segment.Language) ? null : segment.Language,
                ModelId,
                ModelVersion));
            processor.Return(segment);
        }

        return segments;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _factory?.Dispose();
        _loadGate.Dispose();
    }

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        var path = ResolveModelPath();
        if (_factory is not null && string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            if (_factory is not null && string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var info = WhisperModelInspector.Inspect(path);
            if (!string.Equals(info.Architecture, "small", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Expected Whisper Small GGML architecture, but detected {info.Architecture}.");
            }

            // The GPU path is attempted only when the user asked for it, and a runtime
            // built without GPU support falls back to CPU rather than failing to load.
            var wantsGpu = _settings.Current.Intelligence.Device == IntelligenceDevice.Gpu;
            WhisperFactory factory;
            try
            {
                factory = WhisperFactory.FromPath(path, new WhisperFactoryOptions
                {
                    UseGpu = wantsGpu,
                    DelayInitialization = false,
                });
            }
            catch (Exception ex) when (wantsGpu && ex is not OperationCanceledException)
            {
                _logger.LogInformation(ex, "Whisper could not use the GPU; continuing on CPU.");
                factory = WhisperFactory.FromPath(path, new WhisperFactoryOptions
                {
                    UseGpu = false,
                    DelayInitialization = false,
                });
            }
            using (factory.CreateBuilder().WithThreads(1).WithLanguage("en").Build())
            {
            }

            _factory?.Dispose();
            _factory = factory;
            _loadedPath = path;
            _modelVersion = BuildModelVersion(path, info);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private string ResolveModelPath()
    {
        var configured = _settings.Current.Intelligence.SpeechTranscription.ModelPath;
        var path = string.IsNullOrWhiteSpace(configured)
            ? IntelligenceDefaults.DefaultWhisperModelFile
            : Environment.ExpandEnvironmentVariables(configured);
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Missing required Whisper Small model file: " + path, path);
        }

        return path;
    }

    /// <summary>
    /// Produces the 16 kHz mono float samples Whisper needs.
    ///
    /// Uncompressed WAV is decoded in process, so a plain recording transcribes with no
    /// external dependency at all. Every other container is handed to FFmpeg, and when
    /// FFmpeg is not installed the caller is told exactly that.
    /// </summary>
    private async Task<float[]> LoadSamplesAsync(string mediaPath, CancellationToken cancellationToken)
    {
        if (WaveAudioReader.CanRead(mediaPath))
        {
            try
            {
                return await Task.Run(() => WaveAudioReader.ReadMono16k(mediaPath), cancellationToken);
            }
            catch (InvalidDataException ex)
            {
                // A compressed or unusual WAV still has an FFmpeg path; fall through.
                _logger.LogDebug(ex, "WAV {Path} needs FFmpeg to decode.", mediaPath);
            }
        }

        var wavPath = await ConvertToWhisperWavAsync(mediaPath, cancellationToken);
        try
        {
            return await Task.Run(() => WaveAudioReader.ReadMono16k(wavPath), cancellationToken);
        }
        finally
        {
            TryDelete(wavPath);
        }
    }

    private int ResolveThreadCount()
    {
        var configured = _settings.Current.Intelligence.PerformanceMode;
        var cores = Environment.ProcessorCount;
        return configured switch
        {
            IntelligencePerformanceMode.Low => 1,
            IntelligencePerformanceMode.Maximum => Math.Max(1, cores - 1),
            _ => Math.Max(1, cores / 2),
        };
    }

    private static async Task<string> ConvertToWhisperWavAsync(
        string mediaPath,
        CancellationToken cancellationToken)
    {
        if (MediaToolchain.Ffmpeg.Path is not { Length: > 0 } ffmpeg)
        {
            throw new MediaToolchainUnavailableException(
                "Transcribing this file needs FFmpeg. Install it from Diagnostics, then retry.");
        }

        var directory = Path.Combine(NexusPaths.IntelligenceDataDirectory, "speech");
        Directory.CreateDirectory(directory);
        var wavPath = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".wav");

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
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(mediaPath);
        startInfo.ArgumentList.Add("-vn");
        startInfo.ArgumentList.Add("-ar");
        startInfo.ArgumentList.Add(WaveAudioReader.WhisperSampleRate.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-ac");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-c:a");
        startInfo.ArgumentList.Add("pcm_s16le");
        startInfo.ArgumentList.Add(wavPath);

        using var process = Process.Start(startInfo)
            ?? throw new MediaToolchainUnavailableException("FFmpeg could not be started.");
        var error = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0 || !File.Exists(wavPath))
        {
            TryDelete(wavPath);
            throw new InvalidOperationException(
                "FFmpeg could not decode audio from this file. " + error.Trim());
        }

        return wavPath;
    }

    private static string BuildModelVersion(string path, WhisperModelInfo info)
    {
        var file = new FileInfo(path);
        return "small:"
            + info.FileType.ToString(CultureInfo.InvariantCulture)
            + ":"
            + file.Length.ToString(CultureInfo.InvariantCulture)
            + ":"
            + file.LastWriteTimeUtc.Ticks.ToString("x", CultureInfo.InvariantCulture);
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
