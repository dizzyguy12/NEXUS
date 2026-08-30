namespace Nexus.Intelligence.Runtime;

using Nexus.Core;

/// <summary>Central defaults for exact local models required by NEXUS 2.0.</summary>
public static class IntelligenceDefaults
{
    /// <summary>Local Ollama HTTP endpoint.</summary>
    public const string OllamaEndpoint = "http://127.0.0.1:11434";

    /// <summary>Exact Ollama embedding model required for semantic search.</summary>
    public const string SemanticEmbeddingModel = "qwen3-embedding:0.6b";

    /// <summary>Stable semantic model id stored with vectors.</summary>
    public const string SemanticModelId = "qwen3-embedding-0.6b";

    /// <summary>Exact Ollama generation model required for query interpretation.</summary>
    public const string QueryInterpreterModel = "qwen3:4b";

    /// <summary>Stable query model id shown in UI/settings.</summary>
    public const string QueryInterpreterModelId = "qwen3-4b";

    /// <summary>Exact SigLIP model folder name.</summary>
    public const string SigLipModelId = "siglip2-base-patch16-224";

    /// <summary>Exact Whisper model id.</summary>
    public const string WhisperModelId = "whisper-small";

    /// <summary>Current text chunk extraction version.</summary>
    public const string TextExtractionVersion = "text-chunker-v1";

    /// <summary>Expected SigLIP source directory.</summary>
    public static string DefaultSigLipDirectory =>
        Path.Combine(NexusPaths.ModelDirectory, SigLipModelId);

    /// <summary>Expected Whisper GGML file.</summary>
    public static string DefaultWhisperModelFile =>
        Path.Combine(NexusPaths.ModelDirectory, WhisperModelId, "ggml-small.bin");
}
