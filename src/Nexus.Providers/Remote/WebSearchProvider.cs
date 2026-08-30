namespace Nexus.Providers.Remote;

using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Security;
using Nexus.Core.Settings;
using Nexus.Storage;

/// <summary>Outcome of a real request to a candidate SearXNG endpoint.</summary>
/// <param name="IsHealthy">True only when the endpoint returned valid SearXNG JSON.</param>
/// <param name="Message">Short plain-language status shown to the user.</param>
/// <param name="Detail">Technical detail, shown only under technical details.</param>
public sealed record SearXngProbeResult(bool IsHealthy, string Message, string? Detail);

/// <summary>
/// General web search through a configurable, documented API.
///
/// NEXUS deliberately does not scrape a search engine's HTML: that breaks without warning
/// and violates terms of service. Instead the user picks a backend they have a key for,
/// and the provider adapts its response into normalized results. Adding another backend
/// means adding one branch to <see cref="ExecuteAsync"/> and one parser.
/// </summary>
public sealed class WebSearchProvider : RemoteSearchProvider
{
    /// <summary>Provider identifier used by <c>source:web</c>.</summary>
    public const string ProviderId = "web";

    /// <summary>Budget for one health check. Setup UI waits on this, so it stays short.</summary>
    private static readonly TimeSpan HealthCheckTimeout = TimeSpan.FromSeconds(8);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISettingsService _settings;
    private readonly ISecretStore _secrets;

    /// <summary>Creates the provider.</summary>
    public WebSearchProvider(
        IHttpClientFactory httpClientFactory,
        ISettingsService settings,
        ISecretStore secrets,
        IProviderCache cache,
        ILogger<WebSearchProvider> logger)
        : base(cache, logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
        _secrets = secrets;
    }

