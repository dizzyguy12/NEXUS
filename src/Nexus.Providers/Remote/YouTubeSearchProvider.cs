namespace Nexus.Providers.Remote;

using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Security;
using Nexus.Core.Settings;
using Nexus.Storage;

/// <summary>
/// Searches YouTube through the official Data API v3.
///
/// An API key is required. Without one the provider reports "Not configured" and is
/// skipped — it does not scrape the website, which would be fragile and against terms.
/// </summary>
public sealed class YouTubeSearchProvider : RemoteSearchProvider
{
    /// <summary>Provider identifier used by <c>source:youtube</c>.</summary>
    public const string ProviderId = "youtube";

    private const string ApiRoot = "https://www.googleapis.com/youtube/v3";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISettingsService _settings;
    private readonly ISecretStore _secrets;

    /// <summary>Creates the provider.</summary>
    public YouTubeSearchProvider(
        IHttpClientFactory httpClientFactory,
        ISettingsService settings,
        ISecretStore secrets,
        IProviderCache cache,
        ILogger<YouTubeSearchProvider> logger)
        : base(cache, logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
        _secrets = secrets;
    }

    /// <inheritdoc />
    public override ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "YouTube",
        "Videos, tutorials and references from YouTube.",
        IsRemote: true,
        RequiresCredentials: true,
        SupportedKinds: new HashSet<ResultKind> { ResultKind.Video });

    /// <inheritdoc />
    protected override bool IsEnabled => _settings.Current.Providers.YouTube.Enabled;

    /// <inheritdoc />
    protected override bool HasCredentials => !string.IsNullOrWhiteSpace(ApiKey);

    /// <inheritdoc />
    protected override string MissingCredentialMessage => "API key required";

    private string? ApiKey => _secrets.Get(SecretKeys.YouTubeApiKey);

    /// <inheritdoc />
    public override bool CanHandle(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Asking YouTube for source code or documents wastes quota on results the user
        // did not want.
        if (request.Mode is SearchMode.Code or SearchMode.Documents or SearchMode.Projects)
        {
            return false;
        }

        if (request.Query.Kinds.Count > 0 && !request.Query.Kinds.Contains(ResultKind.Video))
        {
            return false;
        }

        return base.CanHandle(request);
    }

    /// <inheritdoc />
    protected override string BuildCacheKey(SearchRequest request) =>
        HashKey(request.Query.PositiveText, request.MaxResultsPerProvider.ToString(CultureInfo.InvariantCulture));

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<SearchResult>> ExecuteAsync(
        SearchRequest request, CancellationToken cancellationToken)
    {
        var terms = request.Query.PositiveText;
        if (string.IsNullOrWhiteSpace(terms) || ApiKey is not { Length: > 0 } key)
        {
            return [];
        }

        using var client = _httpClientFactory.CreateClient(ProviderId);
        var max = Math.Clamp(request.MaxResultsPerProvider, 5, 50);

        var url = $"{ApiRoot}/search?part=snippet&type=video&maxResults={max}"
            + $"&q={Uri.EscapeDataString(terms)}&key={Uri.EscapeDataString(key)}";

        using var response = await client.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // The Data API reports an exhausted daily quota as 403 with a specific reason.
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode == HttpStatusCode.Forbidden
                && body.Contains("quotaExceeded", StringComparison.OrdinalIgnoreCase))
            {
                SetRateLimited(DateTimeOffset.UtcNow.AddHours(1));
                throw new RemoteProviderException(HttpStatusCode.TooManyRequests, "YouTube daily quota exceeded.");
            }

            throw new RemoteProviderException(
                response.StatusCode, $"YouTube returned {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var results = new List<SearchResult>();
        var rank = 0;
        var total = Math.Max(1, items.GetArrayLength());

        foreach (var item in items.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!item.TryGetProperty("id", out var id)
                || GetString(id, "videoId") is not { Length: > 0 } videoId
                || !item.TryGetProperty("snippet", out var snippet))
            {
                continue;
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (GetString(snippet, "channelTitle") is { Length: > 0 } channel)
            {
                metadata[ResultMetadataKeys.Channel] = channel;
            }

            results.Add(new SearchResult
            {
                Id = "youtube:" + videoId,
                SourceId = ProviderId,
                SourceName = "YouTube",
                Title = WebUtility.HtmlDecode(GetString(snippet, "title") ?? videoId),
                Subtitle = GetString(snippet, "channelTitle"),
                Snippet = WebUtility.HtmlDecode(GetString(snippet, "description") ?? string.Empty) is { Length: > 0 } d
                    ? d
                    : null,
                Kind = ResultKind.Video,
                Location = "https://www.youtube.com/watch?v=" + videoId,
                ThumbnailUri = ReadThumbnail(snippet),
                ModifiedUtc = GetDate(snippet, "publishedAt"),
                ProviderScore = 1.0 - ((double)rank++ / total),
                Metadata = metadata,
                Capabilities = ResultCapabilities.Open | ResultCapabilities.CopyUrl | ResultCapabilities.Pin,
                Preview = PreviewKind.Remote,
                Availability = ResultAvailability.Unverified,
            });
        }

        return results;
    }

    private static string? ReadThumbnail(JsonElement snippet)
    {
        if (!snippet.TryGetProperty("thumbnails", out var thumbnails))
        {
            return null;
        }

        // Prefer a medium thumbnail: high is oversized for a result row, default is blurry.
        foreach (var size in new[] { "medium", "high", "default" })
        {
            if (thumbnails.TryGetProperty(size, out var entry) && GetString(entry, "url") is { Length: > 0 } url)
            {
                return url;
            }
        }

        return null;
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? GetDate(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
}
