namespace Nexus.Search;

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;

/// <summary>A partial search result delivered as one provider finishes.</summary>
/// <param name="RequestId">Correlates with the originating request.</param>
/// <param name="Provider">The provider that just completed.</param>
/// <param name="Merged">Every result gathered so far, ranked and de-duplicated.</param>
/// <param name="IsComplete">True when every provider has reported.</param>
public sealed record SearchProgress(
    Guid RequestId,
    ProviderResponse Provider,
    IReadOnlyList<SearchResult> Merged,
    bool IsComplete);

/// <summary>Runs a search across providers, then ranks and de-duplicates the union.</summary>
public interface ISearchOrchestrator
{
    /// <summary>Providers currently registered, in display order.</summary>
    IReadOnlyList<ISearchProvider> Providers { get; }

    /// <summary>
    /// Executes a search, yielding a snapshot each time a provider reports. Local results
    /// therefore appear immediately rather than waiting on the slowest network source.
    /// </summary>
    IAsyncEnumerable<SearchProgress> SearchAsync(SearchRequest request, CancellationToken cancellationToken);

    /// <summary>Executes a search and returns only the final response.</summary>
    Task<SearchResponse> SearchOnceAsync(SearchRequest request, CancellationToken cancellationToken);

    /// <summary>Re-evaluates every provider's credentials and connectivity.</summary>
    Task RefreshProvidersAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The default orchestrator. Every provider runs concurrently behind its own timeout and
/// its own exception boundary, so a provider that throws, hangs or floods can only affect
/// its own entry in <see cref="SearchResponse.Providers"/>.
/// </summary>
public sealed class SearchOrchestrator : ISearchOrchestrator
{
    /// <summary>
    /// How much a perfect semantic match may add to a deterministic score. Chosen so it
    /// can reorder comparable results but never outrank an exact filename hit.
    /// </summary>
    public const double SemanticWeight = 0.18;

    private readonly IReadOnlyList<ISearchProvider> _providers;
    private readonly RelevanceRanker _ranker;
    private readonly ISemanticSearchProvider _semantic;
    private readonly ILogger<SearchOrchestrator> _logger;

    /// <summary>Creates an orchestrator over a fixed provider set.</summary>
    public SearchOrchestrator(
        IEnumerable<ISearchProvider> providers,
        RelevanceRanker ranker,
        ISemanticSearchProvider semantic,
        ILogger<SearchOrchestrator> logger)
    {
        _providers = [.. providers];
        _ranker = ranker;
        _semantic = semantic;
        _logger = logger;
    }

    /// <inheritdoc />
    public IReadOnlyList<ISearchProvider> Providers => _providers;

    /// <summary>
    /// Locations the user has pinned. Set by the application before each search so pinned
    /// results rank above equivalents.
    /// </summary>
    public IReadOnlySet<string> PinnedLocations { get; set; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when duplicate collapsing is active.</summary>
    public bool CollapseDuplicates { get; set; } = true;

    /// <inheritdoc />
    public async IAsyncEnumerable<SearchProgress> SearchAsync(
        SearchRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = ApplyModeOverride(request);

        var selected = _providers.Where(p => ShouldRun(p, request)).ToList();
        if (selected.Count == 0)
        {
            yield break;
        }

        var stopwatch = Stopwatch.StartNew();
        var collected = new List<SearchResult>();
        var completed = 0;

        var running = selected.ToDictionary(
            provider => RunProviderAsync(provider, request, cancellationToken),
            provider => provider);

        var pending = new HashSet<Task<ProviderResponse>>(running.Keys);

        while (pending.Count > 0)
        {
            var finished = await Task.WhenAny(pending);
            pending.Remove(finished);
            completed++;

            // RunProviderAsync never faults: it converts every failure into a response.
            var response = await finished;
            collected.AddRange(response.Results);

            var isComplete = completed == selected.Count;

            // Semantic re-ranking costs a model call, so intermediate snapshots stay
            // deterministic and only the settled result set is re-ranked.
            var merged = await FinalizeAsync(collected, request, isComplete, cancellationToken);

            yield return new SearchProgress(
                request.RequestId,
                response,
                merged.Results,
                isComplete);
        }

        stopwatch.Stop();
        _logger.LogDebug(
            "Search {RequestId} finished across {Count} providers in {Elapsed}ms.",
            request.RequestId, selected.Count, stopwatch.ElapsedMilliseconds);
    }

    /// <inheritdoc />
    public async Task<SearchResponse> SearchOnceAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = ApplyModeOverride(request);

        var stopwatch = Stopwatch.StartNew();
        var selected = _providers.Where(p => ShouldRun(p, request)).ToList();

        var responses = selected.Count == 0
            ? []
            : await Task.WhenAll(selected.Select(p => RunProviderAsync(p, request, cancellationToken)));

        var all = responses.SelectMany(r => r.Results).ToList();
        var merged = await FinalizeAsync(all, request, applySemantic: true, cancellationToken);
        stopwatch.Stop();

        return new SearchResponse
        {
            RequestId = request.RequestId,
            Request = request,
            Results = merged.Results,
            Providers = responses,
            Elapsed = stopwatch.Elapsed,
            DuplicatesCollapsed = merged.Collapsed,
        };
    }

