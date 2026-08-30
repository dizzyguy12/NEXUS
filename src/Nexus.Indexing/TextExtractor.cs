namespace Nexus.Indexing;

using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Storage;
using SharpCompress.Archives;
using SharpCompress.Readers;

/// <summary>Outcome of attempting to read text out of a file.</summary>
/// <param name="Text">Extracted text, truncated to the configured limit. Null when none was obtained.</param>
/// <param name="Succeeded">True when extraction ran to completion, even if the file held no text.</param>
/// <param name="ArchiveEntries">Member names when the file was an indexable archive.</param>
public sealed record ExtractionResult(string? Text, bool Succeeded, IReadOnlyList<ArchiveEntryWrite>? ArchiveEntries = null)
{
    /// <summary>The result used when a format is not supported or extraction was skipped.</summary>
    public static ExtractionResult None { get; } = new(null, Succeeded: false);
}

/// <summary>
/// Pulls searchable text out of files. Every reader is defensive: a malformed document,
/// an unexpected encoding or a truncated archive produces <see cref="ExtractionResult.None"/>
/// and the file remains searchable by name and metadata. One bad file never fails a scan.
/// </summary>
public sealed class TextExtractor
{
    private readonly ILogger<TextExtractor> _logger;

    /// <summary>Creates an extractor.</summary>
    public TextExtractor(ILogger<TextExtractor> logger) => _logger = logger;

    /// <summary>Maximum characters retained for any single file.</summary>
    public int MaxCharacters { get; set; } = 120_000;

    /// <summary>Files larger than this are indexed by metadata only.</summary>
    public long MaxFileSizeBytes { get; set; } = 24L * 1024 * 1024;

    /// <summary>Maximum archive members recorded per archive.</summary>
    public int MaxArchiveEntries { get; set; } = 5_000;

    /// <summary>
    /// Extracts text and, for archives, member names. <paramref name="indexArchives"/> and
    /// <paramref name="indexContent"/> reflect the user's settings for this location.
    /// </summary>
    public async Task<ExtractionResult> ExtractAsync(
        string path,
        string extension,
        long sizeBytes,
        bool indexContent,
        bool indexArchives,
        CancellationToken cancellationToken)
    {
        try
        {
            if (indexArchives && FileKindMap.IsIndexableArchive(extension))
            {
                var archive = ReadArchiveEntries(path, cancellationToken);

                // Office and EPUB files are zip containers: read their member list and
                // their text in one pass rather than opening the file twice.
                if (indexContent && FileKindMap.IsParsedText(extension) && sizeBytes <= MaxFileSizeBytes)
                {
                    var text = await ExtractParsedAsync(path, extension, cancellationToken);
                    return new ExtractionResult(text, Succeeded: true, archive);
                }

                return new ExtractionResult(null, Succeeded: true, archive);
            }

            if (!indexContent || sizeBytes > MaxFileSizeBytes)
            {
                return ExtractionResult.None;
            }

            if (FileKindMap.IsPlainText(extension))
            {
                var text = await ExtractPlainTextAsync(path, cancellationToken);
                return new ExtractionResult(text, Succeeded: text is not null);
            }

            if (FileKindMap.IsParsedText(extension))
            {
                var text = await ExtractParsedAsync(path, extension, cancellationToken);
                return new ExtractionResult(text, Succeeded: text is not null);
            }

            return ExtractionResult.None;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Deliberately broad: extraction touches third-party parsers and arbitrary
            // user files. The only correct response is to fall back to metadata search.
            _logger.LogDebug(ex, "Content extraction failed for {Path}; indexing metadata only.", path);
            return ExtractionResult.None;
        }
    }

