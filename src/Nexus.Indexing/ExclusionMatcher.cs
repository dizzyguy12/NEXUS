namespace Nexus.Indexing;

using Nexus.Core.Text;

/// <summary>
/// Decides whether a path is excluded from indexing. Patterns are path fragments made of
/// one or more segments — <c>node_modules</c>, <c>bin/Debug</c>, <c>Library/ShaderCache</c>
/// — and match when those segments appear consecutively in the path. Each segment may use
/// <c>*</c> and <c>?</c> wildcards.
///
/// Matching is evaluated <i>relative to the indexed root</i>. The user explicitly chose
/// that folder, so a pattern that happens to appear in the path above it must not silently
/// exclude everything inside: indexing <c>D:\Work\Temp\Renders</c> indexes it, even though
/// <c>Temp</c> is a default exclusion.
/// </summary>
public sealed class ExclusionMatcher
{
    private readonly string[][] _patterns;
    private readonly HashSet<string> _singleSegmentLiterals;
    private readonly string[][] _multiSegmentPatterns;

    /// <summary>Builds a matcher from user-configured patterns.</summary>
    public ExclusionMatcher(IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);

        _patterns = patterns
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(SplitPattern)
            .Where(p => p.Length > 0)
            .ToArray();

        // Single-segment literals are the common case and can be answered with a hash
        // lookup instead of a scan over every pattern.
        _singleSegmentLiterals = new HashSet<string>(
            _patterns.Where(p => p.Length == 1 && !HasWildcard(p[0])).Select(p => p[0]),
            StringComparer.OrdinalIgnoreCase);

        _multiSegmentPatterns = _patterns
            .Where(p => p.Length > 1 || HasWildcard(p[0]))
            .ToArray();
    }

    /// <summary>A matcher that excludes nothing.</summary>
    public static ExclusionMatcher Empty { get; } = new([]);

    /// <summary>Number of configured patterns.</summary>
    public int Count => _patterns.Length;

    /// <summary>
    /// True when the directory is excluded. Called during traversal so an excluded tree is
    /// pruned rather than walked and filtered.
    /// </summary>
    /// <param name="fullPath">Absolute path of the directory.</param>
    /// <param name="directoryName">Its own name, already known to the caller.</param>
    /// <param name="rootPath">The indexed root; matching ignores segments above it.</param>
    public bool IsDirectoryExcluded(string fullPath, string directoryName, string? rootPath = null)
    {
        if (_patterns.Length == 0)
        {
            return false;
        }

        if (_singleSegmentLiterals.Contains(directoryName))
        {
            return true;
        }

        return _multiSegmentPatterns.Length > 0 && MatchesAny(fullPath, rootPath, _multiSegmentPatterns);
    }

    /// <summary>True when the path is excluded.</summary>
    /// <param name="fullPath">Absolute path.</param>
    /// <param name="rootPath">The indexed root; matching ignores segments above it.</param>
    public bool IsExcluded(string fullPath, string? rootPath = null)
    {
        if (_patterns.Length == 0 || string.IsNullOrEmpty(fullPath))
        {
            return false;
        }

        return MatchesAny(fullPath, rootPath, _patterns);
    }

    private static bool MatchesAny(string fullPath, string? rootPath, string[][] patterns)
    {
        var segments = RelativeSegments(fullPath, rootPath);
        foreach (var pattern in patterns)
        {
            if (MatchesSequence(segments, pattern))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Splits a path into the segments that sit at or below <paramref name="rootPath"/>.
    /// When the path is not under the root — or no root was supplied — every segment is
    /// considered, which is the safe default for ad-hoc checks.
    /// </summary>
    internal static string[] RelativeSegments(string fullPath, string? rootPath)
    {
        var all = Split(fullPath);
        if (string.IsNullOrEmpty(rootPath))
        {
            return all;
        }

        var root = Split(rootPath);
        if (root.Length == 0 || root.Length > all.Length)
        {
            return all;
        }

        for (var i = 0; i < root.Length; i++)
        {
            if (!string.Equals(all[i], root[i], StringComparison.OrdinalIgnoreCase))
            {
                return all;
            }
        }

        return all[root.Length..];
    }

    private static bool HasWildcard(string segment) =>
        segment.Contains('*', StringComparison.Ordinal) || segment.Contains('?', StringComparison.Ordinal);

    private static string[] SplitPattern(string pattern) =>
        pattern.Trim().Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);

    private static string[] Split(string path) =>
        path.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);

    private static bool MatchesSequence(string[] segments, string[] pattern)
    {
        if (pattern.Length > segments.Length)
        {
            return false;
        }

        for (var start = 0; start + pattern.Length <= segments.Length; start++)
        {
            var matched = true;
            for (var i = 0; i < pattern.Length; i++)
            {
                if (!SegmentMatches(segments[start + i], pattern[i]))
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return true;
            }
        }

        return false;
    }

    private static bool SegmentMatches(string segment, string pattern) =>
        HasWildcard(pattern)
            ? FuzzyMatcher.WildcardMatch(pattern, segment)
            : string.Equals(segment, pattern, StringComparison.OrdinalIgnoreCase);
}
