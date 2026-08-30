namespace Nexus.Intelligence.Speech;

/// <summary>Reads enough of a whisper.cpp GGML header to verify the requested model architecture.</summary>
internal static class WhisperModelInspector
{
    /// <summary>Parses a local whisper.cpp GGML model header.</summary>
    public static WhisperModelInfo Inspect(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        var magic = reader.ReadUInt32();
        if (magic != 0x67676d6c)
        {
            throw new InvalidOperationException("Whisper model is not a whisper.cpp GGML file.");
        }

        var vocab = reader.ReadInt32();
        var audioContext = reader.ReadInt32();
        var audioState = reader.ReadInt32();
        var audioHead = reader.ReadInt32();
        var audioLayer = reader.ReadInt32();
        var textContext = reader.ReadInt32();
        var textState = reader.ReadInt32();
        var textHead = reader.ReadInt32();
        var textLayer = reader.ReadInt32();
        var melBins = reader.ReadInt32();
        var fileType = reader.ReadInt32();

        var architecture = (audioState, audioLayer, textState, textLayer) switch
        {
            (384, 4, 384, 4) => "tiny",
            (512, 6, 512, 6) => "base",
            (768, 12, 768, 12) => "small",
            (1024, 24, 1024, 24) => "medium",
            (1280, 32, 1280, 32) => "large",
            _ => "unknown",
        };

        return new WhisperModelInfo(
            path,
            new FileInfo(path).Length,
            vocab,
            audioContext,
            audioState,
            audioHead,
            audioLayer,
            textContext,
            textState,
            textHead,
            textLayer,
            melBins,
            fileType,
            architecture);
    }
}

/// <summary>Measured whisper.cpp model header values.</summary>
internal sealed record WhisperModelInfo(
    string Path,
    long SizeBytes,
    int VocabularySize,
    int AudioContext,
    int AudioState,
    int AudioHeads,
    int AudioLayers,
    int TextContext,
    int TextState,
    int TextHeads,
    int TextLayers,
    int MelBins,
    int FileType,
    string Architecture);
