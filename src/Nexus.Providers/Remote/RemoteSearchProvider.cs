namespace Nexus.Providers.Remote;

using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Storage;

/// <summary>
/// Shared behaviour for every network-backed provider: credential checks, caching,
/// rate-limit handling and translation of HTTP failures into plain-language status.
///
/// Concrete providers implement only <see cref="ExecuteAsync"/>. Everything that must be
/// consistent across sources — never leaking a stack trace to the UI, never retrying
/// forever, never spending quota on a query that is already cached — lives here.
/// </summary>
public abstract class RemoteSearchProvider : ISearchProvider
{
    private readonly IProviderCache _cache;
    private readonly ILogger _logger;
    private ProviderStatus _status;
    private DateTimeOffset? _rateLimitedUntil;

    /// <summary>Creates the provider.</summary>
    protected RemoteSearchProvider(IProviderCache cache, ILogger logger)
    {
        _cache = cache;
        _logger = logger;
        _status = new ProviderStatus(ProviderHealth.NotConfigured, "Not configured");
    }

    /// <inheritdoc />
    public abstract ProviderDescriptor Descriptor { get; }

    /// <inheritdoc />
    public ProviderStatus Status => _status;

    /// <summary>How long a cached response for this provider stays valid.</summary>
    public TimeSpan CacheLifetime { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>Whether the user has enabled this provider.</summary>
    protected abstract bool IsEnabled { get; }

    /// <summary>Whether the credentials this provider needs are present.</summary>
    protected abstract bool HasCredentials { get; }

    /// <summary>Logger for the concrete provider.</summary>
    protected ILogger Logger => _logger;

    /// <summary>Current status for derived providers that perform richer refresh checks.</summary>
    protected ProviderStatus CurrentStatus => _status;

    /// <summary>Replaces the current status from a derived provider.</summary>
    protected void SetStatus(ProviderStatus status) => _status = status;

    /// <summary>Performs the actual search. Failures should be thrown; the base class translates them.</summary>
    protected abstract Task<IReadOnlyList<Nexus.Core.Model.SearchResult>> ExecuteAsync(
        SearchRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// A stable key describing exactly what this request asks for. Two requests sharing a
    /// key must be interchangeable, or the cache would return the wrong results.
    /// </summary>
    protected abstract string BuildCacheKey(SearchRequest request);

    /// <inheritdoc />
    public virtual bool CanHandle(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Query.IsEmpty || request.IsOffline || !IsEnabled || !HasCredentials)
        {
            return false;
        }

        // Filter-only queries such as `size:>1gb` mean nothing to a remote index.
        if (request.Query.PositiveTokens.Count == 0)
        {
            return false;
        }

        // Interactive keystrokes never spend quota unless the user explicitly asked for
        // live remote search; a committed query always may.
        return !request.IsInteractive || SearchRemoteWhileTyping;
    }

    /// <summary>When true, this provider also runs on debounced keystrokes.</summary>
    public bool SearchRemoteWhileTyping { get; set; }

    /// <inheritdoc />
    public async Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var id = Descriptor.Id;
        var name = Descriptor.DisplayName;
        var stopwatch = Stopwatch.StartNew();

        if (_rateLimitedUntil is { } until && DateTimeOffset.UtcNow < until)
        {
            // Respect a quota window instead of hammering the API until it bans us.
            return ProviderResponse.Empty(id, name, ProviderOutcome.RateLimited,
                $"{name} rate limit resets {FormatRelative(until)}.");
        }

        var cacheKey = BuildCacheKey(request);

        try
        {
            var cached = await _cache.GetAsync(id, cacheKey, cancellationToken);
            if (cached is not null
                && ProviderSerialization.TryDeserialize(cached, out var cachedResults))
            {
                stopwatch.Stop();
                MarkSuccess();
                return ProviderResponse.Success(id, name, cachedResults, stopwatch.Elapsed);
            }

            var results = await ExecuteAsync(request, cancellationToken);
            stopwatch.Stop();

            MarkSuccess();
            _rateLimitedUntil = null;

            if (results.Count > 0)
            {
                await _cache.SetAsync(
                    id, cacheKey, ProviderSerialization.Serialize(results), CacheLifetime, cancellationToken);
            }

            return ProviderResponse.Success(id, name, results, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (RemoteProviderException ex)
        {
            stopwatch.Stop();
            return HandleFailure(ex.StatusCode, ex.Message, ex, stopwatch.Elapsed);
        }
        catch (HttpRequestException ex)
        {
            stopwatch.Stop();
            return HandleFailure(ex.StatusCode, ex.Message, ex, stopwatch.Elapsed);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex, "{Provider} search failed.", id);
            _status = new ProviderStatus(ProviderHealth.Error,
                $"{name} is temporarily unavailable.", _status.LastSuccessUtc, DateTimeOffset.UtcNow, ex.Message);

            return ProviderResponse.Empty(id, name, ProviderOutcome.Failed,
                $"{name} is temporarily unavailable.", ex.Message);
        }
    }

    /// <summary>
    /// Translates an HTTP failure into a user-facing outcome. The technical detail only
    /// ever reaches the log and the optional "details" affordance — never the result list.
    /// </summary>
    private ProviderResponse HandleFailure(
        HttpStatusCode? statusCode, string detail, Exception exception, TimeSpan elapsed)
    {
        var id = Descriptor.Id;
        var name = Descriptor.DisplayName;

        switch (statusCode)
        {
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                _logger.LogWarning("{Provider} rejected the supplied credentials.", id);
                _status = new ProviderStatus(ProviderHealth.Unauthorized,
                    $"{name} rejected the saved credentials.", _status.LastSuccessUtc, DateTimeOffset.UtcNow, detail);
                return ProviderResponse.Empty(id, name, ProviderOutcome.Unauthorized,
                    $"{name} rejected the saved credentials. Check them in Settings → Providers.", detail);

            case HttpStatusCode.TooManyRequests:
                _rateLimitedUntil = DateTimeOffset.UtcNow.AddMinutes(5);
                _logger.LogWarning("{Provider} reported a rate limit.", id);
                _status = new ProviderStatus(ProviderHealth.RateLimited,
                    $"{name} rate limit reached.", _status.LastSuccessUtc, DateTimeOffset.UtcNow, detail);
                return ProviderResponse.Empty(id, name, ProviderOutcome.RateLimited,
                    $"{name} rate limit reached. Results will return shortly.", detail);

            default:
                _logger.LogWarning(exception, "{Provider} request failed with {Status}.", id, statusCode);
                _status = new ProviderStatus(ProviderHealth.Error,
                    $"{name} is temporarily unavailable.", _status.LastSuccessUtc, DateTimeOffset.UtcNow, detail);
                return ProviderResponse.Empty(id, name, ProviderOutcome.Failed,
                    $"{name} is temporarily unavailable.", detail);
        }
    }

    private void MarkSuccess() =>
        _status = new ProviderStatus(ProviderHealth.Ready, "Connected", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    /// <inheritdoc />
    public virtual Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        _status = !IsEnabled
            ? new ProviderStatus(ProviderHealth.Disabled, "Disabled")
            : !HasCredentials
                ? new ProviderStatus(ProviderHealth.NotConfigured, MissingCredentialMessage)
                : _rateLimitedUntil is { } until && DateTimeOffset.UtcNow < until
                    ? new ProviderStatus(ProviderHealth.RateLimited, $"Rate limited until {FormatRelative(until)}")
                    : new ProviderStatus(ProviderHealth.Ready, "Ready", _status.LastSuccessUtc, _status.LastAttemptUtc);

        return Task.CompletedTask;
    }

    /// <summary>Message shown when credentials are missing. Overridden to name the specific key.</summary>
    protected virtual string MissingCredentialMessage => "Not configured";

    /// <summary>Marks this provider rate limited until a given instant.</summary>
    protected void SetRateLimited(DateTimeOffset until) => _rateLimitedUntil = until;

    private static string FormatRelative(DateTimeOffset instant)
    {
        var span = instant - DateTimeOffset.UtcNow;
        return span.TotalMinutes < 1 ? "in under a minute" : $"in {(int)span.TotalMinutes} min";
    }

    /// <summary>Produces a short, stable hash of a cache key's variable parts.</summary>
    protected static string HashKey(params string?[] parts)
    {
        var joined = string.Join('', parts.Select(p => p ?? string.Empty));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes.AsSpan(0, 12)).ToLowerInvariant();
    }
}

/// <summary>A provider failure that already carries an HTTP status code.</summary>
public sealed class RemoteProviderException : Exception
{
    /// <summary>Creates the exception.</summary>
    public RemoteProviderException(HttpStatusCode? statusCode, string message) : base(message) =>
        StatusCode = statusCode;

    /// <summary>Creates the exception with an inner cause.</summary>
    public RemoteProviderException(HttpStatusCode? statusCode, string message, Exception inner)
        : base(message, inner) => StatusCode = statusCode;

    /// <summary>Creates the exception with no detail.</summary>
    public RemoteProviderException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public RemoteProviderException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner cause.</summary>
    public RemoteProviderException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>The HTTP status that caused the failure, when there was one.</summary>
    public HttpStatusCode? StatusCode { get; }
}
