namespace Nexus.Intelligence.Indexing;

using System.Text;
using Nexus.Core.Model;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Runtime;

/// <summary>Builds bounded semantic chunks from extracted local text.</summary>
public sealed class SemanticChunker
{
    private const int CodeWindowLines = 80;
    private const int CodeOverlapLines = 12;
    private const int TextWindowChars = 1800;
    private const int TextOverlapChars = 240;

    /// <summary>Chunks one candidate into model-ready text regions.</summary>
    public IReadOnlyList<SemanticChunk> Chunk(SemanticTextCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return candidate.File.Kind == ResultKind.Code
            ? ChunkCode(candidate)
            : ChunkText(candidate);
    }

    private static IReadOnlyList<SemanticChunk> ChunkCode(SemanticTextCandidate candidate)
    {
        var lines = SplitLines(candidate.Text);
        if (lines.Count == 0)
        {
            return [];
        }

        var chunks = new List<SemanticChunk>();
        var start = 0;
        var chunkId = 0;
        while (start < lines.Count)
        {
            var end = Math.Min(lines.Count, start + CodeWindowLines);
            var text = JoinUsefulLines(lines, start, end);
            if (text.Length >= 32)
            {
                chunks.Add(CreateChunk(
                    candidate,
                    chunkId++,
                    BuildHeader(candidate) + Environment.NewLine + text,
                    start + 1,
                    end));
            }

            if (end == lines.Count)
            {
                break;
            }

            start = Math.Max(end - CodeOverlapLines, start + 1);
        }

        return chunks;
    }

    private static IReadOnlyList<SemanticChunk> ChunkText(SemanticTextCandidate candidate)
    {
        var text = NormalizeWhitespace(candidate.Text);
        if (text.Length == 0)
        {
            return [];
        }

        var chunks = new List<SemanticChunk>();
        var start = 0;
        var chunkId = 0;
        while (start < text.Length)
        {
            var end = Math.Min(text.Length, start + TextWindowChars);
            if (end < text.Length)
            {
                var paragraph = text.LastIndexOf("\n\n", end - 1, Math.Max(1, end - start), StringComparison.Ordinal);
                if (paragraph > start + 400)
                {
                    end = paragraph;
                }
                else
                {
                    var sentence = text.LastIndexOf(". ", end - 1, Math.Max(1, end - start), StringComparison.Ordinal);
                    if (sentence > start + 400)
                    {
                        end = sentence + 1;
                    }
                }
            }

            var chunkText = text[start..end].Trim();
            if (chunkText.Length >= 48)
            {
                chunks.Add(CreateChunk(
                    candidate,
                    chunkId++,
                    BuildHeader(candidate) + Environment.NewLine + chunkText,
                    null,
                    null));
            }

            if (end >= text.Length)
            {
                break;
            }

            start = Math.Max(end - TextOverlapChars, start + 1);
        }

        return chunks;
    }

    private static SemanticChunk CreateChunk(
        SemanticTextCandidate candidate,
        int chunkId,
        string text,
        int? startLine,
        int? endLine)
    {
        var file = candidate.File;
        return new SemanticChunk(
            "file",
            file.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            file.Id,
            file.Path,
            file.Name,
            file.Kind,
            file.Extension,
            file.ProjectId,
            candidate.ProjectName,
            file.ModifiedUtc.ToUnixTimeMilliseconds(),
            file.SizeBytes,
            candidate.ContentType,
            chunkId,
            text,
            startLine,
            endLine,
            Page: null,
            TimestampStartMs: null,
            TimestampEndMs: null,
            candidate.SourceFingerprint,
            IntelligenceDefaults.TextExtractionVersion);
    }

    private static string BuildHeader(SemanticTextCandidate candidate)
    {
        var file = candidate.File;
        var builder = new StringBuilder();
        builder.Append("Title: ").Append(file.Name).AppendLine();
        builder.Append("Path: ").Append(file.Path).AppendLine();
        builder.Append("Type: ").Append(candidate.ContentType);
        if (!string.IsNullOrWhiteSpace(candidate.ProjectName))
        {
            builder.AppendLine().Append("Project: ").Append(candidate.ProjectName);
        }

        return builder.ToString();
    }

    private static IReadOnlyList<string> SplitLines(string text) =>
        [.. text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')];

    private static string JoinUsefulLines(IReadOnlyList<string> lines, int start, int end)
    {
        var builder = new StringBuilder();
        for (var i = start; i < end; i++)
        {
            var line = lines[i];
            if (line.Length > 1000)
            {
                line = line[..1000];
            }

            builder.AppendLine(line);
        }

        return builder.ToString().Trim();
    }

    private static string NormalizeWhitespace(string value)
    {
        var builder = new StringBuilder(value.Length);
        var blankLines = 0;
        var previousWasSpace = false;
        foreach (var ch in value)
        {
            if (ch == '\r')
            {
                continue;
            }

            if (ch == '\n')
            {
                if (blankLines < 2)
                {
                    builder.Append('\n');
                }

                blankLines++;
                previousWasSpace = false;
                continue;
            }

            blankLines = 0;
            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasSpace)
                {
                    builder.Append(' ');
                    previousWasSpace = true;
                }

                continue;
            }

            builder.Append(ch);
            previousWasSpace = false;
        }

        return builder.ToString().Trim();
    }
}
