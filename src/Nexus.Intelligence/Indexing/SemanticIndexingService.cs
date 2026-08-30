namespace Nexus.Intelligence.Indexing;

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Nexus.Core.Settings;
using Nexus.Intelligence.Embeddings;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Runtime;
using Nexus.Intelligence.VectorSearch;

/// <summary>Builds semantic embeddings from already-indexed local text.</summary>
public sealed class SemanticIndexingService : ISemanticIndexingService
{
    private const string ModuleName = "semantic";

    private readonly ISettingsService _settings;
    private readonly IOllamaRuntime _ollama;
    private readonly ITextEmbeddingService _embeddings;
    private readonly ISemanticTextSource _source;
    private readonly SemanticChunker _chunker;
    private readonly IIntelligenceVectorStore _vectors;
    private readonly ILogger<SemanticIndexingService> _logger;

    /// <summary>Creates the semantic indexing service.</summary>
    public SemanticIndexingService(
        ISettingsService settings,
        IOllamaRuntime ollama,
        ITextEmbeddingService embeddings,
        ISemanticTextSource source,
        SemanticChunker chunker,
        IIntelligenceVectorStore vectors,
        ILogger<SemanticIndexingService> logger)
    {
        _settings = settings;
        _ollama = ollama;
        _embeddings = embeddings;
        _source = source;
        _chunker = chunker;
        _vectors = vectors;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IntelligenceModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var intelligence = _settings.Current.Intelligence;
        if (!intelligence.Enabled || !intelligence.SemanticSearch.Enabled)
        {
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Semantic,
                IntelligenceRuntimeState.Disabled,
                "Ollama",
                IntelligenceDefaults.SemanticEmbeddingModel,
                "Semantic search is disabled.",
                CheckedUtc: DateTimeOffset.UtcNow);
        }

        var health = await _ollama.CheckHealthAsync(cancellationToken);
        if (!health.ServiceReachable)
        {
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Semantic,
                health.State,
                "Ollama",
                IntelligenceDefaults.SemanticEmbeddingModel,
                health.Message,
                health.Detail,
                CheckedUtc: health.CheckedUtc);
        }

        if (!health.Models.ContainsKey(IntelligenceDefaults.SemanticEmbeddingModel))
        {
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Semantic,
                IntelligenceRuntimeState.ModelMissing,
                "Ollama",
                IntelligenceDefaults.SemanticEmbeddingModel,
                $"Missing Ollama model {IntelligenceDefaults.SemanticEmbeddingModel}.",
                CheckedUtc: health.CheckedUtc);
        }

        return new IntelligenceModuleStatus(
            IntelligenceModuleKind.Semantic,
            IntelligenceRuntimeState.Ready,
            "Ollama",
            IntelligenceDefaults.SemanticEmbeddingModel,
            "Qwen3 embedding model is ready.",
            CheckedUtc: health.CheckedUtc);
    }

    /// <inheritdoc />
    public async Task<SemanticIndexingResult> IndexBatchAsync(
        int candidateLimit,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var status = await GetStatusAsync(cancellationToken);
        if (status.State != IntelligenceRuntimeState.Ready)
        {
            return new SemanticIndexingResult(0, 0, 0, 0, stopwatch.Elapsed, status.Message);
        }

        var model = await _ollama.GetModelAsync(IntelligenceDefaults.SemanticEmbeddingModel, cancellationToken)
            ?? throw new InvalidOperationException($"Missing model {IntelligenceDefaults.SemanticEmbeddingModel}.");
        var modelVersion = string.IsNullOrWhiteSpace(model.Digest) ? "unknown" : model.Digest;

        var candidates = await _source.GetCandidatesAsync(Math.Max(1, candidateLimit), cancellationToken);
        var pending = new List<SemanticChunk>();
        var seen = 0;
        var skipped = 0;

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var chunk in _chunker.Chunk(candidate))
            {
                seen++;
                if (await _vectors.HasCurrentChunkAsync(
                    ModuleName,
                    chunk.SourceKind,
                    chunk.SourceId,
                    chunk.ChunkId,
                    _embeddings.ModelId,
                    modelVersion,
                    chunk.SourceFingerprint,
                    chunk.ExtractionVersion,
                    cancellationToken))
                {
                    skipped++;
                    continue;
                }

                pending.Add(chunk);
            }
        }

        var indexed = 0;
        foreach (var batch in pending.Chunk(BatchSize()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var texts = batch.Select(c => c.Text).ToList();
            var vectors = await _embeddings.EmbedBatchAsync(texts, cancellationToken);
            await _vectors.UpsertAsync(
                ModuleName,
                _embeddings.ModelId,
                _embeddings.ModelVersion == "unknown" ? modelVersion : _embeddings.ModelVersion,
                batch.Zip(vectors, (chunk, vector) => (chunk, vector)).ToList(),
                cancellationToken);
            indexed += vectors.Count;
        }

        stopwatch.Stop();
        var message = indexed == 0
            ? "Semantic index is already current for the scanned batch."
            : $"Indexed {indexed:N0} semantic chunk{(indexed == 1 ? string.Empty : "s")}.";

        _logger.LogInformation(
            "Semantic indexing read {Candidates} candidates, saw {Seen} chunks, indexed {Indexed}, skipped {Skipped} in {Elapsed}ms.",
            candidates.Count, seen, indexed, skipped, stopwatch.ElapsedMilliseconds);

        return new SemanticIndexingResult(
            candidates.Count,
            seen,
            indexed,
            skipped,
            stopwatch.Elapsed,
            message);
    }

    private int BatchSize() => _settings.Current.Intelligence.PerformanceMode switch
    {
        IntelligencePerformanceMode.Low => 2,
        IntelligencePerformanceMode.Maximum => 12,
        _ => 6,
    };
}