    /// <summary>Reads a plain-text file, stopping at the character limit.</summary>
    private async Task<string?> ExtractPlainTextAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32 * 1024, useAsync: true);

        if (await LooksBinaryAsync(stream, cancellationToken))
        {
            return null;
        }

        stream.Position = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var buffer = new char[8192];
        var builder = new StringBuilder(Math.Min(MaxCharacters, 64 * 1024));

        while (builder.Length < MaxCharacters)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                break;
            }

            var take = Math.Min(read, MaxCharacters - builder.Length);
            builder.Append(buffer, 0, take);
        }

        var text = builder.ToString();
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// Heuristic binary check: a NUL byte in the first block means the file is not text,
    /// whatever its extension claims. This keeps binary blobs out of the text index.
    /// </summary>
    private static async Task<bool> LooksBinaryAsync(Stream stream, CancellationToken cancellationToken)
    {
        var probe = new byte[Math.Min(8192, (int)Math.Min(stream.Length, 8192))];
        if (probe.Length == 0)
        {
            return false;
        }

        var read = await stream.ReadAsync(probe.AsMemory(), cancellationToken);
        for (var i = 0; i < read; i++)
        {
            if (probe[i] == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Dispatches to the right container parser.</summary>
    private async Task<string?> ExtractParsedAsync(string path, string extension, CancellationToken cancellationToken)
    {
        var ext = FileKindMap.NormalizeExtension(extension);
        return ext switch
        {
            "pdf" => ExtractPdf(path, cancellationToken),
            "docx" => ExtractOpenXml(path, ["word/document.xml"], cancellationToken),
            "pptx" => ExtractOpenXml(path, ["ppt/slides/slide"], cancellationToken),
            "xlsx" => ExtractOpenXml(path, ["xl/sharedStrings.xml", "xl/worksheets/sheet"], cancellationToken),
            "odt" or "ods" or "odp" => ExtractOpenXml(path, ["content.xml"], cancellationToken),
            "epub" => ExtractOpenXml(path, [".xhtml", ".html", ".htm"], cancellationToken),
            _ => await Task.FromResult<string?>(null),
        };
    }

    /// <summary>Extracts text from a PDF, page by page, stopping at the character limit.</summary>
    private string? ExtractPdf(string path, CancellationToken cancellationToken)
    {
        using var document = UglyToad.PdfPig.PdfDocument.Open(path, new UglyToad.PdfPig.ParsingOptions
        {
            UseLenientParsing = true,
            SkipMissingFonts = true,
        });

        var builder = new StringBuilder();
        foreach (var page in document.GetPages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (builder.Length >= MaxCharacters)
            {
                break;
            }

            var text = page.Text;
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            builder.Append(text.Length > MaxCharacters - builder.Length
                ? text.AsSpan(0, MaxCharacters - builder.Length)
                : text.AsSpan());
            builder.Append('\n');
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    /// <summary>
    /// Extracts text from any zip-based document format by concatenating the XML parts
    /// whose names match <paramref name="partPrefixes"/> and stripping markup. This covers
    /// OOXML, OpenDocument and EPUB without a per-format dependency.
    /// </summary>
    private string? ExtractOpenXml(string path, string[] partPrefixes, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(path);
        var builder = new StringBuilder();

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (builder.Length >= MaxCharacters)
            {
                break;
            }

            var matches = partPrefixes.Any(prefix => prefix.StartsWith('.')
                ? entry.FullName.EndsWith(prefix, StringComparison.OrdinalIgnoreCase)
                : entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

            if (!matches)
            {
                continue;
            }

            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            StripMarkup(reader.ReadToEnd(), builder, MaxCharacters);
        }

        var text = builder.ToString().Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// Removes XML/HTML tags and collapses whitespace, appending into
    /// <paramref name="builder"/> up to <paramref name="limit"/> characters. Written as a
    /// single pass rather than a regex so that a pathological document cannot cause
    /// catastrophic backtracking.
    /// </summary>
    internal static void StripMarkup(string markup, StringBuilder builder, int limit)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (string.IsNullOrEmpty(markup))
        {
            return;
        }

        var insideTag = false;
        var lastWasSpace = builder.Length == 0 || builder[^1] == ' ';

        foreach (var ch in markup)
        {
            if (builder.Length >= limit)
            {
                return;
            }

            switch (ch)
            {
                case '<':
                    insideTag = true;
                    // A tag boundary is a word boundary: "a</w:t><w:t>b" must not become "ab".
                    if (!lastWasSpace)
                    {
                        builder.Append(' ');
                        lastWasSpace = true;
                    }

                    continue;

                case '>':
                    insideTag = false;
                    continue;
            }

            if (insideTag)
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace)
                {
                    builder.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            builder.Append(ch);
            lastWasSpace = false;
        }
    }

    /// <summary>
    /// Lists an archive's members without extracting anything to disk. Entry count is
    /// capped so that a zip bomb's directory cannot exhaust memory.
    /// </summary>
    private IReadOnlyList<ArchiveEntryWrite>? ReadArchiveEntries(string path, CancellationToken cancellationToken)
    {
        try
        {
            using var archive = ArchiveFactory.OpenArchive(path, new ReaderOptions());
            var entries = new List<ArchiveEntryWrite>(Math.Min(archive.Entries.Count(), MaxArchiveEntries));

            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entries.Count >= MaxArchiveEntries)
                {
                    break;
                }

                // Directory markers carry no searchable name of their own.
                if (entry.IsDirectory || entry.Key is not { Length: > 0 } key)
                {
                    continue;
                }

                var safeName = NormalizeArchiveEntryName(key);
                if (safeName is null)
                {
                    continue;
                }

                entries.Add(new ArchiveEntryWrite(safeName, entry.Size));
            }

            return entries;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Corrupt, encrypted or non-zip archive: the file is still indexed by name.
            _logger.LogDebug(ex, "Could not read archive members from {Path}.", path);
            return null;
        }
    }

    private static string? NormalizeArchiveEntryName(string name)
    {
        var normalized = name.Replace('\\', '/').Trim('/');
        if (normalized.Length == 0 || normalized.Length > 2048)
        {
            return null;
        }

        if (Path.IsPathRooted(normalized) || normalized.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        foreach (var segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".."
                || segment.Contains(':', StringComparison.Ordinal)
                || segment.Length == 0)
            {
                return null;
            }
        }

        return normalized;
    }
}
