namespace Nexus.App.Services;

using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Storage;

/// <summary>Rendered preview payload consumed by the search preview panel.</summary>
public sealed record PreviewDocument
{
    /// <summary>Preview category shown in the panel header.</summary>
    public string Kind { get; init; } = "Metadata";

    /// <summary>Short summary line.</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>Bounded textual preview or metadata fallback.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>Scaled image payload, when the selected result is a supported image.</summary>
    public ImageSource? Image { get; init; }
}

/// <summary>One modular preview provider.</summary>
public interface IPreviewProvider
{
    /// <summary>True when this provider can create a useful preview for the result.</summary>
    bool CanPreview(SearchResult result, IndexedFile? indexed);

    /// <summary>Creates a bounded preview. Implementations must never throw for corrupt input.</summary>
    Task<PreviewDocument> LoadAsync(
        SearchResult result,
        IndexedFile? indexed,
        IIndexStore index,
        CancellationToken cancellationToken);
}

/// <summary>Facade over the registered preview providers.</summary>
public interface IPreviewService
{
    /// <summary>Creates the best available preview for a search result.</summary>
    Task<PreviewDocument> LoadAsync(SearchResult result, CancellationToken cancellationToken);
}

/// <summary>Default preview service used by the search workspace.</summary>
public sealed class PreviewService : IPreviewService
{
    private readonly IIndexStore _index;
    private readonly IReadOnlyList<IPreviewProvider> _providers =
    [
        new ImagePreviewProvider(),
        new ArchivePreviewProvider(),
        new OfficePreviewProvider(),
        new PdfPreviewProvider(),
        new TextPreviewProvider(),
        new ProjectPreviewProvider(),
        new RemotePreviewProvider(),
        new FallbackPreviewProvider(),
    ];

    /// <summary>Creates the service.</summary>
    public PreviewService(IIndexStore index) => _index = index;

    /// <inheritdoc />
    public async Task<PreviewDocument> LoadAsync(SearchResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);

        IndexedFile? indexed = null;
        if (result.Location is { Length: > 0 } location && !IsHttp(location))
        {
            indexed = await _index.GetByPathAsync(location, cancellationToken);
        }

        foreach (var provider in _providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!provider.CanPreview(result, indexed))
            {
                continue;
            }

            return await provider.LoadAsync(result, indexed, _index, cancellationToken);
        }

        return PreviewHelpers.Metadata(result, indexed, "Metadata", "No preview provider matched this result.");
    }

    private static bool IsHttp(string location) =>
        Uri.TryCreate(location, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}

internal sealed class TextPreviewProvider : IPreviewProvider
{
    public bool CanPreview(SearchResult result, IndexedFile? indexed)
    {
        var ext = PreviewHelpers.Extension(result, indexed);
        return result.Preview is PreviewKind.Text
            || result.Kind is ResultKind.Code or ResultKind.Document or ResultKind.Data
            || FileKindMap.IsPlainText(ext);
    }

    public async Task<PreviewDocument> LoadAsync(
        SearchResult result,
        IndexedFile? indexed,
        IIndexStore index,
        CancellationToken cancellationToken)
    {
        var text = indexed is not null ? await index.GetContentAsync(indexed.Id, cancellationToken) : null;
        if (string.IsNullOrWhiteSpace(text) && result.Location is { Length: > 0 } path && File.Exists(path))
        {
            text = await PreviewHelpers.ReadTextBoundedAsync(path, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return PreviewHelpers.Metadata(result, indexed, "Text", "No extracted text is available.");
        }

        var numbered = PreviewHelpers.WithLineNumbers(text, result.Kind is ResultKind.Code);
        return new PreviewDocument
        {
            Kind = result.Kind is ResultKind.Code ? "Code" : "Text",
            Summary = PreviewHelpers.LocalSummary(result, indexed),
            Text = numbered,
        };
    }
}

internal sealed class ImagePreviewProvider : IPreviewProvider
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "jpg", "jpeg", "webp", "gif", "bmp", "tif", "tiff",
    };

    public bool CanPreview(SearchResult result, IndexedFile? indexed) =>
        result.Kind is ResultKind.Image || Extensions.Contains(PreviewHelpers.Extension(result, indexed));

    public Task<PreviewDocument> LoadAsync(
        SearchResult result,
        IndexedFile? indexed,
        IIndexStore index,
        CancellationToken cancellationToken)
    {
        if (result.Location is not { Length: > 0 } path || !File.Exists(path))
        {
            return Task.FromResult(PreviewHelpers.Metadata(result, indexed, "Image", "Image file is not reachable."));
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 420;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();

            return Task.FromResult(new PreviewDocument
            {
                Kind = "Image",
                Summary = $"{bitmap.PixelWidth:N0} x {bitmap.PixelHeight:N0} px · {PreviewHelpers.LocalSummary(result, indexed)}",
                Text = PreviewHelpers.MetadataText(result, indexed),
                Image = bitmap,
            });
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException)
        {
            return Task.FromResult(PreviewHelpers.Metadata(result, indexed, "Image", "Image preview failed; metadata is shown instead."));
        }
    }
}

