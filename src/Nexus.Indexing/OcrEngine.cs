namespace Nexus.Indexing;

using System.Text;
using Microsoft.Extensions.Logging;
using Nexus.Storage;
using TesseractOCR;
using TesseractOCR.Enums;
using UglyToad.PdfPig;

/// <summary>Runtime state of the local OCR engine.</summary>
public enum OcrRuntimeHealth
{
    /// <summary>The engine can process images.</summary>
    Ready = 0,

    /// <summary>OCR is disabled by settings.</summary>
    Disabled,

    /// <summary>The local engine or language data is missing.</summary>
    Unavailable,

    /// <summary>The runtime failed its most recent probe or recognition call.</summary>
    Error,
}

/// <summary>Measured OCR runtime status for diagnostics.</summary>
public sealed record OcrRuntimeStatus(
    OcrRuntimeHealth Health,
    string Engine,
    string Language,
    string DataPath,
    string Message,
    string? Detail = null);

/// <summary>OCR text and state for one file.</summary>
public sealed record OcrExtractionResult(
    string? Text,
    OcrIndexStatus Status,
    string Engine,
    string Language,
    int PageCount,
    double? MeanConfidence,
    string? ErrorMessage)
{
    /// <summary>A skipped OCR result that should be persisted to avoid repeated work.</summary>
    public static OcrExtractionResult Skipped(string engine, string language, string reason) =>
        new(null, OcrIndexStatus.Skipped, engine, language, 0, null, reason);
}

/// <summary>Local OCR engine used by the crawler.</summary>
public interface IOcrEngine
{
    /// <summary>Returns current engine availability without throwing.</summary>
    OcrRuntimeStatus GetStatus(string language);

    /// <summary>Extracts text from an image file.</summary>
    Task<OcrExtractionResult> ExtractImageAsync(
        string path,
        string language,
        int maxCharacters,
        CancellationToken cancellationToken);

    /// <summary>Extracts text from rendered pages of a scanned/image-based PDF.</summary>
    Task<OcrExtractionResult> ExtractPdfAsync(
        string path,
        string language,
        int maxCharacters,
        CancellationToken cancellationToken);
}

/// <summary>
/// Tesseract-backed local OCR. The native API is synchronous, so calls are bounded by the
/// crawler's worker count and serialized through a small gate to keep background indexing polite.
/// </summary>
public sealed class TesseractOcrEngine : IOcrEngine, IDisposable
{
    private const string EngineName = "Tesseract 5.5";
    private const int MaxPdfOcrPages = 20;

    private readonly ILogger<TesseractOcrEngine> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    /// <summary>Creates the engine.</summary>
    public TesseractOcrEngine(ILogger<TesseractOcrEngine> logger) => _logger = logger;

    /// <inheritdoc />
    public OcrRuntimeStatus GetStatus(string language)
    {
        language = NormalizeLanguage(language);
        var dataPath = ResolveDataPath();
        var trainedData = Path.Combine(dataPath, language + ".traineddata");

        if (!Directory.Exists(dataPath))
        {
            return new OcrRuntimeStatus(
                OcrRuntimeHealth.Unavailable,
                EngineName,
                language,
                dataPath,
                "OCR language data directory is missing.");
        }

        if (!File.Exists(trainedData))
        {
            return new OcrRuntimeStatus(
                OcrRuntimeHealth.Unavailable,
                EngineName,
                language,
                dataPath,
                $"OCR language data is missing: {language}.traineddata");
        }

        return new OcrRuntimeStatus(
            OcrRuntimeHealth.Ready,
            EngineName,
            language,
            dataPath,
            "OCR runtime ready");
    }

