namespace Nexus.Intelligence.Embeddings;

using Nexus.Intelligence.Runtime;

/// <summary>Text embedding service backed by the exact local Qwen3 embedding model in Ollama.</summary>
public sealed class OllamaTextEmbeddingService : ITextEmbeddingService
{
    private readonly IOllamaRuntime _ollama;
    private string _modelVersion = "unknown";
    private int? _dimension;

    /// <summary>Creates the service.</summary>
    public OllamaTextEmbeddingService(IOllamaRuntime ollama) => _ollama = ollama;

    /// <inheritdoc />
    public string ModelId => IntelligenceDefaults.SemanticModelId;

    /// <inheritdoc />
    public string ModelVersion => _modelVersion;

    /// <inheritdoc />
    public int? Dimension => _dimension;

    /// <inheritdoc />
    public async Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken)
    {
        var batch = await EmbedBatchAsync([text], cancellationToken);
        return batch[0];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        var info = await _ollama.GetModelAsync(IntelligenceDefaults.SemanticEmbeddingModel, cancellationToken)
            ?? throw new InvalidOperationException(
                $"The Ollama model {IntelligenceDefaults.SemanticEmbeddingModel} is not installed.");

        _modelVersion = string.IsNullOrWhiteSpace(info.Digest) ? "unknown" : info.Digest;
        var vectors = await _ollama.EmbedAsync(
            IntelligenceDefaults.SemanticEmbeddingModel,
            texts,
            TimeSpan.FromSeconds(45),
            cancellationToken);

        if (vectors.Count > 0)
        {
            _dimension = vectors[0].Length;
        }

        return vectors;
    }
}
