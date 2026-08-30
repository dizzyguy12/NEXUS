namespace Nexus.Intelligence.Embeddings;

/// <summary>Generates local text embeddings for semantic indexing and retrieval.</summary>
public interface ITextEmbeddingService
{
    /// <summary>Exact local model id used by this service.</summary>
    string ModelId { get; }

    /// <summary>Version/digest persisted with vectors.</summary>
    string ModelVersion { get; }

    /// <summary>Embedding dimension once known.</summary>
    int? Dimension { get; }

    /// <summary>Embeds one text input.</summary>
    Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken);

    /// <summary>Embeds a bounded batch of text inputs.</summary>
    Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken);
}
