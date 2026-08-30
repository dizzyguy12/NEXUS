namespace Nexus.Core.Providers;

using Nexus.Core.Model;
using Nexus.Core.Query;

/// <summary>Operational state of a provider, independent of any single search.</summary>
public enum ProviderHealth
{
    /// <summary>Ready to serve queries.</summary>
    Ready = 0,

    /// <summary>Turned off by the user.</summary>
    Disabled,

    /// <summary>Requires credentials that have not been supplied.</summary>
    NotConfigured,

    /// <summary>Configured but the network is unavailable.</summary>
    Offline,

    /// <summary>Quota exhausted; will recover on its own.</summary>
    RateLimited,

    /// <summary>Supplied credentials were rejected.</summary>
    Unauthorized,

    /// <summary>Last attempt failed for another reason.</summary>
    Error,
}

/// <summary>A point-in-time snapshot of provider state, shown on the Sources screen.</summary>
/// <param name="Health">Current operational state.</param>
/// <param name="Message">Short plain-language status line.</param>
/// <param name="LastSuccessUtc">When this provider last returned results.</param>
/// <param name="LastAttemptUtc">When this provider was last consulted.</param>
/// <param name="LastErrorDetail">Technical detail of the last failure, for diagnostics only.</param>
public sealed record ProviderStatus(
    ProviderHealth Health,
    string Message,
    DateTimeOffset? LastSuccessUtc = null,
    DateTimeOffset? LastAttemptUtc = null,
    string? LastErrorDetail = null)
{
    /// <summary>True when a search may be dispatched to this provider.</summary>
    public bool CanSearch => Health is ProviderHealth.Ready or ProviderHealth.RateLimited;
}

/// <summary>Static description of a provider, safe to read on the UI thread.</summary>
/// <param name="Id">Stable identifier used in <c>source:</c> operators and settings.</param>
/// <param name="DisplayName">Name shown to the user.</param>
/// <param name="Description">One-line explanation of what this source covers.</param>
/// <param name="IsRemote">True when the provider requires network access.</param>
/// <param name="RequiresCredentials">True when the provider cannot work without a key or token.</param>
/// <param name="SupportedKinds">Result kinds the provider can produce.</param>
public sealed record ProviderDescriptor(
    string Id,
    string DisplayName,
    string Description,
    bool IsRemote,
    bool RequiresCredentials,
    IReadOnlySet<ResultKind> SupportedKinds);

/// <summary>
/// One searchable source. Providers are fully isolated: the orchestrator gives each one
/// a request and a cancellation token, and a provider that throws, hangs or returns
/// nonsense can only affect its own <see cref="ProviderResponse"/>.
/// </summary>
public interface ISearchProvider
{
    /// <summary>Static description of this provider.</summary>
    ProviderDescriptor Descriptor { get; }

    /// <summary>Current operational state.</summary>
    ProviderStatus Status { get; }

    /// <summary>
    /// True when this provider should participate in the given request. Implementations
    /// consider their own enablement, credentials, the search mode and the query's
    /// <c>source:</c> filter.
    /// </summary>
    bool CanHandle(SearchRequest request);

    /// <summary>
    /// Executes the search. Implementations must honour <paramref name="cancellationToken"/>
    /// and must not throw for ordinary failures: they report them through the returned
    /// <see cref="ProviderResponse"/> so that one broken source never fails a search.
    /// </summary>
    Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Re-evaluates credentials and connectivity. Called on startup, after settings change
    /// and from the Sources screen's refresh action.
    /// </summary>
    Task RefreshStatusAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Optional semantic re-ranker applied to an already-ranked deterministic result set.
///
/// NEXUS never depends on this being present. Releases below 2.0, and 2.0 builds with
/// local intelligence turned off or its runtime unavailable, report
/// <see cref="IsAvailable"/> as false and the search pipeline uses the deterministic
/// ordering unchanged.
/// </summary>
public interface ISemanticSearchProvider
{
    /// <summary>
    /// True only when a real local model can score right now. Callers must skip semantic
    /// adjustment entirely when this is false rather than treating an empty score list as
    /// a neutral result.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>Short plain-language reason shown in diagnostics when scoring is unavailable.</summary>
    string StatusMessage { get; }

    /// <summary>
    /// Returns an additive relevance adjustment in the range [0,1] per candidate, in the
    /// same order as <paramref name="candidates"/>, or an empty list when no adjustment
    /// can be made. Implementations must not throw for ordinary runtime failures.
    /// </summary>
    Task<IReadOnlyList<double>> ScoreAsync(
        SearchQuery query,
        IReadOnlyList<SearchResult> candidates,
        CancellationToken cancellationToken);
}

/// <summary>
/// The semantic ranker used by releases that do not ship local intelligence. It reports
/// itself unavailable and is never consulted; it exists so the pipeline has one shape
/// across releases instead of a null check at every call site.
/// </summary>
public sealed class UnavailableSemanticSearchProvider : ISemanticSearchProvider
{
    /// <summary>The single shared instance.</summary>
    public static UnavailableSemanticSearchProvider Instance { get; } = new();

    private UnavailableSemanticSearchProvider()
    {
    }

    /// <inheritdoc />
    public bool IsAvailable => false;

    /// <inheritdoc />
    public string StatusMessage => "Semantic ranking is not part of this release.";

    /// <inheritdoc />
    public Task<IReadOnlyList<double>> ScoreAsync(
        SearchQuery query,
        IReadOnlyList<SearchResult> candidates,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<double>>([]);
}
