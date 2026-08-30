namespace Nexus.Intelligence.Runtime;

using Nexus.Intelligence.Models;

/// <summary>Progress reported while Ollama downloads a model.</summary>
/// <param name="Status">Ollama's own status line, for example "pulling manifest".</param>
/// <param name="Completed">Bytes received so far, when known.</param>
/// <param name="Total">Total bytes, when known.</param>
public sealed record OllamaPullProgress(string Status, long? Completed, long? Total);

/// <summary>Local Ollama runtime used for exact required Qwen models.</summary>
public interface IOllamaRuntime
{
    /// <summary>Checks executable/service/model state without throwing for ordinary local failures.</summary>
    Task<OllamaHealth> CheckHealthAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns one local model from Ollama, or null when it is missing.</summary>
    Task<OllamaModelInfo?> GetModelAsync(string model, CancellationToken cancellationToken = default);

    /// <summary>Generates embeddings from an exact local Ollama model.</summary>
    Task<IReadOnlyList<float[]>> EmbedAsync(
        string model,
        IReadOnlyList<string> inputs,
        TimeSpan timeout,
        CancellationToken cancellationToken);

    /// <summary>
    /// Downloads a model into the local Ollama store, reporting byte progress. Ollama owns
    /// the storage, so NEXUS never copies multi-gigabyte weights of its own.
    /// </summary>
    Task PullAsync(
        string model,
        IProgress<OllamaPullProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>Removes a model from the local Ollama store.</summary>
    Task DeleteAsync(string model, CancellationToken cancellationToken);

    /// <summary>Runs a local completion model and returns the raw response string.</summary>
    Task<string> GenerateAsync(
        string model,
        string prompt,
        string? format,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}
