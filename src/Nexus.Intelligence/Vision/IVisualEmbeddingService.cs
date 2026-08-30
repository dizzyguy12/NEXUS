namespace Nexus.Intelligence.Vision;

using Nexus.Intelligence.Models;

/// <summary>Embeds text prompts and local images into the SigLIP visual search space.</summary>
public interface IVisualEmbeddingService
{
    /// <summary>Stable model id stored with visual vectors.</summary>
    string ModelId { get; }

    /// <summary>Version fingerprint for the loaded local model files.</summary>
    string ModelVersion { get; }

    /// <summary>Embedding dimension once the model is loaded.</summary>
    int? Dimension { get; }

    /// <summary>Checks the local ONNX/tokenizer runtime and required model files.</summary>
    Task<IntelligenceModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Embeds a text prompt for image/video retrieval.</summary>
    Task<float[]> EmbedTextAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Embeds a local image file.</summary>
    Task<float[]> EmbedImageAsync(string imagePath, CancellationToken cancellationToken = default);
}