internal sealed class ArchivePreviewProvider : IPreviewProvider
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "zip", "rar", "7z", "tar", "gz", "tgz",
    };

    public bool CanPreview(SearchResult result, IndexedFile? indexed) =>
        result.Kind is ResultKind.Archive || Extensions.Contains(PreviewHelpers.Extension(result, indexed));

    public async Task<PreviewDocument> LoadAsync(
        SearchResult result,
        IndexedFile? indexed,
        IIndexStore index,
        CancellationToken cancellationToken)
    {
        var entries = indexed is not null
            ? await index.GetArchiveEntriesAsync(indexed.Id, 350, cancellationToken)
            : [];

        if (entries.Count == 0 && PreviewHelpers.Extension(result, indexed).Equals("zip", StringComparison.OrdinalIgnoreCase)
            && result.Location is { Length: > 0 } path && File.Exists(path))
        {
            entries = PreviewHelpers.ReadZipEntries(path, 350);
        }

        var match = result.Meta(ResultMetadataKeys.ArchiveMatch);
        var ordered = entries
            .OrderByDescending(e => !string.IsNullOrWhiteSpace(match)
                && e.Name.Contains(match, StringComparison.OrdinalIgnoreCase))
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(match))
        {
            builder.AppendLine("MATCH");
            builder.AppendLine(match);
            builder.AppendLine();
        }

        builder.AppendLine($"ENTRIES ({ordered.Count:N0} shown)");
        foreach (var entry in ordered.Take(250))
        {
            cancellationToken.ThrowIfCancellationRequested();
            builder.AppendLine("  " + entry.Name + (entry.SizeBytes > 0 ? $"  {PreviewHelpers.Bytes(entry.SizeBytes)}" : string.Empty));
        }

        if (ordered.Count == 0)
        {
            builder.AppendLine("No indexed archive entries are available.");
        }

        return new PreviewDocument
        {
            Kind = "Archive",
            Summary = PreviewHelpers.LocalSummary(result, indexed),
            Text = builder.ToString().TrimEnd(),
        };
    }
}