    /// <inheritdoc />
    public async Task RefreshProvidersAsync(CancellationToken cancellationToken)
    {
        foreach (var provider in _providers)
        {
            try
            {
                await provider.RefreshStatusAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A provider that cannot even report its own status must not stop the others.
                _logger.LogWarning(ex, "Provider {Provider} failed to refresh its status.", provider.Descriptor.Id);
            }
        }
    }

    private bool ShouldRun(ISearchProvider provider, SearchRequest request)
    {
        if (request.ExcludedSources.Contains(provider.Descriptor.Id))
        {
            return false;
        }

        // An explicit `source:` filter is authoritative over mode defaults.
        if (request.Query.Sources.Count > 0 && !request.Query.Sources.Contains(provider.Descriptor.Id))
        {
            return false;
        }

        if (provider.Descriptor.IsRemote)
        {
            if (request.IsOffline || !SearchModes.AllowsRemote(request.Mode))
            {
                return false;
            }
        }
        else if (!SearchModes.AllowsLocal(request.Mode)
                 && request.Query.Sources.Count == 0
                 && !string.Equals(provider.Descriptor.Id, "browser", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return provider.CanHandle(request);
    }

    /// <summary>
    /// Runs one provider under its own timeout. Returns a response in every case: this
    /// method is the exception boundary that makes provider isolation real.
    /// </summary>
    private async Task<ProviderResponse> RunProviderAsync(
        ISearchProvider provider, SearchRequest request, CancellationToken cancellationToken)
    {
        var id = provider.Descriptor.Id;
        var name = provider.Descriptor.DisplayName;
        var stopwatch = Stopwatch.StartNew();

        using var timeout = new CancellationTokenSource(request.ProviderTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        try
        {
            var response = await provider.SearchAsync(request, linked.Token);
            stopwatch.Stop();
            return response with { Elapsed = stopwatch.Elapsed };
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Provider {Provider} exceeded its {Timeout}s budget.", id, request.ProviderTimeout.TotalSeconds);
            return ProviderResponse.Empty(id, name, ProviderOutcome.TimedOut,
                $"{name} took too long to respond.");
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query. Expected, and not worth a log entry.
            return ProviderResponse.Empty(id, name, ProviderOutcome.Cancelled);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Provider {Provider} failed.", id);
            return ProviderResponse.Empty(id, name, ProviderOutcome.Failed,
                $"{name} is temporarily unavailable.", ex.Message);
        }
    }

    /// <summary>A finalized result set and how many duplicates were folded into it.</summary>
    private readonly record struct FinalizedResults(IReadOnlyList<SearchResult> Results, int Collapsed);

    /// <summary>
    /// Ranks, optionally semantically re-ranks, de-duplicates and truncates the union of
    /// every provider's output.
    /// </summary>
    private async Task<FinalizedResults> FinalizeAsync(
        IReadOnlyList<SearchResult> results,
        SearchRequest request,
        bool applySemantic,
        CancellationToken cancellationToken)
    {
        if (results.Count == 0)
        {
            return new FinalizedResults([], 0);
        }

        var prepared = results.Select(ResourceClassifier.Enrich).ToList();
        if (request.Mode is SearchMode.Resources || request.Query.HasResourceFilters)
        {
            prepared = [.. prepared.Where(result => ResourceClassifier.MatchesFilters(result, request.Query))];
        }

        var ranked = _ranker.Rank(prepared, request.Query, request.Mode, PinnedLocations);

        if (applySemantic && _semantic.IsAvailable)
        {
            ranked = await ApplySemanticAdjustmentAsync(ranked, request, cancellationToken);
        }

        var collapsed = 0;
        if (CollapseDuplicates)
        {
            var deduplicated = DuplicateDetector.Collapse(ranked);
            collapsed = deduplicated.Collapsed;
            ranked = deduplicated.Results;
        }

        return new FinalizedResults(
            ranked.Count > request.MaxTotalResults ? [.. ranked.Take(request.MaxTotalResults)] : ranked,
            collapsed);
    }

    /// <summary>
    /// Blends the semantic score into the deterministic score.
    ///
    /// The weight is deliberately small: an exact filename match scores far above a
    /// merely related document, and <see cref="SemanticWeight"/> is not large enough to
    /// close that gap. Semantic evidence therefore separates results the deterministic
    /// ranker considered near-equivalent, which is exactly what hybrid search is for.
    /// </summary>
    private async Task<IReadOnlyList<SearchResult>> ApplySemanticAdjustmentAsync(
        IReadOnlyList<SearchResult> ranked,
        SearchRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var scores = await _semantic.ScoreAsync(request.Query, ranked, cancellationToken);
            if (scores.Count != ranked.Count)
            {
                return ranked;
            }

            return [.. ranked
                .Select((result, i) => scores[i] <= 0
                    ? result
                    : result with
                    {
                        FinalScore = result.FinalScore + (scores[i] * SemanticWeight),
                        SemanticScore = scores[i],
                    })
                .OrderByDescending(r => r.FinalScore)];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Semantic re-ranking failed; using deterministic order.");
            return ranked;
        }
    }

    private static SearchRequest ApplyModeOverride(SearchRequest request) =>
        request.Query.ModeOverride is { } mode && mode != request.Mode
            ? request with { Mode = mode }
            : request;
}
