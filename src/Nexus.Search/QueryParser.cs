namespace Nexus.Search;

using System.Globalization;
using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Core.Text;

/// <summary>
/// Turns raw query text into a <see cref="SearchQuery"/>. The grammar is deliberately
/// forgiving: an unrecognized operator degrades into ordinary search text rather than
/// producing an error, so the user is never punished for typing a colon.
/// </summary>
public sealed class QueryParser
{
    /// <summary>Operator names understood by the parser, for completion hints in the UI.</summary>
    public static readonly IReadOnlyList<string> KnownOperators =
        ["type", "ext", "source", "path", "project", "modified", "created", "size", "sort", "in",
            "lang", "language", "duration", "fps", "codec", "artist", "mode", "format", "resource", "access"];

    /// <summary>Parses query text. Never throws; an unparseable fragment becomes a search term.</summary>
    public SearchQuery Parse(string? text)
    {
        var raw = text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return SearchQuery.Empty with { RawText = raw };
        }

        var tokens = new List<SearchToken>();
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kinds = new HashSet<ResultKind>();
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pathFragments = new List<string>();
        var sizes = new List<SizeFilter>();
        var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var durations = new List<NumericFilter>();
        var frameRates = new List<NumericFilter>();
        var codecs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artists = new List<string>();
        var resourceFormats = new HashSet<ResourceFormat>();
        var resourceTypes = new HashSet<ResourceType>();
        var resourceAccesses = new HashSet<ResourceAccess>();
        SearchMode? modeOverride = null;
        string? project = null;
        DateRange? modified = null;
        DateRange? created = null;
        var sort = SearchSort.Relevance;

        foreach (var (fragment, hadQuotes) in SplitRespectingQuotes(raw))
        {
            var value = fragment;
            var negated = false;

            if (value.Length > 1 && (value[0] == '-' || value[0] == '!'))
            {
                // A leading dash only negates when something follows it, so "-" alone and
                // "spider-man" keep their literal meaning.
                negated = true;
                value = value[1..];
            }

            // An operator binds even when its operand was quoted: modified:"this week".
            var colon = value.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && colon < value.Length - 1
                && TryApplyOperator(value[..colon], value[(colon + 1)..]))
            {
                continue;
            }

            if (hadQuotes)
            {
                AddToken(tokens, value, TokenMatch.Phrase, negated);
                continue;
            }

            if (value.Contains('*', StringComparison.Ordinal) || value.Contains('?', StringComparison.Ordinal))
            {
                AddWildcard(value, negated);
                continue;
            }

