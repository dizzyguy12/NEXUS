namespace Nexus.Core.Query;

using Nexus.Core.Model;

/// <summary>
/// A parsed query plus the runtime context it must execute in. Providers receive this
/// and nothing else, which keeps them independent of the UI and of one another.
/// </summary>
public sealed record SearchRequest
{
    /// <summary>Identifies this execution; correlates logs, caches and streamed batches.</summary>
    public Guid RequestId { get; init; } = Guid.NewGuid();

    /// <summary>The parsed query.</summary>
    public required SearchQuery Query { get; init; }

    /// <summary>The active search mode.</summary>
    public SearchMode Mode { get; init; } = SearchMode.All;

    /// <summary>Maximum results a single provider should return.</summary>
    public int MaxResultsPerProvider { get; init; } = 100;

    /// <summary>Maximum results the orchestrator will keep after ranking.</summary>
    public int MaxTotalResults { get; init; } = 400;

    /// <summary>
    /// True for the debounced keystroke pass. Providers that cost money, quota or
    /// latency skip interactive passes and only run on an explicit commit.
    /// </summary>
    public bool IsInteractive { get; init; }

    /// <summary>True when the network is believed to be unavailable.</summary>
    public bool IsOffline { get; init; }

    /// <summary>Per-provider budget. A provider exceeding it is cancelled and reported as timed out.</summary>
    public TimeSpan ProviderTimeout { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>Providers explicitly disabled for this request by the filter panel.</summary>
    public IReadOnlySet<string> ExcludedSources { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Terminal state of one provider within a search.</summary>
public enum ProviderOutcome
{
    /// <summary>Returned normally.</summary>
    Succeeded = 0,

    /// <summary>Returned normally but with no matches.</summary>
    NoResults,

    /// <summary>Skipped because it is disabled, unconfigured or not applicable to the mode.</summary>
    Skipped,

    /// <summary>Skipped because the machine is offline.</summary>
    Offline,

    /// <summary>Exceeded its time budget.</summary>
    TimedOut,

    /// <summary>Cancelled because a newer query superseded this one.</summary>
    Cancelled,

    /// <summary>The provider's credentials are missing or rejected.</summary>
    Unauthorized,

    /// <summary>The provider signalled that its quota is exhausted.</summary>
    RateLimited,

    /// <summary>Any other failure. The technical detail goes to the log, not the UI.</summary>
    Failed,
}

/// <summary>What one provider contributed to a search, including why it contributed nothing.</summary>
/// <param name="SourceId">Provider identifier.</param>
/// <param name="SourceName">Provider display name.</param>
/// <param name="Outcome">Terminal state.</param>
/// <param name="Results">Results the provider produced.</param>
/// <param name="Elapsed">Wall-clock duration.</param>
/// <param name="UserMessage">Plain-language explanation shown in the UI. Never a stack trace.</param>
/// <param name="Detail">Technical detail, surfaced only behind an explicit "details" affordance.</param>
public sealed record ProviderResponse(
    string SourceId,
    string SourceName,
    ProviderOutcome Outcome,
    IReadOnlyList<SearchResult> Results,
    TimeSpan Elapsed,
    string? UserMessage = null,
    string? Detail = null)
{
    /// <summary>True when the provider ran and produced at least one result.</summary>
    public bool HasResults => Results.Count > 0;

    /// <summary>Builds a successful response.</summary>
    public static ProviderResponse Success(string id, string name, IReadOnlyList<SearchResult> results, TimeSpan elapsed) =>
        new(id, name, results.Count == 0 ? ProviderOutcome.NoResults : ProviderOutcome.Succeeded, results, elapsed);

    /// <summary>Builds a response for a provider that produced nothing and explains why.</summary>
    public static ProviderResponse Empty(string id, string name, ProviderOutcome outcome, string? userMessage = null, string? detail = null) =>
        new(id, name, outcome, [], TimeSpan.Zero, userMessage, detail);
}

/// <summary>The complete outcome of one search, after ranking and de-duplication.</summary>
public sealed record SearchResponse
{
    /// <summary>Correlates with <see cref="SearchRequest.RequestId"/>.</summary>
    public required Guid RequestId { get; init; }

    /// <summary>The request that produced this response.</summary>
    public required SearchRequest Request { get; init; }

    /// <summary>Ranked, de-duplicated results.</summary>
    public IReadOnlyList<SearchResult> Results { get; init; } = [];

    /// <summary>Per-provider outcomes, including failures and skips.</summary>
    public IReadOnlyList<ProviderResponse> Providers { get; init; } = [];

    /// <summary>Total wall-clock duration of the orchestrated search.</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>Number of results discarded as duplicates.</summary>
    public int DuplicatesCollapsed { get; init; }

    /// <summary>True when at least one provider failed, timed out or was rate limited.</summary>
    public bool HasDegradedSources => Providers.Any(p =>
        p.Outcome is ProviderOutcome.Failed or ProviderOutcome.TimedOut
            or ProviderOutcome.RateLimited or ProviderOutcome.Unauthorized);
}