internal sealed class OfficePreviewProvider : IPreviewProvider
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "docx", "pptx", "xlsx",
    };

    public bool CanPreview(SearchResult result, IndexedFile? indexed) =>
        Extensions.Contains(PreviewHelpers.Extension(result, indexed));

    public Task<PreviewDocument> LoadAsync(
        SearchResult result,
        IndexedFile? indexed,
        IIndexStore index,
        CancellationToken cancellationToken)
    {
        if (result.Location is not { Length: > 0 } path || !File.Exists(path))
        {
            return Task.FromResult(PreviewHelpers.Metadata(result, indexed, "Office", "Office file is not reachable."));
        }

        try
        {
            using var archive = ZipFile.OpenRead(path);
            var ext = PreviewHelpers.Extension(result, indexed);
            var names = ext switch
            {
                "docx" => archive.Entries.Where(e => e.FullName.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase)),
                "pptx" => archive.Entries.Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase)
                                                   && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)),
                "xlsx" => archive.Entries.Where(e => e.FullName.Equals("xl/sharedStrings.xml", StringComparison.OrdinalIgnoreCase)
                                                   || e.FullName.Equals("xl/workbook.xml", StringComparison.OrdinalIgnoreCase)),
                _ => [],
            };

            var text = new StringBuilder();
            foreach (var entry in names.Take(40))
            {
                cancellationToken.ThrowIfCancellationRequested();
                text.AppendLine(PreviewHelpers.XmlText(entry, 12_000));
            }

            return Task.FromResult(new PreviewDocument
            {
                Kind = ext.ToUpperInvariant(),
                Summary = PreviewHelpers.LocalSummary(result, indexed),
                Text = text.Length == 0
                    ? PreviewHelpers.MetadataText(result, indexed)
                    : PreviewHelpers.WithLineNumbers(text.ToString(), false),
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or XmlException)
        {
            return Task.FromResult(PreviewHelpers.Metadata(result, indexed, "Office", "Office preview failed; metadata is shown instead."));
        }
    }
}

internal sealed class PdfPreviewProvider : IPreviewProvider
{
    public bool CanPreview(SearchResult result, IndexedFile? indexed) =>
        PreviewHelpers.Extension(result, indexed).Equals("pdf", StringComparison.OrdinalIgnoreCase);

    public async Task<PreviewDocument> LoadAsync(
        SearchResult result,
        IndexedFile? indexed,
        IIndexStore index,
        CancellationToken cancellationToken)
    {
        var text = indexed is not null ? await index.GetContentAsync(indexed.Id, cancellationToken) : null;
        var pageHint = string.Empty;
        if (result.Location is { Length: > 0 } path && File.Exists(path))
        {
            pageHint = PreviewHelpers.PdfPageHint(path);
        }

        return new PreviewDocument
        {
            Kind = "PDF",
            Summary = string.IsNullOrWhiteSpace(pageHint)
                ? PreviewHelpers.LocalSummary(result, indexed)
                : pageHint + " · " + PreviewHelpers.LocalSummary(result, indexed),
            Text = string.IsNullOrWhiteSpace(text)
                ? PreviewHelpers.MetadataText(result, indexed)
                : PreviewHelpers.WithLineNumbers(text, false),
        };
    }
}

internal sealed class ProjectPreviewProvider : IPreviewProvider
{
    public bool CanPreview(SearchResult result, IndexedFile? indexed) =>
        result.Kind is ResultKind.Project or ResultKind.Repository || result.Preview is PreviewKind.Project;

    public Task<PreviewDocument> LoadAsync(
        SearchResult result,
        IndexedFile? indexed,
        IIndexStore index,
        CancellationToken cancellationToken) =>
        Task.FromResult(PreviewHelpers.Metadata(result, indexed, "Project", PreviewHelpers.MetadataText(result, indexed)));
}

internal sealed class RemotePreviewProvider : IPreviewProvider
{
    public bool CanPreview(SearchResult result, IndexedFile? indexed) =>
        result.Preview is PreviewKind.Remote
        || result.Kind is ResultKind.WebPage or ResultKind.BrowserHistory or ResultKind.BrowserBookmark or ResultKind.Resource;

    public Task<PreviewDocument> LoadAsync(
        SearchResult result,
        IndexedFile? indexed,
        IIndexStore index,
        CancellationToken cancellationToken) =>
        Task.FromResult(PreviewHelpers.Metadata(result, indexed, "Web", PreviewHelpers.MetadataText(result, indexed)));
}

internal sealed class FallbackPreviewProvider : IPreviewProvider
{
    public bool CanPreview(SearchResult result, IndexedFile? indexed) => true;

    public Task<PreviewDocument> LoadAsync(
        SearchResult result,
        IndexedFile? indexed,
        IIndexStore index,
        CancellationToken cancellationToken) =>
        Task.FromResult(PreviewHelpers.Metadata(result, indexed, "Metadata", PreviewHelpers.MetadataText(result, indexed)));
}

internal static class PreviewHelpers
{
    private const int MaxPreviewChars = 80_000;

