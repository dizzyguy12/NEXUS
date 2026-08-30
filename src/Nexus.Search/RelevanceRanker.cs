namespace Nexus.Search;

using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Core.Text;

/// <summary>
/// Tunable weights of the NEXUS scoring model. Documented in <c>docs/SEARCH.md</c>; the
/// defaults here are the shipped model.
/// </summary>
public sealed record RankingWeights
{
    /// <summary>Weight of the textual relevance component.</summary>
    public double Text { get; init; } = 0.52;

    /// <summary>Weight of the source-trust component.</summary>
    public double Source { get; init; } = 0.14;

    /// <summary>Weight of the recency component.</summary>
    public double Recency { get; init; } = 0.14;

    /// <summary>Weight of the result-kind affinity component.</summary>
    public double Kind { get; init; } = 0.12;

    /// <summary>Weight of the personal-signal component: pins, project membership, opens.</summary>
    public double Personal { get; init; } = 0.08;

    /// <summary>Bonus added when the whole query matches the title exactly.</summary>
    public double ExactTitleBonus { get; init; } = 0.30;

    /// <summary>Bonus added when the title starts with the query.</summary>
    public double PrefixTitleBonus { get; init; } = 0.14;

    /// <summary>Bonus added when a pinned result appears in ordinary search output.</summary>
    public double PinnedBonus { get; init; } = 0.10;

    /// <summary>Penalty applied to results whose backing resource is missing or offline.</summary>
    public double UnavailablePenalty { get; init; } = 0.35;

    /// <summary>The shipped weights.</summary>
    public static RankingWeights Default { get; } = new();
}

/// <summary>
/// Blends per-provider scores into one comparable NEXUS score. The model is entirely
/// deterministic: the same query over the same index always produces the same ordering.
/// Provider scores are preserved untouched in <see cref="SearchResult.ProviderScore"/>.
/// </summary>
public sealed class RelevanceRanker
{
    private readonly RankingWeights _weights;

    /// <summary>Creates a ranker with the shipped weights.</summary>
    public RelevanceRanker() : this(RankingWeights.Default)
    {
    }

    /// <summary>Creates a ranker with explicit weights.</summary>
    public RelevanceRanker(RankingWeights weights) => _weights = weights;

    /// <summary>
    /// Scores and orders results. <paramref name="pinnedLocations"/> is consulted so that
    /// something the user pinned surfaces ahead of an otherwise equal result.
    /// </summary>
    public IReadOnlyList<SearchResult> Rank(
        IReadOnlyList<SearchResult> results,
        SearchQuery query,
        SearchMode mode,
        IReadOnlySet<string>? pinnedLocations = null)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(query);

        if (results.Count == 0)
        {
            return [];
        }

        var now = DateTimeOffset.UtcNow;
        var queryText = TextNormalizer.Normalize(query.PositiveText);
        var scored = new List<SearchResult>(results.Count);

        foreach (var result in results)
        {
            var relevance = ScoreText(result, query, queryText);
            var source = SourceWeight(result.SourceId, mode);
            var recency = RecencyScore(result.ModifiedUtc, now);
            var kind = KindAffinity(result.Kind, mode, query);
            var personal = PersonalScore(result, pinnedLocations);

            var score = (_weights.Text * relevance)
                      + (_weights.Source * source)
                      + (_weights.Recency * recency)
                      + (_weights.Kind * kind)
                      + (_weights.Personal * personal);

            if (mode is SearchMode.Resources || query.HasResourceFilters)
            {
                score += ResourceAffinity(result, query, mode) * 0.22;
            }

            if (result.Availability is ResultAvailability.Missing or ResultAvailability.VolumeOffline)
            {
                score -= _weights.UnavailablePenalty;
            }

            scored.Add(result with
            {
                RelevanceScore = relevance,
                FinalScore = Math.Clamp(score, 0, 2),
            });
        }

