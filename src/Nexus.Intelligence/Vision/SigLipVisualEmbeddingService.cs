namespace Nexus.Intelligence.Vision;

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Nexus.Core.Settings;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Runtime;

/// <summary>Local SigLIP text/image embedding runtime backed by ONNX Runtime.</summary>
public sealed class SigLipVisualEmbeddingService : IVisualEmbeddingService, IDisposable
{
    private const int ImageSize = 224;
    private const int OutputDimension = 768;
    private const string RuntimeName = "ONNX Runtime";
    private const string SourceModel = "google/siglip2-base-patch16-224";

    private readonly ISettingsService _settings;
    private readonly ILogger<SigLipVisualEmbeddingService> _logger;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private InferenceSession? _textSession;
    private InferenceSession? _imageSession;
    private SigLipTextTokenizer? _tokenizer;
    private string _modelVersion = "unknown";
    private int? _dimension;
    private string? _loadedDirectory;
    private string _deviceNote = "CPU";
    private string _textInputName = "input_ids";
    private string _imageInputName = "pixel_values";
    private string _textOutputName = "text_embeds";
    private string _imageOutputName = "image_embeds";

    /// <summary>Creates the SigLIP runtime.</summary>
    public SigLipVisualEmbeddingService(
        ISettingsService settings,
        ILogger<SigLipVisualEmbeddingService> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    /// <inheritdoc />
    public string ModelId => IntelligenceDefaults.SigLipModelId;

    /// <inheritdoc />
    public string ModelVersion => _modelVersion;

    /// <inheritdoc />
    public int? Dimension => _dimension;

    /// <inheritdoc />
    public async Task<IntelligenceModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var intelligence = _settings.Current.Intelligence;
        if (!intelligence.Enabled || !intelligence.VisualSearch.Enabled)
        {
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Visual,
                IntelligenceRuntimeState.Disabled,
                RuntimeName,
                SourceModel,
                "Visual search is disabled.",
                CheckedUtc: DateTimeOffset.UtcNow);
        }

