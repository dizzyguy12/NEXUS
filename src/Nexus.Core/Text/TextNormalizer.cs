namespace Nexus.Core.Text;

using System.Globalization;
using System.Text;

/// <summary>
/// Deterministic text normalization shared by the indexer and the query pipeline. Both
/// sides must fold text identically or a stored token could never match a typed one.
/// There is no language model here: everything is table-driven and reproducible.
/// </summary>
public static class TextNormalizer
{
    private static readonly char[] SplitChars =
    [
        ' ', '\t', '\n', '\r', '.', ',', ';', ':', '!', '?', '"', '\'', '`',
        '(', ')', '[', ']', '{', '}', '<', '>', '/', '\\', '|', '-', '_',
        '+', '=', '*', '&', '^', '%', '$', '#', '@', '~',
    ];

    /// <summary>
    /// Folds a string to its comparable form: lower case, diacritics stripped, whitespace
    /// collapsed. <c>"Spider-Man Animación"</c> becomes <c>"spider-man animacion"</c>.
    /// </summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var lastWasSpace = false;

        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            builder.Append(char.ToLowerInvariant(ch));
            lastWasSpace = false;
        }

        return builder.ToString().TrimEnd().Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Splits text into searchable tokens. Identifier-style names are split on case and
    /// separator boundaries as well, so <c>WebSwingComponent.cs</c> yields
    /// <c>web</c>, <c>swing</c>, <c>component</c> and <c>cs</c> — which is what makes a
    /// plain-language query find a code file.
    /// </summary>
    public static IReadOnlyList<string> Tokenize(string? value, bool splitIdentifiers = true)
    {
        var normalized = Normalize(value);
        if (normalized.Length == 0)
        {
            return [];
        }

        var tokens = new List<string>();
        foreach (var raw in normalized.Split(SplitChars, StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.Length == 0)
            {
                continue;
            }

            tokens.Add(raw);

            if (splitIdentifiers)
            {
                foreach (var part in SplitBoundaries(raw))
                {
                    if (part.Length > 1 && !string.Equals(part, raw, StringComparison.Ordinal))
                    {
                        tokens.Add(part);
                    }
                }
            }
        }

        return tokens;
    }

    /// <summary>
    /// Splits an already-lowercased run on digit/letter boundaries. Case information is
    /// gone by this point, so the original text is used for case-boundary detection by
    /// <see cref="TokenizeIdentifier"/>.
    /// </summary>
    private static IEnumerable<string> SplitBoundaries(string value)
    {
        var start = 0;
        for (var i = 1; i < value.Length; i++)
        {
            var boundary = char.IsDigit(value[i]) != char.IsDigit(value[i - 1]);
            if (!boundary)
            {
                continue;
            }

            yield return value[start..i];
            start = i;
        }

        if (start > 0)
        {
            yield return value[start..];
        }
    }

    /// <summary>
    /// Splits an identifier on case, digit and separator boundaries using the original
    /// casing. <c>SwingVelocity_v2</c> yields <c>swing</c>, <c>velocity</c>, <c>v</c>, <c>2</c>.
    /// </summary>
    public static IReadOnlyList<string> TokenizeIdentifier(string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return [];
        }

        var parts = new List<string>();
        var current = new StringBuilder();

        void Flush()
        {
            if (current.Length > 0)
            {
                parts.Add(Normalize(current.ToString()));
                current.Clear();
            }
        }

        for (var i = 0; i < identifier.Length; i++)
        {
            var ch = identifier[i];

            if (!char.IsLetterOrDigit(ch))
            {
                Flush();
                continue;
            }

            if (current.Length > 0)
            {
                var prev = identifier[i - 1];
                var startsWord = (char.IsUpper(ch) && !char.IsUpper(prev))
                    || (char.IsDigit(ch) != char.IsDigit(prev))
                    // Handles the tail of an acronym: "HTTPServer" -> "HTTP", "Server".
                    || (char.IsUpper(ch) && char.IsUpper(prev)
                        && i + 1 < identifier.Length && char.IsLower(identifier[i + 1]));

                if (startsWord)
                {
                    Flush();
                }
            }

            current.Append(ch);
        }

        Flush();
        return parts.Where(p => p.Length > 0).ToList();
    }

    /// <summary>
    /// A conservative English suffix stemmer. It only strips endings that are safe for
    /// filename and code search, where over-stemming produces obviously wrong matches.
    /// <c>animations</c> becomes <c>animation</c>; <c>swinging</c> becomes <c>swing</c>.
    /// </summary>
    public static string Stem(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length < 4)
        {
            return token;
        }

        if (token.EndsWith("ies", StringComparison.Ordinal) && token.Length > 4)
        {
            return string.Concat(token.AsSpan(0, token.Length - 3), "y");
        }

        if (token.EndsWith("sses", StringComparison.Ordinal))
        {
            return token[..^2];
        }

        if (token.EndsWith("ing", StringComparison.Ordinal) && token.Length > 5)
        {
            var stem = token[..^3];
            // "swinging" -> "swing" (undouble), "running" -> "run".
            if (stem.Length > 2 && stem[^1] == stem[^2] && !IsVowel(stem[^1]))
            {
                stem = stem[..^1];
            }

            return ContainsVowel(stem) ? stem : token;
        }

        if (token.EndsWith("ed", StringComparison.Ordinal) && token.Length > 4)
        {
            var stem = token[..^2];
            return ContainsVowel(stem) ? stem : token;
        }

        if (token.EndsWith('s') && !token.EndsWith("ss", StringComparison.Ordinal)
            && !token.EndsWith("us", StringComparison.Ordinal))
        {
            return token[..^1];
        }

        return token;
    }

    private static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u';

    private static bool ContainsVowel(string s)
    {
        foreach (var c in s)
        {
            if (IsVowel(c))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Escapes a value for safe use inside a SQLite FTS5 MATCH expression.</summary>
    public static string EscapeFtsLiteral(string value)
    {
        // FTS5 string literals are double-quoted with doubled internal quotes. Quoting
        // every term also neutralizes the FTS operator characters a user might type.
        return "\"" + (value ?? string.Empty).Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
