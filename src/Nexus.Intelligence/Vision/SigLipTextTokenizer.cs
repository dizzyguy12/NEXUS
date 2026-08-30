namespace Nexus.Intelligence.Vision;

using System.Text;
using System.Text.Json;

/// <summary>SigLIP BPE tokenizer matching the local Hugging Face tokenizer export.</summary>
internal sealed class SigLipTextTokenizer
{
    private const int PadTokenId = 0;
    private const int EosTokenId = 1;
    private const int UnknownTokenId = 3;
    private const int SequenceLength = 64;

    private readonly Dictionary<string, int> _vocabulary;
    private readonly Dictionary<TokenPair, int> _mergeRanks;

    private SigLipTextTokenizer(
        Dictionary<string, int> vocabulary,
        Dictionary<TokenPair, int> mergeRanks)
    {
        _vocabulary = vocabulary;
        _mergeRanks = mergeRanks;
    }

    /// <summary>Loads the exact tokenizer JSON shipped with the local SigLIP model.</summary>
    public static SigLipTextTokenizer Load(string tokenizerJsonPath)
    {
        using var stream = File.OpenRead(tokenizerJsonPath);
        using var document = JsonDocument.Parse(stream);
        var model = document.RootElement.GetProperty("model");

        if (!string.Equals(model.GetProperty("type").GetString(), "BPE", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("SigLIP tokenizer model is not BPE.");
        }

        var vocabulary = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in model.GetProperty("vocab").EnumerateObject())
        {
            vocabulary[item.Name] = item.Value.GetInt32();
        }

        var merges = new Dictionary<TokenPair, int>();
        var rank = 0;
        foreach (var item in model.GetProperty("merges").EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 2)
            {
                var left = item[0].GetString() ?? string.Empty;
                var right = item[1].GetString() ?? string.Empty;
                merges.TryAdd(new TokenPair(left, right), rank++);
                continue;
            }

            if (item.ValueKind == JsonValueKind.String)
            {
                var parts = (item.GetString() ?? string.Empty).Split(' ', 2);
                if (parts.Length == 2)
                {
                    merges.TryAdd(new TokenPair(parts[0], parts[1]), rank++);
                    continue;
                }
            }

            throw new InvalidOperationException("SigLIP tokenizer contains an unsupported merge entry.");
        }

        var tokenizer = new SigLipTextTokenizer(vocabulary, merges);
        tokenizer.ValidateReferenceTokens();
        return tokenizer;
    }

    /// <summary>Returns fixed-length SigLIP input ids: text, eos, right padding.</summary>
    public long[] EncodeFixed(string text)
    {
        var ids = EncodeIds(text ?? string.Empty);
        var encoded = new long[SequenceLength];
        var write = 0;
        foreach (var id in ids.Take(SequenceLength - 1))
        {
            encoded[write++] = id;
        }

        encoded[write++] = EosTokenId;
        while (write < encoded.Length)
        {
            encoded[write++] = PadTokenId;
        }

        return encoded;
    }

    private IReadOnlyList<int> EncodeIds(string text)
    {
        var normalized = text.Replace(" ", "\u2581", StringComparison.Ordinal);
        var tokens = InitialTokens(normalized);
        if (tokens.Count == 0)
        {
            return [];
        }

        ApplyMerges(tokens);
        var ids = new List<int>(tokens.Count);
        foreach (var token in tokens)
        {
            ids.Add(_vocabulary.TryGetValue(token, out var id) ? id : UnknownTokenId);
        }

        return ids;
    }

    private List<string> InitialTokens(string text)
    {
        var tokens = new List<string>();
        foreach (var rune in text.EnumerateRunes())
        {
            var value = rune.ToString();
            if (_vocabulary.ContainsKey(value))
            {
                tokens.Add(value);
                continue;
            }

            foreach (var b in Encoding.UTF8.GetBytes(value))
            {
                var fallback = "<0x" + b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture) + ">";
                tokens.Add(_vocabulary.ContainsKey(fallback) ? fallback : "<unk>");
            }
        }

        return tokens;
    }

    private void ApplyMerges(List<string> tokens)
    {
        while (tokens.Count > 1)
        {
            var bestRank = int.MaxValue;
            TokenPair? bestPair = null;

            for (var i = 0; i < tokens.Count - 1; i++)
            {
                var pair = new TokenPair(tokens[i], tokens[i + 1]);
                if (_mergeRanks.TryGetValue(pair, out var rank) && rank < bestRank)
                {
                    bestRank = rank;
                    bestPair = pair;
                }
            }

            if (bestPair is not { } merge)
            {
                return;
            }

            for (var i = 0; i < tokens.Count - 1;)
            {
                if (tokens[i] == merge.Left && tokens[i + 1] == merge.Right)
                {
                    tokens[i] = merge.Left + merge.Right;
                    tokens.RemoveAt(i + 1);
                    continue;
                }

                i++;
            }
        }
    }

    private void ValidateReferenceTokens()
    {
        var redCar = EncodeFixed("red sports car");
        if (redCar[0] != 854 || redCar[1] != 9028 || redCar[2] != 1226 || redCar[3] != EosTokenId)
        {
            throw new InvalidOperationException(
                "SigLIP tokenizer validation failed for 'red sports car'. The tokenizer JSON does not match google/siglip2-base-patch16-224.");
        }

        var spaced = EncodeFixed("hello  world");
        if (spaced[0] != 17534 || spaced[1] != 139 || spaced[2] != 9097 || spaced[3] != EosTokenId)
        {
            throw new InvalidOperationException(
                "SigLIP tokenizer validation failed for repeated spaces. The tokenizer normalizer is not equivalent to the local Hugging Face tokenizer.");
        }
    }

    private readonly record struct TokenPair(string Left, string Right);
}