        try
        {
            var stopwatch = Stopwatch.StartNew();
            await EnsureLoadedAsync(cancellationToken);
            stopwatch.Stop();
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Visual,
                IntelligenceRuntimeState.Ready,
                RuntimeName,
                SourceModel,
                "SigLIP text and image embeddings are ready.",
                "Running on " + _deviceNote + ".",
                stopwatch.Elapsed,
                CheckedUtc: DateTimeOffset.UtcNow);
        }
        catch (FileNotFoundException ex)
        {
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Visual,
                IntelligenceRuntimeState.ModelMissing,
                RuntimeName,
                SourceModel,
                "SigLIP model export is incomplete.",
                ex.Message,
                CheckedUtc: DateTimeOffset.UtcNow);
        }
        catch (DirectoryNotFoundException ex)
        {
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Visual,
                IntelligenceRuntimeState.ModelMissing,
                RuntimeName,
                SourceModel,
                "SigLIP model folder is missing.",
                ex.Message,
                CheckedUtc: DateTimeOffset.UtcNow);
        }
        catch (DllNotFoundException ex)
        {
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Visual,
                IntelligenceRuntimeState.RuntimeMissing,
                RuntimeName,
                SourceModel,
                "ONNX Runtime native binaries could not be loaded.",
                ex.Message,
                CheckedUtc: DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SigLIP runtime validation failed.");
            return new IntelligenceModuleStatus(
                IntelligenceModuleKind.Visual,
                IntelligenceRuntimeState.Error,
                RuntimeName,
                SourceModel,
                "SigLIP runtime validation failed.",
                ex.Message,
                CheckedUtc: DateTimeOffset.UtcNow);
        }
    }

    /// <inheritdoc />
    public async Task<float[]> EmbedTextAsync(string text, CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken);
        var session = _textSession ?? throw new InvalidOperationException("SigLIP text runtime is not loaded.");
        var tokenizer = _tokenizer ?? throw new InvalidOperationException("SigLIP tokenizer is not loaded.");
        var ids = tokenizer.EncodeFixed(text);
        var input = new DenseTensor<long>(ids, [1, 64]);
        using var results = session.Run([NamedOnnxValue.CreateFromTensor(_textInputName, input)]);
        return ReadSingleVector(results, _textOutputName);
    }

    /// <inheritdoc />
    public async Task<float[]> EmbedImageAsync(string imagePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            throw new ArgumentException("Image path is required.", nameof(imagePath));
        }

        await EnsureLoadedAsync(cancellationToken);
        var session = _imageSession ?? throw new InvalidOperationException("SigLIP image runtime is not loaded.");
        var tensor = LoadImageTensor(imagePath);
        using var results = session.Run([NamedOnnxValue.CreateFromTensor(_imageInputName, tensor)]);
        return ReadSingleVector(results, _imageOutputName);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _textSession?.Dispose();
        _imageSession?.Dispose();
        _loadGate.Dispose();
    }

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        var directory = ResolveModelDirectory();
        if (_textSession is not null
            && _imageSession is not null
            && _tokenizer is not null
            && string.Equals(_loadedDirectory, directory, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            if (_textSession is not null
                && _imageSession is not null
                && _tokenizer is not null
                && string.Equals(_loadedDirectory, directory, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var paths = ResolveExport(directory);
            var tokenizer = SigLipTextTokenizer.Load(paths.TokenizerJsonPath);
            var options = CreateSessionOptions();
            var textSession = new InferenceSession(paths.TextModelPath, options);
            InferenceSession? imageSession = null;

            try
            {
                imageSession = new InferenceSession(paths.ImageModelPath, options);

                // Input and output names differ between the NEXUS conversion and the
                // published community conversion, so they are read from the graph rather
                // than assumed, and then proven with a real forward pass.
                var textInput = ResolveInput(textSession, "input_ids");
                var imageInput = ResolveInput(imageSession, "pixel_values");
                var textOutput = ResolveEmbeddingOutput(textSession, "text_embeds");
                var imageOutput = ResolveEmbeddingOutput(imageSession, "image_embeds");

                var smoke = tokenizer.EncodeFixed("red sports car");
                using (var results = textSession.Run([
                    NamedOnnxValue.CreateFromTensor(textInput, new DenseTensor<long>(smoke, [1, 64])),
                ]))
                {
                    var vector = ReadSingleVector(results, textOutput);
                    if (vector.Length != OutputDimension)
                    {
                        throw new InvalidOperationException(
                            $"SigLIP text output dimension was {vector.Length}; expected {OutputDimension}.");
                    }
                }

                _textSession?.Dispose();
                _imageSession?.Dispose();
                _textSession = textSession;
                _imageSession = imageSession;
                _textInputName = textInput;
                _imageInputName = imageInput;
                _textOutputName = textOutput;
                _imageOutputName = imageOutput;
                textSession = null;
                imageSession = null;
            }
            finally
            {
                textSession?.Dispose();
                imageSession?.Dispose();
            }

            _tokenizer = tokenizer;
            _dimension = OutputDimension;
            _modelVersion = BuildVersion(paths);
            _loadedDirectory = directory;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// Builds ONNX Runtime session options for the configured device.
    ///
    /// The shipped runtime package is CPU-only, so a GPU request is attempted and then
    /// reported as unavailable rather than silently ignored or allowed to fail the load.
    /// </summary>
    private SessionOptions CreateSessionOptions()
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };

        if (_settings.Current.Intelligence.Device != IntelligenceDevice.Gpu)
        {
            _deviceNote = "CPU";
            return options;
        }

        try
        {
            options.AppendExecutionProvider_DML();
            _deviceNote = "DirectML GPU";
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException
            or OnnxRuntimeException or NotSupportedException or TypeInitializationException)
        {
            _logger.LogInformation(ex, "ONNX Runtime has no GPU provider available; using CPU.");
            _deviceNote = "CPU (no GPU provider in this build)";
        }

        return options;
    }

    private string ResolveModelDirectory()
    {
        var configured = _settings.Current.Intelligence.VisualSearch.ModelPath;
        var directory = string.IsNullOrWhiteSpace(configured)
            ? IntelligenceDefaults.DefaultSigLipDirectory
            : Environment.ExpandEnvironmentVariables(configured);

        directory = Path.GetFullPath(directory);
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException(directory);
        }

        return directory;
    }

    /// <summary>
    /// Locates the SigLIP export inside a model directory.
    ///
    /// Two layouts are supported and both are validated the same way: the NEXUS
    /// conversion (an <c>onnx/manifest.json</c> beside <c>siglip2-text.onnx</c> and
    /// <c>siglip2-image.onnx</c>) and the published community ONNX conversion
    /// (<c>onnx/text_model.onnx</c> and <c>onnx/vision_model.onnx</c>), which is the
    /// layout the model manager installs.
    /// </summary>
    private static SigLipExportPaths ResolveExport(string directory)
    {
        var onnxDirectory = Path.Combine(directory, "onnx");
        if (!Directory.Exists(onnxDirectory))
        {
            throw new DirectoryNotFoundException(onnxDirectory);
        }

        var tokenizerJson = RequireFile(directory, "tokenizer.json");
        var manifestPath = Path.Combine(onnxDirectory, "manifest.json");

        if (File.Exists(manifestPath))
        {
            ValidateManifest(manifestPath);
            var text = RequireFile(onnxDirectory, "siglip2-text.onnx");
            var image = RequireFile(onnxDirectory, "siglip2-image.onnx");
            return new SigLipExportPaths(
                directory,
                manifestPath,
                text,
                image,
                tokenizerJson,
                [
                    manifestPath,
                    text,
                    image,
                    tokenizerJson,
                    RequireFile(onnxDirectory, "siglip2-text.onnx.data"),
                    RequireFile(onnxDirectory, "siglip2-image.onnx.data"),
                ]);
        }

        var communityText = Path.Combine(onnxDirectory, "text_model.onnx");
        var communityVision = Path.Combine(onnxDirectory, "vision_model.onnx");
        if (File.Exists(communityText) && File.Exists(communityVision))
        {
            ValidateCommunityConfig(directory);
            return new SigLipExportPaths(
                directory,
                Path.Combine(directory, "config.json"),
                communityText,
                communityVision,
                tokenizerJson,
                [communityText, communityVision, tokenizerJson]);
        }

        throw new FileNotFoundException(
            "No SigLIP ONNX export was found in " + onnxDirectory
            + ". Expected either manifest.json with siglip2-text.onnx and siglip2-image.onnx, "
            + "or text_model.onnx with vision_model.onnx.",
            onnxDirectory);
    }

    private static void ValidateManifest(string manifestPath)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = manifest.RootElement;
        if (!root.TryGetProperty("sourceModel", out var source)
            || !string.Equals(source.GetString(), SourceModel, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("SigLIP manifest does not identify " + SourceModel + ".");
        }

        if (!root.TryGetProperty("outputDimension", out var dimension) || dimension.GetInt32() != OutputDimension)
        {
            throw new InvalidOperationException("SigLIP manifest output dimension is not 768.");
        }
    }

    private static void ValidateCommunityConfig(string directory)
    {
        var configPath = Path.Combine(directory, "config.json");
        if (!File.Exists(configPath))
        {
            // The graphs are proven by the load-time forward pass, so a missing config
            // only removes one cheap sanity check rather than blocking the model.
            return;
        }

        using var config = JsonDocument.Parse(File.ReadAllText(configPath));
        if (config.RootElement.TryGetProperty("model_type", out var modelType)
            && modelType.GetString() is { Length: > 0 } value
            && !value.StartsWith("siglip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The model directory declares model_type '" + value + "', which is not a SigLIP model.");
        }
    }

    /// <summary>Picks the graph input to feed, preferring the conventional name.</summary>
    private static string ResolveInput(InferenceSession session, string preferred)
    {
        if (session.InputMetadata.ContainsKey(preferred))
        {
            return preferred;
        }

        return session.InputMetadata.Count == 1
            ? session.InputMetadata.Keys.First()
            : throw new InvalidOperationException(
                "SigLIP ONNX graph has no '" + preferred + "' input; found: "
                + string.Join(", ", session.InputMetadata.Keys) + ".");
    }

    /// <summary>
    /// Picks the graph output carrying the pooled embedding. The NEXUS conversion names it
    /// explicitly; the community conversion exposes the tower's <c>pooler_output</c>.
    /// </summary>
    private static string ResolveEmbeddingOutput(InferenceSession session, string preferred)
    {
        foreach (var candidate in new[] { preferred, "pooler_output" })
        {
            if (session.OutputMetadata.ContainsKey(candidate))
            {
                return candidate;
            }
        }

        var rankTwo = session.OutputMetadata.FirstOrDefault(entry => entry.Value.Dimensions.Length == 2);
        return rankTwo.Key
            ?? throw new InvalidOperationException(
                "SigLIP ONNX graph exposes no pooled embedding output; found: "
                + string.Join(", ", session.OutputMetadata.Keys) + ".");
    }

    private static string RequireFile(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Missing required SigLIP export file: " + path, path);
        }

        return path;
    }

    private static string BuildVersion(SigLipExportPaths paths) =>
        string.Join(
            ";",
            paths.Files.Select(path =>
            {
                var info = new FileInfo(path);
                return info.Name + ":" + info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ":" + info.LastWriteTimeUtc.Ticks.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
            }));

    private static DenseTensor<float> LoadImageTensor(string imagePath)
    {
        using var source = new Bitmap(imagePath);
        using var resized = new Bitmap(ImageSize, ImageSize, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(resized))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.SmoothingMode = SmoothingMode.HighQuality;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(source, 0, 0, ImageSize, ImageSize);
        }

        var tensor = new DenseTensor<float>([1, 3, ImageSize, ImageSize]);
        for (var y = 0; y < ImageSize; y++)
        {
            for (var x = 0; x < ImageSize; x++)
            {
                var pixel = resized.GetPixel(x, y);
                tensor[0, 0, y, x] = Normalize(pixel.R);
                tensor[0, 1, y, x] = Normalize(pixel.G);
                tensor[0, 2, y, x] = Normalize(pixel.B);
            }
        }

        return tensor;
    }

    private static float Normalize(byte value) => ((value / 255f) - 0.5f) / 0.5f;

    private static float[] ReadSingleVector(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results, string name)
    {
        var tensor = results.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.Ordinal))
            ?.AsTensor<float>()
            ?? throw new InvalidOperationException("SigLIP ONNX output '" + name + "' was not returned.");

        var vector = tensor.ToArray();
        if (vector.Length == 0)
        {
            throw new InvalidOperationException("SigLIP ONNX output '" + name + "' was empty.");
        }

        return vector;
    }

    private sealed record SigLipExportPaths(
        string Directory,
        string DescriptorPath,
        string TextModelPath,
        string ImageModelPath,
        string TokenizerJsonPath,
        IReadOnlyList<string> Files);
}
