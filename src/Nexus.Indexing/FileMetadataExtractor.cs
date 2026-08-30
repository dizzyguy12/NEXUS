namespace Nexus.Indexing;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Nexus.Core.Media;
using Nexus.Core.Model;
using Nexus.Storage;

/// <summary>Reads local, deterministic file metadata for filtering and ranking hints.</summary>
public static class FileMetadataExtractor
{
    /// <summary>Reads cheap metadata that does not require launching a helper process.</summary>
    public static IReadOnlyList<IndexMetadataWrite> ReadBasic(string path, string extension, ResultKind kind)
    {
        var metadata = new List<IndexMetadataWrite>();

        if (FileMetadataMap.LanguageForExtension(extension) is { Length: > 0 } language)
        {
            metadata.Add(Text(FileMetadataKeys.Language, language));
        }

        if (FileKindMap.NormalizeExtension(extension) is "srt" or "vtt")
        {
            metadata.Add(Text(FileMetadataKeys.Subtitle, "true"));
        }

        if (kind == ResultKind.Image && TryReadImageDimensions(path, extension, out var width, out var height))
        {
            metadata.Add(Number(FileMetadataKeys.Width, width));
            metadata.Add(Number(FileMetadataKeys.Height, height));
        }

        return metadata;
    }

    /// <summary>Reads media metadata with ffprobe when it is installed locally.</summary>
    public static async Task<IReadOnlyList<IndexMetadataWrite>> ReadMediaAsync(
        string path, ResultKind kind, CancellationToken cancellationToken)
    {
        if (kind is not (ResultKind.Video or ResultKind.Audio)
            || MediaToolchain.Ffprobe.Path is not { Length: > 0 } ffprobe)
        {
            return [];
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffprobe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };

        process.StartInfo.ArgumentList.Add("-v");
        process.StartInfo.ArgumentList.Add("error");
        process.StartInfo.ArgumentList.Add("-print_format");
        process.StartInfo.ArgumentList.Add("json");
        process.StartInfo.ArgumentList.Add("-show_entries");
        process.StartInfo.ArgumentList.Add("format=duration,bit_rate:format_tags=artist,title:stream=codec_type,codec_name,width,height,r_frame_rate,avg_frame_rate");
        process.StartInfo.ArgumentList.Add(path);

        try
        {
            if (!process.Start())
            {
                return [];
            }

            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var waitForExit = process.WaitForExitAsync(cancellationToken);
            var timeout = Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            if (await Task.WhenAny(waitForExit, timeout) != waitForExit)
            {
                TryKill(process);
                return [];
            }

            await waitForExit;
            var output = await outputTask;
            _ = await errorTask;

            return process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output)
                ? ParseFfprobe(output)
                : [];
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException or JsonException)
        {
            TryKill(process);
            return [];
        }
    }

    /// <summary>Converts metadata into searchable text appended to the FTS content column.</summary>
    public static string ToSearchableText(IReadOnlyList<IndexMetadataWrite> metadata)
    {
        if (metadata.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        foreach (var item in metadata)
        {
            if (item.TextValue is { Length: > 0 } text)
            {
                parts.Add(item.Key + " " + text);
            }

            if (item.NumberValue is { } number)
            {
                parts.Add(item.Key + " " + number.ToString("0.###", CultureInfo.InvariantCulture));
            }
        }

        return string.Join('\n', parts);
    }

    private static IReadOnlyList<IndexMetadataWrite> ParseFfprobe(string json)
    {
        using var document = JsonDocument.Parse(json);
        var metadata = new List<IndexMetadataWrite>();

        if (document.RootElement.TryGetProperty("format", out var format))
        {
            if (TryGetDouble(format, "duration", out var duration) && duration > 0)
            {
                metadata.Add(Number(FileMetadataKeys.DurationSeconds, duration));
            }

            if (format.TryGetProperty("tags", out var tags)
                && TryGetString(tags, "artist") is { Length: > 0 } artist)
            {
                metadata.Add(Text(FileMetadataKeys.Artist, artist));
            }
        }

        if (document.RootElement.TryGetProperty("streams", out var streams)
            && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var stream in streams.EnumerateArray())
            {
                var type = TryGetString(stream, "codec_type");
                var codec = TryGetString(stream, "codec_name");
                if (!string.IsNullOrWhiteSpace(codec))
                {
                    metadata.Add(Text(FileMetadataKeys.Codec, codec));
                }

                if (type == "video")
                {
                    if (TryGetLong(stream, "width", out var width) && width > 0)
                    {
                        metadata.Add(Number(FileMetadataKeys.Width, width));
                    }

                    if (TryGetLong(stream, "height", out var height) && height > 0)
                    {
                        metadata.Add(Number(FileMetadataKeys.Height, height));
                    }

                    var fps = ParseRate(TryGetString(stream, "avg_frame_rate"))
                        ?? ParseRate(TryGetString(stream, "r_frame_rate"));
                    if (fps is > 0)
                    {
                        metadata.Add(Number(FileMetadataKeys.FrameRate, fps.Value));
                    }
                }
            }
        }

        return Deduplicate(metadata);
    }

    private static IReadOnlyList<IndexMetadataWrite> Deduplicate(List<IndexMetadataWrite> metadata) =>
        [.. metadata
            .Where(m => !string.IsNullOrWhiteSpace(m.Key))
            .DistinctBy(m => (m.Key.ToLowerInvariant(), m.TextValue?.ToLowerInvariant(), m.NumberValue))];

    private static bool TryReadImageDimensions(string path, string extension, out int width, out int height)
    {
        width = 0;
        height = 0;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[32];
            var read = stream.Read(header);
            if (read < 10)
            {
                return false;
            }

            return FileKindMap.NormalizeExtension(extension) switch
            {
                "png" when read >= 24 && HasPngSignature(header) =>
                    ReadPng(header, out width, out height),
                "gif" when read >= 10 =>
                    ReadLittleEndian16(header[6..8], header[8..10], out width, out height),
                "bmp" when read >= 26 && header[0] == (byte)'B' && header[1] == (byte)'M' =>
                    ReadBmp(header, out width, out height),
                "jpg" or "jpeg" => ReadJpeg(stream, header[..read], out width, out height),
                _ => false,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool ReadPng(ReadOnlySpan<byte> header, out int width, out int height)
    {
        width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
        height = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
        return width > 0 && height > 0;
    }

    private static bool HasPngSignature(ReadOnlySpan<byte> header) =>
        header[0] == 137
        && header[1] == 80
        && header[2] == 78
        && header[3] == 71
        && header[4] == 13
        && header[5] == 10
        && header[6] == 26
        && header[7] == 10;

    private static bool ReadLittleEndian16(ReadOnlySpan<byte> w, ReadOnlySpan<byte> h, out int width, out int height)
    {
        width = BinaryPrimitives.ReadUInt16LittleEndian(w);
        height = BinaryPrimitives.ReadUInt16LittleEndian(h);
        return width > 0 && height > 0;
    }

    private static bool ReadBmp(ReadOnlySpan<byte> header, out int width, out int height)
    {
        width = BinaryPrimitives.ReadInt32LittleEndian(header[18..22]);
        height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(header[22..26]));
        return width > 0 && height > 0;
    }

    private static bool ReadJpeg(Stream stream, ReadOnlySpan<byte> firstBytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (firstBytes.Length < 2 || firstBytes[0] != 0xFF || firstBytes[1] != 0xD8)
        {
            return false;
        }

        stream.Position = 2;
        Span<byte> sizeBytes = stackalloc byte[2];
        while (stream.Position < stream.Length - 1)
        {
            if (stream.ReadByte() != 0xFF)
            {
                continue;
            }

            int marker;
            do
            {
                marker = stream.ReadByte();
            }
            while (marker == 0xFF);

            if (marker < 0)
            {
                return false;
            }

            if (stream.Read(sizeBytes) != 2)
            {
                return false;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(sizeBytes);
            if (segmentLength < 2)
            {
                return false;
            }

            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                Span<byte> frame = stackalloc byte[5];
                if (stream.Read(frame) != 5)
                {
                    return false;
                }

                height = BinaryPrimitives.ReadUInt16BigEndian(frame[1..3]);
                width = BinaryPrimitives.ReadUInt16BigEndian(frame[3..5]);
                return width > 0 && height > 0;
            }

            stream.Position += segmentLength - 2;
        }

        return false;
    }

    private static double? ParseRate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "0/0")
        {
            return null;
        }

        var slash = value.IndexOf('/', StringComparison.Ordinal);
        if (slash > 0)
        {
            return double.TryParse(value[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator)
                && double.TryParse(value[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator)
                && denominator > 0
                    ? numerator / denominator
                    : null;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) ? rate : null;
    }

    private static bool TryGetDouble(JsonElement element, string property, out double value)
    {
        value = 0;
        if (!element.TryGetProperty(property, out var child))
        {
            return false;
        }

        return child.ValueKind switch
        {
            JsonValueKind.Number => child.TryGetDouble(out value),
            JsonValueKind.String => double.TryParse(child.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }

    private static bool TryGetLong(JsonElement element, string property, out long value)
    {
        value = 0;
        if (!element.TryGetProperty(property, out var child))
        {
            return false;
        }

        return child.ValueKind switch
        {
            JsonValueKind.Number => child.TryGetInt64(out value),
            JsonValueKind.String => long.TryParse(child.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }

    private static string? TryGetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var child) && child.ValueKind == JsonValueKind.String
            ? child.GetString()
            : null;

    private static IndexMetadataWrite Text(string key, string value) =>
        new(key, value.Trim(), null);

    private static IndexMetadataWrite Number(string key, double value) =>
        new(key, null, value);

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }
}
