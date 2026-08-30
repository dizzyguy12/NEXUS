namespace Nexus.Providers.Remote;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Security;
using Nexus.Core.Settings;
using Nexus.Storage;

/// <summary>
/// Searches GitHub repositories, and code when a token is available.
///
/// GitHub's repository search works unauthenticated at a low rate limit, so this provider
/// is useful out of the box; a personal access token raises the limit and unlocks code
/// search, which GitHub does not offer anonymously.
/// </summary>
public sealed class GitHubSearchProvider : RemoteSearchProvider
{
    /// <summary>Provider identifier used by <c>source:github</c>.</summary>
    public const string ProviderId = "github";

    private const string ApiRoot = "https://api.github.com";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISettingsService _settings;
    private readonly ISecretStore _secrets;

    /// <summary>Creates the provider.</summary>
    public GitHubSearchProvider(
        IHttpClientFactory httpClientFactory,
        ISettingsService settings,
        ISecretStore secrets,
        IProviderCache cache,
        ILogger<GitHubSearchProvider> logger)
        : base(cache, logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
        _secrets = secrets;
    }

    /// <inheritdoc />
    public override ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "GitHub",
        "Repositories and, with a token, code across GitHub.",
        IsRemote: true,
        RequiresCredentials: false,
        SupportedKinds: new HashSet<ResultKind> { ResultKind.Repository, ResultKind.Code });

    /// <inheritdoc />
    protected override bool IsEnabled => _settings.Current.Providers.GitHub.Enabled;

    /// <summary>GitHub repository search works without a token, so credentials are optional.</summary>
    protected override bool HasCredentials => true;

    private string? Token => _secrets.Get(SecretKeys.GitHubToken);

    /// <inheritdoc />
    protected override string BuildCacheKey(SearchRequest request) =>
        HashKey(request.Query.PositiveText, request.Mode.ToString(),
            request.MaxResultsPerProvider.ToString(CultureInfo.InvariantCulture),
            Token is null ? "anon" : "auth");

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<SearchResult>> ExecuteAsync(
        SearchRequest request, CancellationToken cancellationToken)
    {
        var terms = request.Query.PositiveText;
        if (string.IsNullOrWhiteSpace(terms))
        {
            return [];
        }

        using var client = CreateClient();
        var results = new List<SearchResult>();
        var perPage = Math.Clamp(request.MaxResultsPerProvider, 5, 50);

        // Code search requires authentication; asking for it anonymously only produces a
        // 401, so it is skipped rather than attempted and failed.
        var wantsCode = request.Mode is SearchMode.Code
            || request.Query.Kinds.Contains(ResultKind.Code)
            || request.Query.Extensions.Count > 0;

        if (wantsCode && Token is not null)
        {
            results.AddRange(await SearchCodeAsync(client, request, terms, perPage, cancellationToken));
        }

        if (request.Mode is not SearchMode.Code || results.Count == 0)
        {
            results.AddRange(await SearchRepositoriesAsync(client, terms, perPage, cancellationToken));
        }

        return results;
    }

    private HttpClient CreateClient()
    {
        var client = _httpClientFactory.CreateClient(ProviderId);
        client.BaseAddress = new Uri(ApiRoot);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NEXUS-Search/1.0");

        if (Token is { Length: > 0 } token)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private async Task<IReadOnlyList<SearchResult>> SearchRepositoriesAsync(
        HttpClient client, string terms, int perPage, CancellationToken cancellationToken)
    {
        var url = $"/search/repositories?q={Uri.EscapeDataString(terms)}&per_page={perPage}&sort=best-match";
        using var document = await GetJsonAsync(client, url, cancellationToken);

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

            var fullName = GetString(item, "full_name");
            var htmlUrl = GetString(item, "html_url");
            if (fullName is null || htmlUrl is null)
            {
                continue;
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (item.TryGetProperty("stargazers_count", out var stars) && stars.ValueKind == JsonValueKind.Number)
            {
                metadata[ResultMetadataKeys.Stars] = stars.GetInt64().ToString("N0", CultureInfo.CurrentCulture);
            }

            if (GetString(item, "language") is { Length: > 0 } language)
            {
                metadata[ResultMetadataKeys.Language] = language;
            }

            metadata[ResultMetadataKeys.Repository] = fullName;

            results.Add(new SearchResult
            {
                Id = "github:repo:" + fullName,
                SourceId = ProviderId,
                SourceName = "GitHub",
                Title = GetString(item, "name") ?? fullName,
                Subtitle = fullName,
                Snippet = GetString(item, "description"),
                Kind = ResultKind.Repository,
                Location = htmlUrl,
                ModifiedUtc = GetDate(item, "pushed_at") ?? GetDate(item, "updated_at"),
                // GitHub returns best-match order but no comparable score, so position in
                // the response is the only honest signal available.
                ProviderScore = 1.0 - ((double)rank++ / total),
                Metadata = metadata,
                Capabilities = ResultCapabilities.Open | ResultCapabilities.CopyUrl | ResultCapabilities.Pin,
                Preview = PreviewKind.Remote,
                Availability = ResultAvailability.Unverified,
            });
        }

        return results;
    }

    private async Task<IReadOnlyList<SearchResult>> SearchCodeAsync(
        HttpClient client, SearchRequest request, string terms, int perPage, CancellationToken cancellationToken)
    {
        var qualified = terms;
        foreach (var extension in request.Query.Extensions)
        {
            qualified += $" extension:{extension}";
        }

        var url = $"/search/code?q={Uri.EscapeDataString(qualified)}&per_page={Math.Min(perPage, 30)}";
        using var document = await GetJsonAsync(client, url, cancellationToken);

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

            var name = GetString(item, "name");
            var htmlUrl = GetString(item, "html_url");
            var path = GetString(item, "path");
            if (name is null || htmlUrl is null)
            {
                continue;
            }

            var repository = item.TryGetProperty("repository", out var repo)
                ? GetString(repo, "full_name")
                : null;

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (repository is not null)
            {
                metadata[ResultMetadataKeys.Repository] = repository;
            }

            results.Add(new SearchResult
            {
                Id = "github:code:" + htmlUrl,
                SourceId = ProviderId,
                SourceName = "GitHub",
                Title = name,
                Subtitle = repository is null ? path : $"{repository} · {path}",
                Snippet = path,
                Kind = ResultKind.Code,
                Location = htmlUrl,
                Extension = FileKindMap.NormalizeExtension(name) is { Length: > 0 } ext ? ext : null,
                ProviderScore = 1.0 - ((double)rank++ / total),
                Metadata = metadata,
                Capabilities = ResultCapabilities.Open | ResultCapabilities.CopyUrl | ResultCapabilities.Pin,
                Preview = PreviewKind.Remote,
                Availability = ResultAvailability.Unverified,
            });
        }

        return results;
    }

    /// <summary>
    /// Issues a request and parses the response, translating GitHub's own rate-limit
    /// signalling into the shared retry window.
    /// </summary>
    private async Task<JsonDocument> GetJsonAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Forbidden
            && response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining)
            && remaining.FirstOrDefault() == "0")
        {
            // GitHub reports quota exhaustion as 403, not 429, and tells us when it resets.
            var resetsAt = DateTimeOffset.UtcNow.AddMinutes(5);
            if (response.Headers.TryGetValues("x-ratelimit-reset", out var reset)
                && long.TryParse(reset.FirstOrDefault(), out var epoch))
            {
                resetsAt = DateTimeOffset.FromUnixTimeSeconds(epoch);
            }

            SetRateLimited(resetsAt);
            throw new RemoteProviderException(HttpStatusCode.TooManyRequests, "GitHub API rate limit exceeded.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new RemoteProviderException(
                response.StatusCode, $"GitHub returned {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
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

    /// <inheritdoc />
    public override Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        // Reported separately from the base implementation because "no token" is a
        // legitimate working state here, not a missing configuration.
        base.RefreshStatusAsync(cancellationToken);
        return Task.CompletedTask;
    }
}