            AddToken(tokens, value, TokenMatch.Term, negated);
        }

        return new SearchQuery
        {
            RawText = raw,
            Tokens = tokens,
            Sources = sources,
            Kinds = kinds,
            Extensions = extensions,
            PathFragments = pathFragments,
            Project = project,
            Modified = modified,
            Created = created,
            Sizes = sizes,
            Languages = languages,
            Durations = durations,
            FrameRates = frameRates,
            Codecs = codecs,
            Artists = artists,
            ModeOverride = modeOverride,
            ResourceFormats = resourceFormats,
            ResourceTypes = resourceTypes,
            ResourceAccesses = resourceAccesses,
            Sort = sort,
        };

        // -- local helpers ------------------------------------------------

        bool TryApplyOperator(string name, string operand)
        {
            operand = operand.Trim();
            if (operand.Length == 0)
            {
                return false;
            }

            switch (name.ToLowerInvariant())
            {
                case "type":
                {
                    var kind = FileKindMap.ResolveTypeToken(operand);
                    if (kind is null)
                    {
                        return false;
                    }

                    // `type:fbx` names an extension as well as a category; honouring both
                    // is what the user means, and it keeps the filter precise.
                    if (FileKindMap.IsKnownExtension(operand)
                        && FileKindMap.ResolveTypeToken(operand) == FileKindMap.FromExtension(operand))
                    {
                        extensions.Add(FileKindMap.NormalizeExtension(operand));
                    }
                    else
                    {
                        kinds.Add(kind.Value);
                    }

                    return true;
                }

                case "ext":
                    extensions.Add(FileKindMap.NormalizeExtension(operand));
                    return true;

                case "source":
                    sources.Add(NormalizeSource(operand));
                    return true;

                case "mode":
                {
                    var parsed = ParseMode(operand);
                    if (parsed is null)
                    {
                        return false;
                    }

                    modeOverride = parsed.Value;
                    return true;
                }

                case "path":
                case "in":
                    pathFragments.Add(operand);
                    return true;

                case "project":
                    project = operand;
                    kinds.Remove(ResultKind.Project);
                    return true;

                case "modified":
                    modified = ParseDateRange(operand) ?? modified;
                    return modified is not null;

                case "created":
                    created = ParseDateRange(operand) ?? created;
                    return created is not null;

                case "size":
                {
                    var filter = ParseSize(operand);
                    if (filter is null)
                    {
                        return false;
                    }

                    sizes.Add(filter);
                    return true;
                }

                case "lang":
                case "language":
                    languages.Add(NormalizeLanguage(operand));
                    return true;

                case "duration":
                {
                    var filter = ParseDuration(operand);
                    if (filter is null)
                    {
                        return false;
                    }

                    durations.Add(filter);
                    return true;
                }

                case "fps":
                {
                    var filter = ParseNumber(operand);
                    if (filter is null)
                    {
                        return false;
                    }

                    frameRates.Add(filter);
                    return true;
                }

                case "codec":
                    codecs.Add(NormalizeMetadataText(operand));
                    return true;

                case "artist":
                    artists.Add(operand.Trim());
                    return true;

                case "format":
                {
                    if (!ResourceClassifier.TryParseResourceFormat(operand, out var format))
                    {
                        return false;
                    }

                    resourceFormats.Add(format);
                    foreach (var ext in ResourceClassifier.ExtensionsFor(format))
                    {
                        extensions.Add(ext);
                    }

                    return true;
                }

                case "resource":
                {
                    if (!ResourceClassifier.TryParseResourceType(operand, out var resourceType))
                    {
                        return false;
                    }

                    resourceTypes.Add(resourceType);
                    if (resourceType is ResourceType.Repository)
                    {
                        kinds.Add(ResultKind.Repository);
                    }
                    else if (resourceType is ResourceType.Project)
                    {
                        kinds.Add(ResultKind.Project);
                    }

                    return true;
                }

                case "access":
                {
                    if (!ResourceClassifier.TryParseResourceAccess(operand, out var access))
                    {
                        return false;
                    }

                    resourceAccesses.Add(access);
                    return true;
                }

                case "sort":
                {
                    var parsed = ParseSort(operand);
                    if (parsed is null)
                    {
                        return false;
                    }

                    sort = parsed.Value;
                    return true;
                }

                default:
                    // Not an operator we know. Fall through so it becomes search text,
                    // which is right for things like "http://example.com" or "label:".
                    return false;
            }
        }

        void AddWildcard(string pattern, bool negated)
        {
            // `*.blend` is overwhelmingly a request for an extension, and answering it as
            // an indexed extension filter is far cheaper than a LIKE scan.
            if (pattern.StartsWith("*.", StringComparison.Ordinal)
                && pattern.Length > 2
                && !pattern[2..].Contains('*', StringComparison.Ordinal)
                && !pattern[2..].Contains('?', StringComparison.Ordinal))
            {
                extensions.Add(FileKindMap.NormalizeExtension(pattern[2..]));
                return;
            }

            tokens.Add(new SearchToken(pattern, TextNormalizer.Normalize(pattern), TokenMatch.Wildcard, negated));
        }
    }

    private static void AddToken(List<SearchToken> tokens, string value, TokenMatch match, bool negated)
    {
        var normalized = TextNormalizer.Normalize(value);
        if (normalized.Length == 0)
        {
            return;
        }

        tokens.Add(new SearchToken(value, normalized, match, negated));
    }

    /// <summary>Maps provider aliases onto canonical provider ids.</summary>
    public static string NormalizeSource(string value) => value.Trim().ToLowerInvariant() switch
    {
        "local" or "disk" or "files" or "computer" or "pc" => "local",
        "github" or "gh" or "git" => "github",
        "youtube" or "yt" or "video" => "youtube",
        "web" or "internet" or "online" => "web",
        "browser" or "browsers" or "history" or "bookmarks" or "downloads" => "browser",
        "saved" or "resources" or "resource" or "collections" or "collection" => "saved",
        "semantic" or "ai" or "intelligence" => "semantic",
        "visual" or "vision" => "visual",
        "transcript" or "speech" => "transcript",
        var other => other,
    };

    /// <summary>
    /// Splits on whitespace while keeping quoted spans intact. Quote characters are
    /// removed and reported through <c>HadQuotes</c>, which lets a fragment carry both an
    /// operator prefix and a quoted operand — <c>modified:"this week"</c> arrives as one
    /// fragment, and <c>-"wall running"</c> as a negated phrase.
    /// </summary>
    internal static IEnumerable<(string Value, bool HadQuotes)> SplitRespectingQuotes(string text)
    {
        var buffer = new System.Text.StringBuilder();
        var inQuotes = false;
        var hadQuotes = false;

        foreach (var ch in text)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                hadQuotes = true;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (buffer.Length > 0)
                {
                    yield return (buffer.ToString(), hadQuotes);
                    buffer.Clear();
                }

                hadQuotes = false;
                continue;
            }

            buffer.Append(ch);
        }

        // An unterminated quote is treated as if the user had closed it, which is the
        // behaviour that keeps search-as-you-type usable mid-phrase.
        if (buffer.Length > 0)
        {
            yield return (buffer.ToString(), hadQuotes);
        }
    }

    /// <summary>
    /// Parses a date operand. Accepts named ranges, ISO dates and comparison forms such
    /// as <c>&gt;2026-01-01</c>. Returns null when nothing sensible could be read.
    /// Public because the filter drawer builds the same ranges from its presets, and both
    /// paths must agree on what "this week" means.
    /// </summary>
    public static DateRange? ParseDateRange(string operand, DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.Now;
        var today = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset);
        var value = operand.Trim().ToLowerInvariant().Replace('_', '-');

        switch (value)
        {
            case "today":
                return new DateRange(today, today.AddDays(1), "today");
            case "yesterday":
                return new DateRange(today.AddDays(-1), today, "yesterday");
            case "week" or "this-week" or "thisweek" or "past-week" or "last-week":
                return new DateRange(today.AddDays(-7), today.AddDays(1), "this week");
            case "month" or "this-month" or "thismonth" or "past-month" or "last-month":
                return new DateRange(today.AddMonths(-1), today.AddDays(1), "this month");
            case "year" or "this-year" or "thisyear" or "past-year" or "last-year":
                return new DateRange(today.AddYears(-1), today.AddDays(1), "this year");
        }

        var comparison = FilterComparison.Equal;
        if (value.StartsWith(">=", StringComparison.Ordinal))
        {
            comparison = FilterComparison.GreaterOrEqual;
            value = value[2..];
        }
        else if (value.StartsWith("<=", StringComparison.Ordinal))
        {
            comparison = FilterComparison.LessOrEqual;
            value = value[2..];
        }
        else if (value.StartsWith('>'))
        {
            comparison = FilterComparison.GreaterThan;
            value = value[1..];
        }
        else if (value.StartsWith('<'))
        {
            comparison = FilterComparison.LessThan;
            value = value[1..];
        }

        // Relative offsets: 7d, 3w, 6m, 1y.
        if (value.Length >= 2 && char.IsDigit(value[0]))
        {
            var unit = value[^1];
            if (int.TryParse(value[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) && amount > 0)
            {
                var from = unit switch
                {
                    'd' => today.AddDays(-amount),
                    'w' => today.AddDays(-amount * 7),
                    'm' => today.AddMonths(-amount),
                    'y' => today.AddYears(-amount),
                    _ => (DateTimeOffset?)null,
                };

                if (from is not null)
                {
                    return new DateRange(from, today.AddDays(1), $"last {amount}{unit}");
                }
            }
        }

        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
        {
            return null;
        }

        var day = new DateTimeOffset(parsed.Year, parsed.Month, parsed.Day, 0, 0, 0, now.Offset);
        return comparison switch
        {
            FilterComparison.GreaterThan or FilterComparison.GreaterOrEqual =>
                new DateRange(comparison == FilterComparison.GreaterThan ? day.AddDays(1) : day, null, value),
            FilterComparison.LessThan or FilterComparison.LessOrEqual =>
                new DateRange(null, comparison == FilterComparison.LessOrEqual ? day.AddDays(1) : day, value),
            _ => new DateRange(day, day.AddDays(1), value),
        };
    }

    /// <summary>Parses a size operand such as <c>&gt;1gb</c>, <c>&lt;=500kb</c> or <c>2mb</c>.</summary>
    public static SizeFilter? ParseSize(string operand)
    {
        var value = operand.Trim().ToLowerInvariant();
        var comparison = FilterComparison.Equal;

        if (value.StartsWith(">=", StringComparison.Ordinal))
        {
            comparison = FilterComparison.GreaterOrEqual;
            value = value[2..];
        }
        else if (value.StartsWith("<=", StringComparison.Ordinal))
        {
            comparison = FilterComparison.LessOrEqual;
            value = value[2..];
        }
        else if (value.StartsWith('>'))
        {
            comparison = FilterComparison.GreaterThan;
            value = value[1..];
        }
        else if (value.StartsWith('<'))
        {
            comparison = FilterComparison.LessThan;
            value = value[1..];
        }

        value = value.Trim();
        if (value.Length == 0)
        {
            return null;
        }

        long multiplier = 1;
        foreach (var (suffix, factor) in SizeSuffixes)
        {
            if (value.EndsWith(suffix, StringComparison.Ordinal))
            {
                multiplier = factor;
                value = value[..^suffix.Length].Trim();
                break;
            }
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
            || amount < 0
            || !double.IsFinite(amount))
        {
            return null;
        }

        var bytes = (long)Math.Min(amount * multiplier, long.MaxValue);
        return new SizeFilter(comparison, bytes);
    }

    /// <summary>Parses a duration operand such as <c>&gt;10m</c>, <c>90s</c> or <c>01:30</c>.</summary>
    public static NumericFilter? ParseDuration(string operand)
    {
        var parsed = ParseNumberCore(operand, ParseDurationValue);
        return parsed;

        static double? ParseDurationValue(string value)
        {
            value = value.Trim().ToLowerInvariant();
            if (value.Length == 0)
            {
                return null;
            }

            if (value.Contains(':', StringComparison.Ordinal))
            {
                var parts = value.Split(':');
                if (parts.Length is < 2 or > 3)
                {
                    return null;
                }

                double total = 0;
                foreach (var part in parts)
                {
                    if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                        || number < 0)
                    {
                        return null;
                    }

                    total = (total * 60) + number;
                }

                return total;
            }

            var multiplier = 1.0;
            foreach (var (suffix, factor) in DurationSuffixes)
            {
                if (value.EndsWith(suffix, StringComparison.Ordinal))
                {
                    multiplier = factor;
                    value = value[..^suffix.Length].Trim();
                    break;
                }
            }

            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
                && amount >= 0
                && double.IsFinite(amount)
                ? amount * multiplier
                : null;
        }
    }

    /// <summary>Parses a bare numeric operand such as <c>&gt;=60</c>.</summary>
    public static NumericFilter? ParseNumber(string operand) =>
        ParseNumberCore(operand, value => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && number >= 0
            && double.IsFinite(number)
                ? number
                : null);

    private static NumericFilter? ParseNumberCore(string operand, Func<string, double?> parseValue)
    {
        var value = operand.Trim().ToLowerInvariant();
        var comparison = FilterComparison.Equal;

        if (value.StartsWith(">=", StringComparison.Ordinal))
        {
            comparison = FilterComparison.GreaterOrEqual;
            value = value[2..];
        }
        else if (value.StartsWith("<=", StringComparison.Ordinal))
        {
            comparison = FilterComparison.LessOrEqual;
            value = value[2..];
        }
        else if (value.StartsWith('>'))
        {
            comparison = FilterComparison.GreaterThan;
            value = value[1..];
        }
        else if (value.StartsWith('<'))
        {
            comparison = FilterComparison.LessThan;
            value = value[1..];
        }

        var number = parseValue(value);
        return number is null ? null : new NumericFilter(comparison, number.Value);
    }

    private static readonly (string Suffix, double Factor)[] DurationSuffixes =
    [
        ("hours", 3600), ("hour", 3600), ("hrs", 3600), ("hr", 3600),
        ("minutes", 60), ("minute", 60), ("mins", 60), ("min", 60),
        ("seconds", 1), ("second", 1), ("secs", 1), ("sec", 1),
        ("h", 3600), ("m", 60), ("s", 1),
    ];

    // Ordered longest-first so "gb" is tested before "b".
    private static readonly (string Suffix, long Factor)[] SizeSuffixes =
    [
        ("tib", 1L << 40), ("gib", 1L << 30), ("mib", 1L << 20), ("kib", 1L << 10),
        ("tb", 1L << 40), ("gb", 1L << 30), ("mb", 1L << 20), ("kb", 1L << 10),
        ("t", 1L << 40), ("g", 1L << 30), ("m", 1L << 20), ("k", 1L << 10),
        ("b", 1L),
    ];

    private static string NormalizeLanguage(string value) => value.Trim().ToLowerInvariant() switch
    {
        "c#" or "cs" or "csharp" or "c-sharp" => "csharp",
        "c++" or "cpp" or "cc" or "cxx" => "cpp",
        "js" or "javascript" => "javascript",
        "ts" or "typescript" => "typescript",
        "py" or "python" => "python",
        "ps" or "powershell" or "ps1" => "powershell",
        "sh" or "bash" or "shell" => "shell",
        "html" or "htm" => "html",
        "yml" or "yaml" => "yaml",
        var other => NormalizeMetadataText(other),
    };

    private static string NormalizeMetadataText(string value) =>
        TextNormalizer.Normalize(value).Replace(" ", string.Empty, StringComparison.Ordinal);

    private static SearchMode? ParseMode(string operand) => operand.Trim().ToLowerInvariant() switch
    {
        "all" => SearchMode.All,
        "local" or "files" => SearchMode.Local,
        "web" or "online" => SearchMode.Web,
        "code" => SearchMode.Code,
        "media" => SearchMode.Media,
        "documents" or "docs" => SearchMode.Documents,
        "projects" => SearchMode.Projects,
        "resources" or "resource" => SearchMode.Resources,
        _ => null,
    };

    private static SearchSort? ParseSort(string operand) => operand.Trim().ToLowerInvariant() switch
    {
        "relevance" or "best" or "score" => SearchSort.Relevance,
        "date" or "modified" or "newest" or "recent" => SearchSort.DateDescending,
        "oldest" => SearchSort.DateAscending,
        "size" or "largest" or "biggest" => SearchSort.SizeDescending,
        "smallest" => SearchSort.SizeAscending,
        "name" or "alpha" or "alphabetical" => SearchSort.NameAscending,
        _ => null,
    };
}