    /// <inheritdoc />
    public override ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Web",
        "General web results from the search backend you configured.",
        IsRemote: true,
        RequiresCredentials: false,
        SupportedKinds: new HashSet<ResultKind> { ResultKind.WebPage });

    /// <inheritdoc />
    protected override bool IsEnabled =>
        _settings.Current.Providers.Web.Enabled
        && _settings.Current.Providers.WebBackend != WebSearchBackend.None;

    /// <inheritdoc />
    protected override bool HasCredentials => Backend switch
    {
        WebSearchBackend.Brave => !string.IsNullOrWhiteSpace(_secrets.Get(SecretKeys.BraveApiKey)),
        WebSearchBackend.GoogleProgrammableSearch =>
            !string.IsNullOrWhiteSpace(_secrets.Get(SecretKeys.GoogleApiKey))
            && !string.IsNullOrWhiteSpace(SearchEngineId),
        WebSearchBackend.SearXng => !string.IsNullOrWhiteSpace(SearXngEndpoint),
        _ => false,
    };

    /// <inheritdoc />
    protected override string MissingCredentialMessage => Backend switch
    {
        WebSearchBackend.None => "Choose a web search backend",
        WebSearchBackend.Brave => "Brave Search API key required",
        WebSearchBackend.GoogleProgrammableSearch => "Google API key and search engine ID required",
        WebSearchBackend.SearXng => "SearXNG endpoint required",
        _ => "Not configured",
    };

    private WebSearchBackend Backend => _settings.Current.Providers.WebBackend;

    /// <summary>Google Programmable Search engine id. Not a secret, so it lives in settings.</summary>
    private string? SearchEngineId =>
        _settings.Current.Providers.Web.Options.TryGetValue("searchEngineId", out var value) ? value : null;

    /// <summary>SearXNG base URL. Defaults to the local Docker helper endpoint.</summary>
    private string SearXngEndpoint =>
        _settings.Current.Providers.Web.Options.TryGetValue("searxngEndpoint", out var value)
            && !string.IsNullOrWhiteSpace(value)
            ? value.TrimEnd('/')
            : "http://localhost:8888";

    /// <inheritdoc />
    public override bool CanHandle(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Query.Kinds.Count > 0 && !request.Query.Kinds.Contains(ResultKind.WebPage))
        {
            return false;
        }

        return base.CanHandle(request);
    }

    /// <inheritdoc />
    public override async Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        if (Backend != WebSearchBackend.SearXng)
        {
            await base.RefreshStatusAsync(cancellationToken);
            return;
        }

        if (!IsEnabled)
        {
            SetStatus(new ProviderStatus(ProviderHealth.Disabled, "Disabled"));
            return;
        }

        if (!HasCredentials)
        {
            SetStatus(new ProviderStatus(ProviderHealth.NotConfigured, MissingCredentialMessage));
            return;
        }

        using var client = _httpClientFactory.CreateClient(ProviderId);
        var probe = await ProbeSearXngAsync(SearXngEndpoint, client, cancellationToken);

        SetStatus(probe.IsHealthy
            ? new ProviderStatus(
                ProviderHealth.Ready,
                "SearXNG connected",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow)
            : new ProviderStatus(
                ProviderHealth.Error,
                probe.Message,
                CurrentStatus.LastSuccessUtc,
                DateTimeOffset.UtcNow,
                probe.Detail));
    }

    /// <summary>
    /// Performs the real SearXNG health check.
    ///
    /// Reaching the address is not enough, and neither is a 200: a proxy, a captive
    /// portal or an unrelated service can produce both. The endpoint is only healthy
    /// once it answers the documented JSON search API with a JSON document that has a
    /// results array, which is the same shape the provider goes on to parse.
    /// </summary>
    public static async Task<SearXngProbeResult> ProbeSearXngAsync(
        string endpoint,
        HttpClient client,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            return new SearXngProbeResult(false, "SearXNG address must be an http or https URL", endpoint);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HealthCheckTimeout);

        try
        {
            var separator = baseUri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? string.Empty : "/";
            var url = baseUri.AbsoluteUri + separator + "search?q=nexus&format=json";

            using var message = new HttpRequestMessage(HttpMethod.Get, url);
            message.Headers.Add("Accept", "application/json");
            using var response = await client.SendAsync(message, timeout.Token);

            if (!response.IsSuccessStatusCode)
            {
                return new SearXngProbeResult(
                    false,
                    $"SearXNG returned {(int)response.StatusCode}",
                    $"{(int)response.StatusCode} {response.ReasonPhrase} from {url}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);

            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
            {
                return new SearXngProbeResult(
                    false,
                    "That address answered, but not with SearXNG search results",
                    "The JSON response had no results array. The port may be occupied by another service, or SearXNG JSON output is disabled in settings.yml.");
            }

            // A 200 with an empty result set is the failure that reads most like success.
            // The probe searches for a common word, so a working instance always has
            // something to return; nothing means web search would return nothing too.
            if (results.GetArrayLength() == 0)
            {
                var blocked = DescribeUnresponsiveEngines(document.RootElement);
                return new SearXngProbeResult(
                    false,
                    blocked is null
                        ? "SearXNG is running, but no search engine returned anything"
                        : "SearXNG is running, but every search engine refused it",
                    blocked ?? "A search for a common word came back empty, so web search would "
                        + "find nothing. The instance is reachable but cannot currently search.");
            }

            return new SearXngProbeResult(
                true,
                $"SearXNG answered with {results.GetArrayLength():N0} result(s)",
                null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new SearXngProbeResult(
                false,
                "SearXNG did not answer in time",
                $"No response within {HealthCheckTimeout.TotalSeconds:N0} seconds.");
        }
        catch (JsonException ex)
        {
            return new SearXngProbeResult(
                false,
                "That address answered, but not with SearXNG JSON",
                "The port may be occupied by another service, or SearXNG returned invalid JSON. " + ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or UriFormatException)
        {
            return new SearXngProbeResult(false, "SearXNG is not reachable", ex.Message);
        }
    }

    /// <inheritdoc />
    protected override string BuildCacheKey(SearchRequest request) =>
        HashKey(request.Query.RawText, request.Query.PositiveText, Backend.ToString(), SearXngEndpoint,
            string.Join(",", request.Query.Kinds.Select(k => ((int)k).ToString(CultureInfo.InvariantCulture)).OrderBy(x => x, StringComparer.Ordinal)),
            string.Join(",", request.Query.Extensions.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
            request.MaxResultsPerProvider.ToString(CultureInfo.InvariantCulture));

    /// <inheritdoc />
    /// <summary>
    /// Summarises SearXNG's own report of the engines that failed on a search.
    ///
    /// A self-hosted instance searches from a household address rather than a search
    /// company's, so the large engines rate-limit it or demand a CAPTCHA. SearXNG suspends
    /// them for a while and answers with an empty result set and a 200, which looks healthy
    /// and is not. Naming the engines turns a blank screen into something the user can act
    /// on, because the condition clears by itself.
    /// </summary>
    private static string? DescribeUnresponsiveEngines(JsonElement root)
    {
        if (!root.TryGetProperty("unresponsive_engines", out var engines)
            || engines.ValueKind != JsonValueKind.Array
            || engines.GetArrayLength() == 0)
        {
            return null;
        }

        var described = new List<string>();
        foreach (var entry in engines.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            string? name = null;
            string? reason = null;
            foreach (var part in entry.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                if (name is null)
                {
                    name = part.GetString();
                }
                else if (reason is null)
                {
                    reason = part.GetString();
                }
            }

            if (!string.IsNullOrWhiteSpace(name))
            {
                described.Add(string.IsNullOrWhiteSpace(reason) ? name : $"{name} ({reason})");
            }
        }

        if (described.Count == 0)
        {
            return null;
        }

        return "Every engine failed: " + string.Join(", ", described)
            + ". Search engines throttle self-hosted instances, and this usually clears by "
            + "itself within the hour.";
    }

    protected override async Task<IReadOnlyList<SearchResult>> ExecuteAsync(
        SearchRequest request, CancellationToken cancellationToken)
    {
        var terms = request.Query.PositiveText;
        if (string.IsNullOrWhiteSpace(terms))
        {
            return [];
        }

        return Backend switch
        {
            WebSearchBackend.Brave => await SearchBraveAsync(terms, request, cancellationToken),
            WebSearchBackend.GoogleProgrammableSearch => await SearchGoogleAsync(terms, request, cancellationToken),
            WebSearchBackend.SearXng => await SearchSearXngAsync(terms, request, cancellationToken),
            _ => [],
        };
    }

    private async Task<IReadOnlyList<SearchResult>> SearchBraveAsync(
        string terms, SearchRequest request, CancellationToken cancellationToken)
    {
        var key = _secrets.Get(SecretKeys.BraveApiKey);
        if (string.IsNullOrWhiteSpace(key))
        {
            return [];
        }

        using var client = _httpClientFactory.CreateClient(ProviderId);
        var count = Math.Clamp(request.MaxResultsPerProvider, 5, 20);

        using var message = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.search.brave.com/res/v1/web/search?q={Uri.EscapeDataString(terms)}&count={count}");
        message.Headers.Add("Accept", "application/json");
        message.Headers.Add("X-Subscription-Token", key);

        using var response = await client.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new RemoteProviderException(
                response.StatusCode, $"Brave Search returned {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("web", out var web)
            || !web.TryGetProperty("results", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return BuildResults(items, "url", "title", "description", "brave", cancellationToken);
    }

    private async Task<IReadOnlyList<SearchResult>> SearchGoogleAsync(
        string terms, SearchRequest request, CancellationToken cancellationToken)
    {
        var key = _secrets.Get(SecretKeys.GoogleApiKey);
        var engineId = SearchEngineId;
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(engineId))
        {
            return [];
        }

        using var client = _httpClientFactory.CreateClient(ProviderId);
        // The Custom Search JSON API caps a page at 10 results.
        var count = Math.Clamp(request.MaxResultsPerProvider, 1, 10);

        var url = "https://www.googleapis.com/customsearch/v1"
            + $"?key={Uri.EscapeDataString(key)}"
            + $"&cx={Uri.EscapeDataString(engineId)}"
            + $"&q={Uri.EscapeDataString(terms)}"
            + $"&num={count}";

        using var response = await client.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new RemoteProviderException(
                response.StatusCode, $"Google Programmable Search returned {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return BuildResults(items, "link", "title", "snippet", "google", cancellationToken);
    }

    private async Task<IReadOnlyList<SearchResult>> SearchSearXngAsync(
        string terms, SearchRequest request, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(SearXngEndpoint, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
        {
            throw new RemoteProviderException("SearXNG endpoint must be an http or https URL.");
        }

        using var client = _httpClientFactory.CreateClient(ProviderId);
        var count = Math.Clamp(request.MaxResultsPerProvider, 1, 50);
        var separator = endpoint.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? string.Empty : "/";
        var url = endpoint.AbsoluteUri + separator
            + $"search?q={Uri.EscapeDataString(terms)}&format=json&pageno=1";

        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        message.Headers.Add("Accept", "application/json");

        using var response = await client.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new RemoteProviderException(
                response.StatusCode, $"SearXNG returned {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("results", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. BuildResults(items, "url", "title", "content", "searxng", cancellationToken).Take(count)];
    }

    /// <summary>
    /// Maps a backend's result array onto normalized results. Only http and https URLs are
    /// accepted: a provider response is untrusted input and must never introduce a link
    /// the shell would treat as something other than a web page.
    /// </summary>
    private static IReadOnlyList<SearchResult> BuildResults(
        JsonElement items,
        string urlProperty,
        string titleProperty,
        string snippetProperty,
        string idPrefix,
        CancellationToken cancellationToken)
    {
        var results = new List<SearchResult>();
        var rank = 0;
        var total = Math.Max(1, items.GetArrayLength());

        foreach (var item in items.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rawUrl = GetString(item, urlProperty);
            if (rawUrl is null
                || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            var title = GetString(item, titleProperty);
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ResultMetadataKeys.Domain] = uri.Host,
            };

            results.Add(new SearchResult
            {
                Id = $"web:{idPrefix}:{uri.AbsoluteUri}",
                SourceId = ProviderId,
                SourceName = "Web",
                Title = string.IsNullOrWhiteSpace(title) ? uri.Host : System.Net.WebUtility.HtmlDecode(title),
                Subtitle = uri.Host,
                Snippet = GetString(item, snippetProperty) is { Length: > 0 } s
                    ? System.Net.WebUtility.HtmlDecode(s)
                    : null,
                Kind = ResultKind.WebPage,
                Location = uri.AbsoluteUri,
                ProviderScore = 1.0 - ((double)rank++ / total),
                Metadata = metadata,
                Capabilities = ResultCapabilities.Open | ResultCapabilities.CopyUrl | ResultCapabilities.Pin,
                Preview = PreviewKind.Remote,
                Availability = ResultAvailability.Unverified,
            });
        }

        return results;
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
