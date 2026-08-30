namespace Nexus.Intelligence.Providers;

using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Intelligence.Embeddings;
using Nexus.Intelligence.VectorSearch;

/// <summary>
/// The NEXUS 2.0 semantic re-ranker.
///
/// It does not embed candidates on demand: it embeds the query once and looks up the
/// persisted chunk vectors NEXUS already produced during intelligence indexing. That
/// keeps hybrid ranking cheap enough to run inside a search, and means a result can only
/// gain a semantic boost when its content was genuinely embedded.
///
/// The adjustment is deliberately bounded and additive so that it re-orders neighbours
/// of similar deterministic strength without ever overturning a strong exact match.
/// </summary>
public sealed class EmbeddingSemanticRanker : ISemanticSearchProvider
{
    /// <summary>Largest score a semantic match may add to a deterministic result.</summary>
    public const double MaximumAdjustment = 1.0;

    private const string Module = "semantic";

    /// <summary>Time budget for one semantic scoring pass inside a search.</summary>
    private static readonly TimeSpan ScoringTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// How long a failed runtime stays written off. Without this, an offline Ollama would
    /// cost every keystroke a connection attempt.
    /// </summary>
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromSeconds(30);

    private readonly ISettingsService _settings;
    private readonly ITextEmbeddingService _embeddings;
    private readonly IIntelligenceVectorStore _vectors;
    private readonly ILogger<EmbeddingSemanticRanker> _logger;

    private volatile string _statusMessage = "Semantic ranking has not been checked yet.";
    private long _unavailableUntilTicks;

    /// <summary>Creates the ranker.</summary>
    public EmbeddingSemanticRanker(
        ISettingsService settings,
        ITextEmbeddingService embeddings,
        IIntelligenceVectorStore vectors,
        ILogger<EmbeddingSemanticRanker> logger)
    {
        _settings = settings;
        _embeddings = embeddings;
        _vectors = vectors;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsAvailable
    {
        get
        {
            var intelligence = _settings.Current.Intelligence;
            if (!intelligence.Enabled)
            {
                _statusMessage = "Local intelligence is turned off.";
                return false;
            }

            if (!intelligence.SemanticSearch.Enabled)
            {
                _statusMessage = "Semantic search is turned off.";
                return false;
            }

            return DateTimeOffset.UtcNow.UtcTicks >= Interlocked.Read(ref _unavailableUntilTicks);
        }
    }

    /// <inheritdoc />
    public string StatusMessage => _statusMessage;

    /// <inheritdoc />
    public async Task<IReadOnlyList<double>> ScoreAsync(
        SearchQuery query,
        IReadOnlyList<SearchResult> candidates,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(candidates);

        if (candidates.Count == 0 || !IsAvailable)
        {
            return [];
        }

        var queryText = query.PositiveText;
        if (string.IsNullOrWhiteSpace(queryText) || query.PositiveTokens.Count == 0)
        {
            return [];
        }

        // Only local file results carry stored vectors; anything else keeps its
        // deterministic score, which is what the caller expects for a zero adjustment.
        var paths = candidates
            .Where(candidate => candidate.Location is { Length: > 0 } && ResultKinds.IsLocalFileSystem(candidate.Kind))
            .Select(candidate => candidate.Location!)
            .ToList();

        if (paths.Count == 0)
        {
            return [];
        }

        // Scoring runs inside a live search, so it gets its own budget: a slow local
        // runtime degrades to the deterministic order instead of stalling results.
        using var budget = new CancellationTokenSource(ScoringTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);

        try
        {
            var queryEmbedding = await _embeddings.EmbedAsync(queryText, linked.Token);
            var scores = await _vectors.ScorePathsAsync(
                Module,
                _embeddings.ModelId,
                _embeddings.ModelVersion,
                queryEmbedding,
                paths,
                linked.Token);

            if (scores.Count == 0)
            {
                _statusMessage = "No embedded content matched these results yet.";
                return [];
            }

            var floor = _settings.Current.Intelligence.SemanticSearch.MinimumSimilarity;
            var adjustments = new double[candidates.Count];
            var applied = 0;

            for (var i = 0; i < candidates.Count; i++)
            {
                var location = candidates[i].Location;
                if (location is not { Length: > 0 }
                    || !scores.TryGetValue(location, out var similarity)
                    || similarity < floor)
                {
                    continue;
                }

                adjustments[i] = Normalize(similarity, floor);
                applied++;
            }

            _statusMessage = applied == 0
                ? "No embedded content matched these results yet."
                : $"Semantic ranking applied to {applied:N0} of {candidates.Count:N0} results.";

            return applied == 0 ? [] : adjustments;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            MarkUnavailable($"Semantic ranking exceeded its {ScoringTimeout.TotalSeconds:N0}s budget.");
            return [];
        }
        catch (Exception ex)
        {
            // Ranking is an enhancement. A failure here must leave the deterministic
            // ordering intact rather than fail the search.
            _logger.LogWarning(ex, "Semantic re-ranking could not run.");
            MarkUnavailable("Semantic ranking is temporarily unavailable.");
            return [];
        }
    }

    private void MarkUnavailable(string message)
    {
        _statusMessage = message;
        Interlocked.Exchange(ref _unavailableUntilTicks, (DateTimeOffset.UtcNow + FailureCooldown).UtcTicks);
    }

    /// <summary>Maps a cosine similarity above the configured floor onto [0,1].</summary>
    private static double Normalize(double similarity, double floor)
    {
        var span = Math.Max(0.05, 1.0 - floor);
        return Math.Clamp((similarity - floor) / span, 0, MaximumAdjustment);
    }
}
