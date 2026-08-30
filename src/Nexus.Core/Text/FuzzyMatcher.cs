namespace Nexus.Core.Text;

/// <summary>
/// Deterministic approximate string matching. Used to forgive typos and to reward
/// abbreviation-style queries ("wsc" finding "WebSwingComponent"). Every function here
/// is pure and allocation-conscious: they run once per candidate on hot result sets.
/// </summary>
public static class FuzzyMatcher
{
    /// <summary>
    /// Damerau-Levenshtein edit distance with an early-exit bound. Returns
    /// <paramref name="maxDistance"/> + 1 when the true distance exceeds the bound,
    /// which lets callers reject cheaply without computing the full matrix.
    /// </summary>
    public static int EditDistance(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int maxDistance = int.MaxValue)
    {
        if (a.IsEmpty)
        {
            return Math.Min(b.Length, maxDistance == int.MaxValue ? b.Length : maxDistance + 1);
        }

        if (b.IsEmpty)
        {
            return Math.Min(a.Length, maxDistance == int.MaxValue ? a.Length : maxDistance + 1);
        }

        if (Math.Abs(a.Length - b.Length) > maxDistance)
        {
            return maxDistance + 1;
        }

        // Three rolling rows are enough for the transposition-aware recurrence.
        var width = b.Length + 1;
        Span<int> prevPrev = width <= 128 ? stackalloc int[width] : new int[width];
        Span<int> prev = width <= 128 ? stackalloc int[width] : new int[width];
        Span<int> current = width <= 128 ? stackalloc int[width] : new int[width];

        for (var j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var rowMin = current[0];

            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                var value = Math.Min(
                    Math.Min(current[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);

                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    value = Math.Min(value, prevPrev[j - 2] + 1);
                }

                current[j] = value;
                rowMin = Math.Min(rowMin, value);
            }

            if (rowMin > maxDistance)
            {
                return maxDistance + 1;
            }

            var scratch = prevPrev;
            prevPrev = prev;
            prev = current;
            current = scratch;
        }

        return prev[b.Length];
    }

    /// <summary>
    /// Similarity in [0,1] derived from edit distance, normalized by the longer string.
    /// Returns 0 immediately when the strings are too different to be worth scoring.
    /// </summary>
    public static double Similarity(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return 0;
        }

        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return 1;
        }

        var longer = Math.Max(a.Length, b.Length);

        // A term may differ from its match by at most a third of its length before the
        // result stops being recognizable as the same word.
        var bound = Math.Max(1, longer / 3);
        var distance = EditDistance(a.AsSpan(), b.AsSpan(), bound);
        return distance > bound ? 0 : 1.0 - ((double)distance / longer);
    }

    /// <summary>
    /// True when <paramref name="query"/> is an in-order subsequence of
    /// <paramref name="candidate"/>. This is what makes "wswing" match "WebSwing".
    /// </summary>
    public static bool IsSubsequence(ReadOnlySpan<char> query, ReadOnlySpan<char> candidate)
    {
        if (query.IsEmpty)
        {
            return true;
        }

        var q = 0;
        foreach (var c in candidate)
        {
            if (char.ToLowerInvariant(c) == char.ToLowerInvariant(query[q]) && ++q == query.Length)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Scores a subsequence match in [0,1], rewarding matches whose characters land on
    /// word boundaries and sit close together. Returns 0 when there is no subsequence.
    /// </summary>
    public static double SubsequenceScore(string query, string candidate)
    {
        if (string.IsNullOrEmpty(query) || string.IsNullOrEmpty(candidate))
        {
            return 0;
        }

        var q = 0;
        var matches = 0;
        var boundaryHits = 0;
        var firstHit = -1;
        var lastHit = -1;

        for (var i = 0; i < candidate.Length && q < query.Length; i++)
        {
            if (char.ToLowerInvariant(candidate[i]) != char.ToLowerInvariant(query[q]))
            {
                continue;
            }

            var atBoundary = i == 0
                || !char.IsLetterOrDigit(candidate[i - 1])
                || (char.IsUpper(candidate[i]) && char.IsLower(candidate[i - 1]));

            if (atBoundary)
            {
                boundaryHits++;
            }

            if (firstHit < 0)
            {
                firstHit = i;
            }

            lastHit = i;
            matches++;
            q++;
        }

        if (q < query.Length)
        {
            return 0;
        }

        // Density rewards a compact match; boundary ratio rewards initials.
        var span = Math.Max(1, lastHit - firstHit + 1);
        var density = (double)matches / span;
        var boundaryRatio = (double)boundaryHits / matches;
        var coverage = (double)matches / candidate.Length;

        return Math.Clamp((0.5 * density) + (0.35 * boundaryRatio) + (0.15 * coverage), 0, 1);
    }

    /// <summary>
    /// Matches a shell-style wildcard pattern (<c>*</c> and <c>?</c>) against a value.
    /// Implemented iteratively with backtracking so a pathological pattern cannot blow
    /// the stack or run away, unlike a regex translation.
    /// </summary>
    public static bool WildcardMatch(ReadOnlySpan<char> pattern, ReadOnlySpan<char> value)
    {
        int p = 0, v = 0, starP = -1, starV = 0;

        while (v < value.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?'
                || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(value[v])))
            {
                p++;
                v++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starP = p++;
                starV = v;
            }
            else if (starP >= 0)
            {
                p = starP + 1;
                v = ++starV;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }
}
