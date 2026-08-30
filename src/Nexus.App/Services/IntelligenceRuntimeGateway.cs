namespace Nexus.App.Services;

using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.Extensions.Logging;
using Nexus.Intelligence.Embeddings;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.QueryInterpretation;
using Nexus.Intelligence.Runtime;
using Nexus.Intelligence.Speech;
using Nexus.Intelligence.Vision;

/// <summary>
/// The real runtime side of model management.
///
/// Every readiness answer here comes from running the model. A file on disk, a directory
/// that exists, or a name in Ollama's model list is treated as "installed" and nothing
/// more; <see cref="ModelRuntimeState.Ready"/> is returned only after a genuine local
/// inference has produced a usable result.
///
/// Probe results are cached briefly because the model cards refresh often and loading a
/// multi-gigabyte model on every repaint would make the screen unusable.
/// </summary>
public sealed class IntelligenceRuntimeGateway : IModelRuntimeGateway
{
    /// <summary>How long a probe result is reused before the model is exercised again.</summary>
    private static readonly TimeSpan ProbeCacheLifetime = TimeSpan.FromMinutes(2);

    /// <summary>Text used for the semantic and visual probes.</summary>
    private const string ProbeText = "red sports car";

    private readonly IOllamaRuntime _ollama;
    private readonly ITextEmbeddingService _embeddings;
    private readonly IVisualEmbeddingService _visual;
    private readonly ISpeechTranscriptionService _speech;
    private readonly IQueryInterpreter _queryInterpreter;
    private readonly ILogger<IntelligenceRuntimeGateway> _logger;

    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly Dictionary<string, (ModelReadiness Readiness, DateTimeOffset ExpiresUtc)> _probeCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the gateway.</summary>
    public IntelligenceRuntimeGateway(
        IOllamaRuntime ollama,
        ITextEmbeddingService embeddings,
        IVisualEmbeddingService visual,
        ISpeechTranscriptionService speech,
        IQueryInterpreter queryInterpreter,
        ILogger<IntelligenceRuntimeGateway> logger)
    {
        _ollama = ollama;
        _embeddings = embeddings;
        _visual = visual;
        _speech = speech;
        _queryInterpreter = queryInterpreter;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<bool> IsPulledAsync(string ollamaModel, CancellationToken cancellationToken)
    {
        try
        {
            return await _ollama.GetModelAsync(ollamaModel, cancellationToken) is not null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // An unreachable service means "not present here", not a crash.
            _logger.LogDebug(ex, "Could not ask Ollama about {Model}.", ollamaModel);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task PullAsync(
        string ollamaModel,
        IProgress<ModelInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        IProgress<OllamaPullProgress>? adapter = progress is null
            ? null
            : new Progress<OllamaPullProgress>(update => progress.Report(new ModelInstallProgress(
                ollamaModel,
                update.Status,
                FilesCompleted: 0,
                FilesTotal: 1,
                update.Completed ?? 0,
                update.Total)));

        await _ollama.PullAsync(ollamaModel, adapter, cancellationToken);
        Invalidate();
    }

    /// <inheritdoc />
    public async Task RemoveAsync(string ollamaModel, CancellationToken cancellationToken)
    {
        await _ollama.DeleteAsync(ollamaModel, cancellationToken);
        Invalidate();
    }

    /// <inheritdoc />
    public async Task<ModelReadiness> ProbeAsync(string modelId, CancellationToken cancellationToken)
    {
        if (TryGetCached(modelId, out var cached))
        {
            return cached;
        }

        await _probeGate.WaitAsync(cancellationToken);
        try
        {
            if (TryGetCached(modelId, out cached))
            {
                return cached;
            }

            var readiness = await RunProbeAsync(modelId, cancellationToken);
            lock (_probeCache)
            {
                _probeCache[modelId] = (readiness, DateTimeOffset.UtcNow + ProbeCacheLifetime);
            }

            return readiness;
        }
        finally
        {
            _probeGate.Release();
        }
    }

    /// <summary>Drops cached probe results so the next check exercises the model again.</summary>
    public void Invalidate()
    {
        lock (_probeCache)
        {
            _probeCache.Clear();
        }
    }

    private bool TryGetCached(string modelId, out ModelReadiness readiness)
    {
        lock (_probeCache)
        {
            if (_probeCache.TryGetValue(modelId, out var entry) && entry.ExpiresUtc > DateTimeOffset.UtcNow)
            {
                readiness = entry.Readiness;
                return true;
            }
        }

        readiness = ModelReadiness.Unknown;
        return false;
    }

    private async Task<ModelReadiness> RunProbeAsync(string modelId, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = modelId switch
            {
                IntelligenceDefaults.SemanticModelId => await ProbeEmbeddingAsync(cancellationToken),
                IntelligenceDefaults.QueryInterpreterModelId => await ProbeQueryInterpreterAsync(cancellationToken),
                IntelligenceDefaults.SigLipModelId => await ProbeVisualAsync(cancellationToken),
                IntelligenceDefaults.WhisperModelId => await ProbeSpeechAsync(cancellationToken),
                _ => new ModelReadiness(
                    ModelRuntimeState.Unknown,
                    "NEXUS has no readiness check for this model."),
            };

            stopwatch.Stop();
            return result with { Latency = stopwatch.Elapsed, CheckedUtc = DateTimeOffset.UtcNow };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogWarning(ex, "Readiness probe for {Model} failed.", modelId);
            return new ModelReadiness(
                ModelRuntimeState.Error,
                "This model is installed but could not run.",
                ex.Message,
                stopwatch.Elapsed,
                DateTimeOffset.UtcNow);
        }
    }

    private async Task<ModelReadiness> ProbeEmbeddingAsync(CancellationToken cancellationToken)
    {
        var vector = await _embeddings.EmbedAsync(ProbeText, cancellationToken);
        return vector.Length == 0
            ? new ModelReadiness(ModelRuntimeState.Error, "The embedding model returned an empty vector.")
            : new ModelReadiness(
                ModelRuntimeState.Ready,
                "Ready. Test embedding returned "
                    + vector.Length.ToString(CultureInfo.InvariantCulture) + " dimensions.",
                "Model " + _embeddings.ModelId + " version " + _embeddings.ModelVersion + ".");
    }

    private async Task<ModelReadiness> ProbeQueryInterpreterAsync(CancellationToken cancellationToken)
    {
        var result = await _queryInterpreter.InterpretAsync("show pdf files from last week", cancellationToken);
        return result.Succeeded
            ? new ModelReadiness(
                ModelRuntimeState.Ready,
                "Ready. Test question produced a validated search filter.",
                "Interpreted as: " + result.VisibleQuery)
            : new ModelReadiness(
                ModelRuntimeState.Error,
                "The interpreter ran but did not return a valid search filter.",
                result.Message);
    }

    private async Task<ModelReadiness> ProbeVisualAsync(CancellationToken cancellationToken)
    {
        var status = await _visual.GetStatusAsync(cancellationToken);
        if (status.State == IntelligenceRuntimeState.Disabled)
        {
            return new ModelReadiness(ModelRuntimeState.Disabled, status.Message, status.Detail);
        }

        var vector = await _visual.EmbedTextAsync(ProbeText, cancellationToken);
        return vector.Length == 0
            ? new ModelReadiness(ModelRuntimeState.Error, "The visual model returned an empty vector.")
            : new ModelReadiness(
                ModelRuntimeState.Ready,
                "Ready. Test embedding returned "
                    + vector.Length.ToString(CultureInfo.InvariantCulture) + " dimensions.",
                "Model " + _visual.ModelId + ".");
    }

    private async Task<ModelReadiness> ProbeSpeechAsync(CancellationToken cancellationToken)
    {
        var status = await _speech.GetStatusAsync(cancellationToken);
        if (status.State == IntelligenceRuntimeState.Disabled)
        {
            return new ModelReadiness(ModelRuntimeState.Disabled, status.Message, status.Detail);
        }

        // Whisper is exercised on a short generated tone. The point is not what it hears
        // but that the model loads and a full encode/decode pass completes.
        var probeFile = Path.Combine(Path.GetTempPath(), "nexus-whisper-probe-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            await File.WriteAllBytesAsync(probeFile, ProbeAudio.CreateTone(seconds: 1), cancellationToken);
            var segments = await _speech.TranscribeAsync(probeFile, "probe", cancellationToken);
            return new ModelReadiness(
                ModelRuntimeState.Ready,
                "Ready. Test transcription completed.",
                "Model " + _speech.ModelId + " produced "
                    + segments.Count.ToString(CultureInfo.InvariantCulture) + " segment(s) for the probe tone.");
        }
        finally
        {
            try
            {
                if (File.Exists(probeFile))
                {
                    File.Delete(probeFile);
                }
            }
            catch (IOException)
            {
                // A leftover probe file in the temp directory is harmless.
            }
        }
    }
}

/// <summary>Generates the tiny WAV fixtures used to prove the speech runtime works.</summary>
internal static class ProbeAudio
{
    /// <summary>Builds a 16 kHz mono 16-bit PCM WAV containing a quiet 440 Hz tone.</summary>
    public static byte[] CreateTone(int seconds)
    {
        const int SampleRate = 16_000;
        var sampleCount = SampleRate * Math.Max(1, seconds);
        var dataBytes = sampleCount * 2;

        using var memory = new MemoryStream(44 + dataBytes);
        using var writer = new BinaryWriter(memory);

        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);

        for (var i = 0; i < sampleCount; i++)
        {
            var value = Math.Sin(2 * Math.PI * 440 * i / SampleRate) * 0.2;
            writer.Write((short)(value * short.MaxValue));
        }

        writer.Flush();
        return memory.ToArray();
    }
}