    public static string Extension(SearchResult result, IndexedFile? indexed) =>
        FileKindMap.NormalizeExtension(indexed?.Extension ?? result.Extension ?? result.Location ?? result.Title);

    public static async Task<string> ReadTextBoundedAsync(string path, CancellationToken cancellationToken)
    {
        var buffer = new char[8192];
        var builder = new StringBuilder();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 8192, FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: false);

        while (builder.Length < MaxPreviewChars)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaxPreviewChars - builder.Length)), cancellationToken);
            if (read == 0)
            {
                break;
            }

            builder.Append(buffer, 0, read);
        }

        if (!reader.EndOfStream)
        {
            builder.AppendLine();
            builder.Append('…');
        }

        return builder.ToString();
    }

    public static IReadOnlyList<ArchiveEntryWrite> ReadZipEntries(string path, int limit)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.Entries
                .Take(limit)
                .Select(e => new ArchiveEntryWrite(e.FullName, e.Length))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static string XmlText(ZipArchiveEntry entry, int maxChars)
    {
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
        });

        var builder = new StringBuilder();
        while (reader.Read() && builder.Length < maxChars)
        {
            if (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.CDATA)
            {
                var value = reader.Value.Trim();
                if (value.Length > 0)
                {
                    builder.AppendLine(value);
                }
            }
        }

        return builder.ToString();
    }

    public static string PdfPageHint(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bytes = new byte[Math.Min(stream.Length, 512_000)];
            _ = stream.Read(bytes, 0, bytes.Length);
            var text = Encoding.Latin1.GetString(bytes);
            var pages = CountOccurrences(text, "/Type /Page") - CountOccurrences(text, "/Type /Pages");
            return pages > 0 ? $"{pages:N0} pages detected" : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    public static string WithLineNumbers(string text, bool alwaysNumber)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var take = Math.Min(lines.Length, 500);
        if (!alwaysNumber && take < 8)
        {
            return string.Join(Environment.NewLine, lines.Take(take));
        }

        var width = take.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        var builder = new StringBuilder();
        for (var i = 0; i < take; i++)
        {
            builder.Append((i + 1).ToString().PadLeft(width)).Append("  ").AppendLine(lines[i]);
        }

        if (lines.Length > take)
        {
            builder.AppendLine("…");
        }

        return builder.ToString().TrimEnd();
    }

    public static PreviewDocument Metadata(SearchResult result, IndexedFile? indexed, string kind, string text) =>
        new()
        {
            Kind = kind,
            Summary = LocalSummary(result, indexed),
            Text = string.IsNullOrWhiteSpace(text) ? MetadataText(result, indexed) : text,
        };

    public static string MetadataText(SearchResult result, IndexedFile? indexed)
    {
        var builder = new StringBuilder();
        Add("Title", result.Title);
        Add("Source", result.SourceName);
        Add("Kind", result.Kind.ToString());
        Add("Location", result.Location);
        Add("Size", result.SizeBytes is { } size ? Bytes(size) : null);
        Add("Modified", result.ModifiedUtc?.LocalDateTime.ToString("g"));
        Add("Availability", result.Availability.ToString());
        foreach (var (key, value) in result.Metadata.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            Add(key, value);
        }

        if (indexed is not null)
        {
            Add("Indexed state", indexed.State.ToString());
            Add("Indexed", indexed.IndexedUtc.LocalDateTime.ToString("g"));
        }

        return builder.ToString().TrimEnd();

        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                builder.Append(label).Append(": ").AppendLine(value);
            }
        }
    }

    public static string LocalSummary(SearchResult result, IndexedFile? indexed)
    {
        var parts = new List<string>();
        if (result.Extension is { Length: > 0 } ext)
        {
            parts.Add(ext.ToUpperInvariant());
        }

        if (result.SizeBytes is { } size)
        {
            parts.Add(Bytes(size));
        }

        if (indexed?.State is { } state)
        {
            parts.Add(state.ToString());
        }

        return parts.Count == 0 ? result.SourceName : string.Join(" · ", parts);
    }

    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
