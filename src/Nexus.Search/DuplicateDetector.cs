namespace Nexus.Search;

using Nexus.Core.Model;

/// <summary>Outcome of collapsing duplicates.</summary>
/// <param name="Results">The surviving results, each annotated with the sources it was also found in.</param>
/// <param name="Collapsed">How many results were absorbed into a survivor.</param>
public sealed record DeduplicationResult(IReadOnlyList<SearchResult> Results, int Collapsed);

/// <summary>
/// Collapses results that point at the same underlying resource. Two things are the same
/// when their normalized identity matches: the same file reached through different path
/// spellings, or the same page returned by two web providers with different tracking
/// parameters. The strongest result survives and records where else it was found.
/// </summary>
public static class DuplicateDetector
{
    /// <summary>Query parameters that never change which resource a URL identifies.</summary>
    private static readonly HashSet<string> TrackingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "utm_source", "utm_medium", "utm_campaign", "utm_term", "utm_content", "utm_id",
        "gclid", "fbclid", "msclkid", "mc_cid", "mc_eid", "igshid", "ref", "ref_src",
        "referrer", "source", "spm", "_ga", "yclid", "dclid", "wt_mc", "at_medium",
    };

    /// <summary>Collapses duplicates, keeping the highest-scoring representative of each group.</summary>
    public static DeduplicationResult Collapse(IReadOnlyList<SearchResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (results.Count < 2)
        {
            return new DeduplicationResult(results, 0);
        }

        var groups = new Dictionary<string, List<SearchResult>>(StringComparer.Ordinal);
        var ordered = new List<string>(results.Count);

        foreach (var result in results)
        {
            var key = BuildIdentity(result);
            if (!groups.TryGetValue(key, out var bucket))
            {
                bucket = [];
                groups[key] = bucket;
                ordered.Add(key);
            }

            bucket.Add(result);
        }

        var survivors = new List<SearchResult>(groups.Count);
        var collapsed = 0;

        foreach (var key in ordered)
        {
            var bucket = groups[key];
            if (bucket.Count == 1)
            {
                survivors.Add(bucket[0]);
                continue;
            }

            // Keep the strongest, and prefer a local result when scores are close: a file
            // the user already has beats a link to the same thing.
            var best = bucket
                .OrderByDescending(r => r.FinalScore + (r.SourceId == "local" ? 0.05 : 0))
                .ThenByDescending(r => r.Snippet?.Length ?? 0)
                .First();

            var others = bucket
                .Where(r => !ReferenceEquals(r, best))
                .Select(r => r.SourceName.Length > 0 ? r.SourceName : r.SourceId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(name => !string.Equals(name, best.SourceName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            collapsed += bucket.Count - 1;
            survivors.Add(MergeSignals(best, bucket, others));
        }

        return new DeduplicationResult(survivors, collapsed);
    }

    private static SearchResult MergeSignals(
        SearchResult best,
        IReadOnlyList<SearchResult> bucket,
        IReadOnlyList<string> others)
    {
        var metadata = new Dictionary<string, string>(best.Metadata, StringComparer.OrdinalIgnoreCase);
        var reasons = bucket
            .Select(r => r.Meta(ResultMetadataKeys.MatchReason))
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (reasons.Count > 0)
        {
            metadata[ResultMetadataKeys.MatchReason] = string.Join(" + ", reasons);
        }

        foreach (var result in bucket)
        {
            foreach (var (key, value) in result.Metadata)
            {
                if (key.Equals(ResultMetadataKeys.MatchReason, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                metadata.TryAdd(key, value);
            }
        }

        var snippet = best.Snippet;
        if (string.IsNullOrWhiteSpace(snippet))
        {
            snippet = bucket.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Snippet))?.Snippet;
        }
        else if (reasons.Count > 0
                 && !reasons.Any(r => snippet.Contains(r, StringComparison.OrdinalIgnoreCase)))
        {
            snippet = string.Join(" + ", reasons) + " · " + snippet;
        }

        return best with
        {
            AlsoFoundIn = others,
            Metadata = metadata,
            Snippet = snippet,
        };
    }

    /// <summary>
    /// Builds the identity two results must share to be considered duplicates. Kept
    /// internal so tests can assert the normalization rules directly.
    /// </summary>
    internal static string BuildIdentity(SearchResult result)
    {
        if (result.Location is not { Length: > 0 } location)
        {
            // Nothing to compare on: fall back to a per-result identity so unrelated
            // results are never merged just because they lack a location.
            return "id:" + result.SourceId + "/" + result.Id;
        }

        if (Uri.TryCreate(location, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return "url:" + NormalizeUrl(uri);
        }

        return "path:" + NormalizePath(location);
    }

    /// <summary>
    /// Reduces a URL to what actually identifies the resource: host without <c>www.</c>,
    /// case-folded, tracking parameters removed, remaining parameters sorted, no fragment.
    /// </summary>
    internal static string NormalizeUrl(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
        {
            host = host[4..];
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.Length == 0)
        {
            path = "/";
        }

        var query = string.Empty;
        if (uri.Query.Length > 1)
        {
            var kept = uri.Query[1..]
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(pair =>
                {
                    var eq = pair.IndexOf('=', StringComparison.Ordinal);
                    var name = eq < 0 ? pair : pair[..eq];
                    return !TrackingParameters.Contains(Uri.UnescapeDataString(name));
                })
                .OrderBy(pair => pair, StringComparer.Ordinal)
                .ToList();

            if (kept.Count > 0)
            {
                query = "?" + string.Join('&', kept);
            }
        }

        return host + path + query;
    }

    /// <summary>
    /// Reduces a Windows path to a comparable form: forward slashes unified to backslashes,
    /// case folded, trailing separators and redundant <c>.</c> segments removed. Extended
    /// path prefixes are stripped so <c>\\?\C:\x</c> and <c>C:\x</c> compare equal.
    /// </summary>
    internal static string NormalizePath(string path)
    {
        var value = path.Trim();

        if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            value = @"\\" + value[8..];
        }
        else if (value.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            value = value[4..];
        }

        value = value.Replace('/', '\\');

        // Collapse repeated separators, but keep a leading UNC "\\".
        var isUnc = value.StartsWith(@"\\", StringComparison.Ordinal);
        var segments = value.Split('\\', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s != ".")
            .ToList();

        var rebuilt = string.Join('\\', segments).TrimEnd('\\');
        return (isUnc ? @"\\" + rebuilt : rebuilt).ToLowerInvariant();
    }
}
