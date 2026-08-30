namespace Nexus.Intelligence.Speech;

using System.Buffers.Binary;

/// <summary>
/// Minimal RIFF/WAVE decoder that produces the 16 kHz mono float samples Whisper expects.
///
/// This exists so the most common transcription input - an uncompressed WAV file - can be
/// transcribed without FFmpeg. Anything else (MP3, MP4, MKV, FLAC...) still needs the
/// FFmpeg toolchain, and the caller reports that plainly rather than failing silently.
/// </summary>
public static class WaveAudioReader
{
    /// <summary>Sample rate the Whisper GGML models are trained on.</summary>
    public const int WhisperSampleRate = 16_000;

    private const int FormatPcm = 1;
    private const int FormatIeeeFloat = 3;
    private const int FormatExtensible = 0xFFFE;

    /// <summary>Largest WAV NEXUS will decode in memory, guarding against absurd input.</summary>
    public const long MaximumBytes = 512L * 1024 * 1024;

    /// <summary>True when the extension is one this reader can attempt.</summary>
    public static bool CanRead(string path) =>
        Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(path).Equals(".wave", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Decodes a WAV file to mono 16 kHz float samples in [-1,1].
    /// </summary>
    /// <exception cref="InvalidDataException">The file is not a WAV NEXUS can decode.</exception>
    public static float[] ReadMono16k(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new FileNotFoundException("Audio file not found.", path);
        }

        if (info.Length > MaximumBytes)
        {
            throw new InvalidDataException(
                $"WAV file is {info.Length:N0} bytes, above the {MaximumBytes:N0} byte decode limit.");
        }

        var bytes = File.ReadAllBytes(path);
        return Decode(bytes);
    }

    /// <summary>Decodes an in-memory WAV image to mono 16 kHz float samples.</summary>
    public static float[] Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 44
            || !bytes[..4].SequenceEqual("RIFF"u8)
            || !bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("Not a RIFF/WAVE file.");
        }

        var offset = 12;
        var format = 0;
        var channels = 0;
        var sampleRate = 0;
        var bitsPerSample = 0;
        ReadOnlySpan<byte> data = default;
        var haveFormat = false;

        while (offset + 8 <= bytes.Length)
        {
            var chunkId = bytes.Slice(offset, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 4, 4));
            var bodyStart = offset + 8;

            // A truncated final chunk is clamped rather than rejected: a recording that was
            // cut short is still worth transcribing.
            var available = (uint)Math.Max(0, bytes.Length - bodyStart);
            var bodySize = (int)Math.Min(chunkSize, available);

            if (chunkId.SequenceEqual("fmt "u8) && bodySize >= 16)
            {
                var body = bytes.Slice(bodyStart, bodySize);
                format = BinaryPrimitives.ReadUInt16LittleEndian(body);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);

                if (format == FormatExtensible && bodySize >= 40)
                {
                    // WAVE_FORMAT_EXTENSIBLE stores the real format in the sub-format GUID's
                    // first two bytes.
                    format = BinaryPrimitives.ReadUInt16LittleEndian(body[24..]);
                }

                haveFormat = true;
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                data = bytes.Slice(bodyStart, bodySize);
            }

            offset = bodyStart + bodySize + (bodySize % 2);
        }

        if (!haveFormat || data.IsEmpty)
        {
            throw new InvalidDataException("WAV file is missing a format or data chunk.");
        }

        if (format is not (FormatPcm or FormatIeeeFloat))
        {
            throw new InvalidDataException($"WAV format tag {format} is compressed and needs FFmpeg.");
        }

        if (channels is < 1 or > 32 || sampleRate is < 1000 or > 384_000)
        {
            throw new InvalidDataException("WAV header declares an unusable channel count or sample rate.");
        }

        var mono = ToMono(data, format, channels, bitsPerSample);
        return sampleRate == WhisperSampleRate ? mono : Resample(mono, sampleRate, WhisperSampleRate);
    }

    private static float[] ToMono(ReadOnlySpan<byte> data, int format, int channels, int bitsPerSample)
    {
        var bytesPerSample = bitsPerSample / 8;
        if (bytesPerSample <= 0)
        {
            throw new InvalidDataException("WAV header declares zero bits per sample.");
        }

        var frameBytes = bytesPerSample * channels;
        var frames = data.Length / frameBytes;
        var mono = new float[frames];

        for (var frame = 0; frame < frames; frame++)
        {
            double sum = 0;
            var frameStart = frame * frameBytes;

            for (var channel = 0; channel < channels; channel++)
            {
                var sample = data.Slice(frameStart + (channel * bytesPerSample), bytesPerSample);
                sum += ReadSample(sample, format, bitsPerSample);
            }

            mono[frame] = (float)Math.Clamp(sum / channels, -1.0, 1.0);
        }

        return mono;
    }

    private static double ReadSample(ReadOnlySpan<byte> sample, int format, int bitsPerSample)
    {
        if (format == FormatIeeeFloat)
        {
            return bitsPerSample switch
            {
                32 => BinaryPrimitives.ReadSingleLittleEndian(sample),
                64 => BinaryPrimitives.ReadDoubleLittleEndian(sample),
                _ => throw new InvalidDataException($"Unsupported float WAV sample width {bitsPerSample}."),
            };
        }

        return bitsPerSample switch
        {
            // 8-bit PCM is unsigned and centred on 128.
            8 => (sample[0] - 128) / 128.0,
            16 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768.0,
            24 => ((sample[0] | (sample[1] << 8) | ((sbyte)sample[2] << 16))) / 8388608.0,
            32 => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648.0,
            _ => throw new InvalidDataException($"Unsupported PCM WAV sample width {bitsPerSample}."),
        };
    }

    /// <summary>Linear resample. Adequate for speech recognition input.</summary>
    private static float[] Resample(float[] source, int sourceRate, int targetRate)
    {
        if (source.Length == 0)
        {
            return source;
        }

        var ratio = (double)targetRate / sourceRate;
        var length = Math.Max(1, (int)(source.Length * ratio));
        var result = new float[length];

        for (var i = 0; i < length; i++)
        {
            var position = i / ratio;
            var index = (int)position;
            var fraction = position - index;

            var left = source[Math.Min(index, source.Length - 1)];
            var right = source[Math.Min(index + 1, source.Length - 1)];
            result[i] = (float)(left + ((right - left) * fraction));
        }

        return result;
    }
}