        return query.Sort switch
        {
            SearchSort.DateDescending => [.. scored.OrderByDescending(r => r.ModifiedUtc ?? DateTimeOffset.MinValue)
                                                    .ThenByDescending(r => r.FinalScore)],
            SearchSort.DateAscending => [.. scored.OrderBy(r => r.ModifiedUtc ?? DateTimeOffset.MaxValue)
                                                   .ThenByDescending(r => r.FinalScore)],
            SearchSort.SizeDescending => [.. scored.OrderByDescending(r => r.SizeBytes ?? 0)
                                                    .ThenByDescending(r => r.FinalScore)],
            SearchSort.SizeAscending => [.. scored.OrderBy(r => r.SizeBytes ?? long.MaxValue)
                                                   .ThenByDescending(r => r.FinalScore)],
            SearchSort.NameAscending => [.. scored.OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase)],
            _ => [.. scored.OrderByDescending(r => r.FinalScore)
                            .ThenByDescending(r => r.ModifiedUtc ?? DateTimeOffset.MinValue)
                            .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase)],
        };
    }

    /// <summary>
    /// Textual relevance in [0,1]. Combines the provider's own text score with signals
    /// NEXUS computes itself, so a weak provider score cannot hide an obviously perfect
    /// filename match.
    /// </summary>
    internal double ScoreText(SearchResult result, SearchQuery query, string normalizedQuery)
    {
        var title = TextNormalizer.Normalize(result.Title);
        var stem = TextNormalizer.Normalize(Path.GetFileNameWithoutExtension(result.Title));

        // The provider's own opinion, already normalized to 0..1 at the provider boundary.
        var score = result.RelevanceScore > 0 ? result.RelevanceScore : result.ProviderScore;
        score = Math.Clamp(score, 0, 1) * 0.55;

        if (normalizedQuery.Length == 0)
        {
            return score;
        }

        if (string.Equals(stem, normalizedQuery, StringComparison.Ordinal)
            || string.Equals(title, normalizedQuery, StringComparison.Ordinal))
        {
            return Math.Min(1, score + _weights.ExactTitleBonus + 0.4);
        }

        if (title.StartsWith(normalizedQuery, StringComparison.Ordinal))
        {
            score += _weights.PrefixTitleBonus;
        }

        // Coverage: what fraction of the query's terms appear in the title at all. This is
        // the signal that keeps a file named for the query ahead of one that merely
        // mentions it deep inside its text.
        var terms = query.PositiveTokens;
        if (terms.Count > 0)
        {
            var titleTokens = TextNormalizer.Tokenize(result.Title);
            var identifierTokens = TextNormalizer.TokenizeIdentifier(result.Title);
            var haystack = new HashSet<string>(titleTokens, StringComparer.Ordinal);
            haystack.UnionWith(identifierTokens);

            var hits = 0;
            var fuzzyHits = 0.0;

            foreach (var term in terms)
            {
                if (haystack.Contains(term.Normalized)
                    || haystack.Any(h => h.StartsWith(term.Normalized, StringComparison.Ordinal)))
                {
                    hits++;
                    continue;
                }

                var stemmed = TextNormalizer.Stem(term.Normalized);
                if (haystack.Any(h => string.Equals(TextNormalizer.Stem(h), stemmed, StringComparison.Ordinal)))
                {
                    hits++;
                    continue;
                }

                if (title.Contains(term.Normalized, StringComparison.Ordinal))
                {
                    hits++;
                    continue;
                }

                // Typo tolerance, last: it is the weakest evidence and must not outrank
                // a genuine token match.
                var best = haystack.Count == 0 ? 0 : haystack.Max(h => FuzzyMatcher.Similarity(h, term.Normalized));
                if (best >= 0.75)
                {
                    fuzzyHits += best;
                }
            }

            var coverage = (hits + (fuzzyHits * 0.5)) / terms.Count;
            score += coverage * 0.45;

            // Abbreviation matches: "wsc" -> "WebSwingComponent".
            if (hits == 0 && terms.Count == 1 && terms[0].Normalized.Length >= 2)
            {
                score += FuzzyMatcher.SubsequenceScore(terms[0].Normalized, result.Title) * 0.25;
            }
        }

        // Path evidence is real but weaker than a name match.
        if (result.Subtitle is { Length: > 0 } subtitle)
        {
            var normalizedSubtitle = TextNormalizer.Normalize(subtitle);
            var pathHits = query.PositiveTokens.Count(t => normalizedSubtitle.Contains(t.Normalized, StringComparison.Ordinal));
            if (pathHits > 0 && query.PositiveTokens.Count > 0)
            {
                score += 0.10 * ((double)pathHits / query.PositiveTokens.Count);
            }
        }

        if (result.Metadata.Count > 0 && query.PositiveTokens.Count > 0)
        {
            var metadataText = TextNormalizer.Normalize(string.Join(' ', result.Metadata.Values));
            var metadataHits = query.PositiveTokens.Count(t => metadataText.Contains(t.Normalized, StringComparison.Ordinal));
            if (metadataHits > 0)
            {
                score += 0.14 * ((double)metadataHits / query.PositiveTokens.Count);
            }
        }

        return Math.Clamp(score, 0, 1);
    }

    /// <summary>
    /// How much a source is trusted for the active mode. The local index outranks remote
    /// sources except in Web mode, because a file the user actually has is nearly always
    /// the better answer.
    /// </summary>
    internal static double SourceWeight(string sourceId, SearchMode mode) => (sourceId, mode) switch
    {
        ("saved", SearchMode.Resources) => 1.00,
        ("saved", _) => 0.86,
        ("local", SearchMode.Resources) => 0.96,
        ("local", SearchMode.Web) => 0.30,
        ("local", _) => 1.00,
        ("semantic", SearchMode.Web) => 0.20,
        ("semantic", _) => 0.84,
        ("visual", SearchMode.Media) => 0.84,
        ("visual", _) => 0.72,
        ("transcript", SearchMode.Media) => 0.82,
        ("transcript", _) => 0.76,
        ("github", SearchMode.Resources) => 0.91,
        ("github", SearchMode.Code) => 0.95,
        ("github", SearchMode.Web) => 0.85,
        ("github", _) => 0.66,
        ("youtube", SearchMode.Resources) => 0.84,
        ("youtube", SearchMode.Media) => 0.90,
        ("youtube", SearchMode.Web) => 0.80,
        ("youtube", _) => 0.55,
        ("browser", SearchMode.Resources) => 0.88,
        ("browser", SearchMode.Web) => 0.92,
        ("browser", _) => 0.82,
        ("web", SearchMode.Resources) => 0.82,
        ("web", SearchMode.Web) => 0.88,
        ("web", _) => 0.58,
        _ => 0.50,
    };

    /// <summary>
    /// Recency in [0,1] with a half-life of roughly three months. Recent work is more
    /// likely to be what the user is looking for, but the curve is gentle enough that a
    /// years-old exact match still wins on text.
    /// </summary>
    internal static double RecencyScore(DateTimeOffset? modified, DateTimeOffset now)
    {
        if (modified is not { } value)
        {
            return 0.35;
        }

        var days = (now - value).TotalDays;
        if (days < 0)
        {
            // Clock skew or a file dated in the future: treat as brand new, not as ancient.
            return 1.0;
        }

        return 1.0 / (1.0 + (days / 90.0));
    }

    /// <summary>How well a result's kind fits the active mode and any explicit type filter.</summary>
    internal static double KindAffinity(ResultKind kind, SearchMode mode, SearchQuery query)
    {
        if (query.Kinds.Count > 0)
        {
            return query.Kinds.Contains(kind) ? 1.0 : 0.2;
        }

        var restricted = SearchModes.RestrictedKinds(mode);
        if (restricted is not null)
        {
            return restricted.Contains(kind) ? 1.0 : 0.15;
        }

        if (mode is SearchMode.Resources)
        {
            return kind switch
            {
                ResultKind.Resource => 1.0,
                ResultKind.Model3D or ResultKind.Archive or ResultKind.Repository or ResultKind.Project => 0.95,
                ResultKind.Video or ResultKind.WebPage or ResultKind.BrowserBookmark or ResultKind.BrowserDownload => 0.82,
                ResultKind.Document or ResultKind.Code => 0.70,
                ResultKind.BrowserHistory => 0.62,
                _ => 0.45,
            };
        }

        // In All mode, prefer things a person opens over incidental build artefacts.
        return kind switch
        {
            ResultKind.Project or ResultKind.Repository => 0.85,
            ResultKind.BrowserBookmark => 0.74,
            ResultKind.BrowserHistory or ResultKind.BrowserDownload => 0.66,
            ResultKind.Resource => 0.76,
            ResultKind.Document or ResultKind.Code or ResultKind.Model3D => 0.75,
            ResultKind.Image or ResultKind.Video or ResultKind.Audio => 0.72,
            ResultKind.Archive or ResultKind.Data => 0.60,
            ResultKind.Folder => 0.55,
            ResultKind.WebPage => 0.55,
            ResultKind.Executable or ResultKind.Font => 0.35,
            _ => 0.45,
        };
    }

    /// <summary>Signals derived from what this user has previously done.</summary>
    private double PersonalScore(SearchResult result, IReadOnlySet<string>? pinned)
    {
        double score = 0;

        if (result.IsPinned || (pinned is not null && result.Location is { } loc && pinned.Contains(loc)))
        {
            score += _weights.PinnedBonus + 0.5;
        }

        if (result.ProjectId is not null)
        {
            score += 0.3;
        }

        return Math.Clamp(score, 0, 1);
    }

    private static double ResourceAffinity(SearchResult result, SearchQuery query, SearchMode mode)
    {
        var classification = ResourceClassifier.Classify(result);
        double score = classification.Type == ResourceType.Unknown ? 0.10 : 0.42;

        if (query.ResourceFormats.Count > 0 && query.ResourceFormats.Contains(classification.Format))
        {
            score += 0.35;
        }

        if (query.ResourceTypes.Count > 0 && query.ResourceTypes.Contains(classification.Type))
        {
            score += 0.35;
        }

        if (query.ResourceAccesses.Count > 0 && query.ResourceAccesses.Contains(classification.Access))
        {
            score += 0.15;
        }

        if (result.SourceId.Equals("saved", StringComparison.OrdinalIgnoreCase))
        {
            score += 0.20;
        }

        if (result.IsPinned || result.Meta(ResultMetadataKeys.Collection) is { Length: > 0 })
        {
            score += 0.12;
        }

        if (result.Meta(ResultMetadataKeys.ArchiveMatch) is { Length: > 0 })
        {
            score += 0.12;
        }

        if (mode is SearchMode.Resources
            && classification.Format is not ResourceFormat.Unknown
            && query.PositiveTokens.Count > 0)
        {
            score += 0.08;
        }

        return Math.Clamp(score, 0, 1);
    }
}