    /// <inheritdoc />
    public async Task<OcrExtractionResult> ExtractImageAsync(
        string path,
        string language,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        language = NormalizeLanguage(language);
        cancellationToken.ThrowIfCancellationRequested();

        var status = GetStatus(language);
        if (status.Health != OcrRuntimeHealth.Ready)
        {
            return OcrExtractionResult.Skipped(status.Engine, status.Language, status.Message);
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(
                () => ExtractImageCore(path, status.DataPath, language, maxCharacters, cancellationToken),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<OcrExtractionResult> ExtractPdfAsync(
        string path,
        string language,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        language = NormalizeLanguage(language);
        cancellationToken.ThrowIfCancellationRequested();

        var status = GetStatus(language);
        if (status.Health != OcrRuntimeHealth.Ready)
        {
            return OcrExtractionResult.Skipped(status.Engine, status.Language, status.Message);
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(
                () => ExtractPdfCore(path, status.DataPath, language, maxCharacters, cancellationToken),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private OcrExtractionResult ExtractImageCore(
        string path,
        string dataPath,
        string language,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var engine = new Engine(dataPath, language, EngineMode.Default);
            using var image = TesseractOCR.Pix.Image.LoadFromFile(path);
            cancellationToken.ThrowIfCancellationRequested();

            using var page = engine.Process(image, PageSegMode.Auto);
            cancellationToken.ThrowIfCancellationRequested();

            var text = (page.Text ?? string.Empty).Trim();
            if (text.Length > maxCharacters)
            {
                text = text[..maxCharacters];
            }

            return string.IsNullOrWhiteSpace(text)
                ? new OcrExtractionResult(null, OcrIndexStatus.Empty, EngineName, language, 1, page.MeanConfidence, null)
                : new OcrExtractionResult(text, OcrIndexStatus.Indexed, EngineName, language, 1, page.MeanConfidence, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "OCR failed for {Path}.", path);
            return new OcrExtractionResult(null, OcrIndexStatus.Failed, EngineName, language, 1, null, ex.Message);
        }
    }

    private OcrExtractionResult ExtractPdfCore(
        string path,
        string dataPath,
        string language,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pageCount = CountPdfPages(path);
            if (pageCount <= 0)
            {
                return new OcrExtractionResult(null, OcrIndexStatus.Empty, EngineName, language, 0, null, null);
            }

            var pagesToProcess = Math.Min(pageCount, MaxPdfOcrPages);
            using var engine = new Engine(dataPath, language, EngineMode.Default);
            var builder = new StringBuilder(Math.Min(maxCharacters, 64 * 1024));
            var confidenceSum = 0d;
            var confidenceCount = 0;

            for (var pageNumber = 0; pageNumber < pagesToProcess && builder.Length < maxCharacters; pageNumber++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rendered = Path.Combine(
                    Path.GetTempPath(),
                    "nexus-pdf-ocr-" + Guid.NewGuid().ToString("N") + ".png");

                try
                {
                    using (var pdf = File.OpenRead(path))
                    {
                        PDFtoImage.Conversion.SavePng(rendered, pdf, page: pageNumber);
                    }

                    using var image = TesseractOCR.Pix.Image.LoadFromFile(rendered);
                    using var page = engine.Process(image, PageSegMode.Auto);
                    var text = (page.Text ?? string.Empty).Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        if (builder.Length > 0)
                        {
                            builder.Append('\n');
                        }

                        var remaining = maxCharacters - builder.Length;
                        builder.Append(text.Length > remaining ? text.AsSpan(0, remaining) : text.AsSpan());
                    }

                    confidenceSum += page.MeanConfidence;
                    confidenceCount++;
                }
                finally
                {
                    TryDelete(rendered);
                }
            }

            var combined = builder.ToString().Trim();
            double? meanConfidence = confidenceCount == 0 ? null : confidenceSum / confidenceCount;
            return string.IsNullOrWhiteSpace(combined)
                ? new OcrExtractionResult(null, OcrIndexStatus.Empty, EngineName, language, pagesToProcess, meanConfidence, null)
                : new OcrExtractionResult(combined, OcrIndexStatus.Indexed, EngineName, language, pagesToProcess, meanConfidence, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PDF OCR failed for {Path}.", path);
            return new OcrExtractionResult(null, OcrIndexStatus.Failed, EngineName, language, 0, null, ex.Message);
        }
    }

    private static int CountPdfPages(string path)
    {
        using var document = PdfDocument.Open(path, new UglyToad.PdfPig.ParsingOptions
        {
            UseLenientParsing = true,
            SkipMissingFonts = true,
        });
        return document.NumberOfPages;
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
            // Temporary OCR renders are best-effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Temporary OCR renders are best-effort cleanup.
        }
    }

    private static string ResolveDataPath() => Path.Combine(AppContext.BaseDirectory, "tessdata");

    private static string NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ? "eng" : language.Trim().ToLowerInvariant();

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Dispose();
    }
}
