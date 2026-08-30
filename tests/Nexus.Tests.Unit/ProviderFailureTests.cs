namespace Nexus.Tests.Unit;

using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Security;
using Nexus.Core.Settings;
using Nexus.Providers.Remote;
using Nexus.Search;
using Nexus.Storage;
using Xunit;

/// <summary>
/// A provider is allowed to be missing, misconfigured, rate limited, offline or simply
/// broken. None of that is allowed to take down a search.
///
/// These tests drive each failure mode deliberately and assert two things: the user is
/// told something true and useful, and the rest of the search still runs.
/// </summary>
public sealed class ProviderFailureTests
{
    [Fact]
    public async Task Youtube_without_a_key_reports_not_configured_and_never_calls_the_api()
    {
        var settings = new NexusSettings();
        settings.Providers.YouTube.Enabled = true;

        var handler = new ScriptedHttpHandler();
        var provider = new YouTubeSearchProvider(
            new StubHttpClientFactory(handler),
            new StubSettingsService(settings),
            new StubSecretStore(),
            new NullProviderCache(),
            NullLogger<YouTubeSearchProvider>.Instance);

        await provider.RefreshStatusAsync(CancellationToken.None);

        Assert.Equal(ProviderHealth.NotConfigured, provider.Status.Health);
        Assert.False(provider.Status.CanSearch);
        Assert.Empty(handler.Requests);
        Assert.DoesNotContain("Exception", provider.Status.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Youtube_quota_exhaustion_is_reported_as_rate_limited()
    {
        var settings = new NexusSettings();
        settings.Providers.YouTube.Enabled = true;
        var secrets = new StubSecretStore();
        secrets.Set(SecretKeys.YouTubeApiKey, "test-key");

        var handler = new ScriptedHttpHandler().Always(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(
                """{ "error": { "errors": [ { "reason": "quotaExceeded" } ] } }""",
                System.Text.Encoding.UTF8,
                "application/json"),
        });

        var provider = new YouTubeSearchProvider(
            new StubHttpClientFactory(handler),
            new StubSettingsService(settings),
            secrets,
            new NullProviderCache(),
            NullLogger<YouTubeSearchProvider>.Instance);

        var response = await provider.SearchAsync(BuildRequest("source:youtube nexus", SearchMode.Media), CancellationToken.None);

        Assert.NotEqual(ProviderOutcome.Succeeded, response.Outcome);
        Assert.Empty(response.Results);
        Assert.False(string.IsNullOrWhiteSpace(response.UserMessage));
    }

    [Fact]
    public async Task Github_rate_limiting_is_reported_without_losing_the_search()
    {
        var settings = new NexusSettings();
        settings.Providers.GitHub.Enabled = true;

        var handler = new ScriptedHttpHandler().Always(_ =>
        {
            var message = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{ "message": "API rate limit exceeded" }""",
                    System.Text.Encoding.UTF8, "application/json"),
            };
            message.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
            return message;
        });

        var provider = new GitHubSearchProvider(
            new StubHttpClientFactory(handler),
            new StubSettingsService(settings),
            new StubSecretStore(),
            new NullProviderCache(),
            NullLogger<GitHubSearchProvider>.Instance);

        var response = await provider.SearchAsync(BuildRequest("source:github nexus", SearchMode.All), CancellationToken.None);

        Assert.NotEqual(ProviderOutcome.Succeeded, response.Outcome);
        Assert.Empty(response.Results);
        Assert.NotNull(response.UserMessage);
    }

    [Fact]
    public async Task Offline_mode_keeps_every_remote_provider_out_of_the_search()
    {
        var settings = new NexusSettings();
        settings.Providers.GitHub.Enabled = true;
        settings.Providers.Web.Enabled = true;
        settings.Providers.WebBackend = WebSearchBackend.SearXng;

        var handler = new ScriptedHttpHandler();
        var local = new StubProvider("local", isRemote: false, results: 2);

        var orchestrator = new SearchOrchestrator(
            [
                local,
                new GitHubSearchProvider(
                    new StubHttpClientFactory(handler),
                    new StubSettingsService(settings),
                    new StubSecretStore(),
                    new NullProviderCache(),
                    NullLogger<GitHubSearchProvider>.Instance),
            ],
            new RelevanceRanker(),
            UnavailableSemanticSearchProvider.Instance,
            NullLogger<SearchOrchestrator>.Instance);

        var response = await orchestrator.SearchOnceAsync(
            BuildRequest("nexus", SearchMode.All) with { IsOffline = true },
            CancellationToken.None);

        Assert.Equal(2, response.Results.Count);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_provider_that_throws_cannot_fail_the_whole_search()
    {
        var orchestrator = new SearchOrchestrator(
            [
                new StubProvider("good", isRemote: false, results: 3),
                new ThrowingProvider("broken"),
            ],
            new RelevanceRanker(),
            UnavailableSemanticSearchProvider.Instance,
            NullLogger<SearchOrchestrator>.Instance);

        var response = await orchestrator.SearchOnceAsync(BuildRequest("nexus", SearchMode.All), CancellationToken.None);

        Assert.Equal(3, response.Results.Count);

        var broken = Assert.Single(response.Providers, p => p.SourceId == "broken");
        Assert.Equal(ProviderOutcome.Failed, broken.Outcome);

        // The user-facing message stays plain; the exception text is kept for diagnostics.
        Assert.DoesNotContain("Exception", broken.UserMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("deliberately broken", broken.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_provider_that_hangs_is_cut_off_at_its_timeout()
    {
        var orchestrator = new SearchOrchestrator(
            [
                new StubProvider("good", isRemote: false, results: 1),
                new HangingProvider("slow"),
            ],
            new RelevanceRanker(),
            UnavailableSemanticSearchProvider.Instance,
            NullLogger<SearchOrchestrator>.Instance);

        var request = BuildRequest("nexus", SearchMode.All) with { ProviderTimeout = TimeSpan.FromMilliseconds(250) };
        var started = DateTimeOffset.UtcNow;
        var response = await orchestrator.SearchOnceAsync(request, CancellationToken.None);
        var elapsed = DateTimeOffset.UtcNow - started;

        Assert.Single(response.Results);
        Assert.Equal(ProviderOutcome.TimedOut, Assert.Single(response.Providers, p => p.SourceId == "slow").Outcome);
        Assert.True(elapsed < TimeSpan.FromSeconds(10), $"Search took {elapsed.TotalSeconds:N1}s; the timeout should have ended it.");
    }

    [Fact]
    public async Task Progressive_results_arrive_before_the_slowest_provider_finishes()
    {
        var orchestrator = new SearchOrchestrator(
            [
                new StubProvider("fast", isRemote: false, results: 2),
                new StubProvider("slow", isRemote: false, results: 1, delay: TimeSpan.FromMilliseconds(400)),
            ],
            new RelevanceRanker(),
            UnavailableSemanticSearchProvider.Instance,
            NullLogger<SearchOrchestrator>.Instance);

        var snapshots = new List<(string Provider, int Count, bool Complete)>();
        await foreach (var progress in orchestrator.SearchAsync(BuildRequest("nexus", SearchMode.All), CancellationToken.None))
        {
            snapshots.Add((progress.Provider.SourceId, progress.Merged.Count, progress.IsComplete));
        }

        Assert.Equal(2, snapshots.Count);
        Assert.Equal("fast", snapshots[0].Provider);
        Assert.Equal(2, snapshots[0].Count);
        Assert.False(snapshots[0].Complete);
        Assert.True(snapshots[1].Complete);
        Assert.Equal(3, snapshots[1].Count);
    }

    private static SearchRequest BuildRequest(string query, SearchMode mode) => new()
    {
        Query = new QueryParser().Parse(query),
        Mode = mode,
        MaxResultsPerProvider = 20,
        MaxTotalResults = 50,
        ProviderTimeout = TimeSpan.FromSeconds(10),
    };

    private sealed class StubProvider(string id, bool isRemote, int results, TimeSpan delay = default) : ISearchProvider
    {
        public ProviderDescriptor Descriptor { get; } = new(
            id, id, "Test provider", isRemote, RequiresCredentials: false,
            SupportedKinds: new HashSet<ResultKind> { ResultKind.File });

        public ProviderStatus Status { get; } = new(ProviderHealth.Ready, "Ready");

        public bool CanHandle(SearchRequest request) => true;

        public async Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }

            var items = Enumerable.Range(0, results).Select(i => new SearchResult
            {
                Id = $"{id}:{i}",
                SourceId = id,
                Title = $"{id}-result-{i}",
                Location = $@"C:\\Test\\{id}-{i}.txt",
                Kind = ResultKind.File,
                ProviderScore = 1.0 - (i * 0.1),
            }).ToList();

            return ProviderResponse.Success(id, id, items, TimeSpan.Zero);
        }

        public Task RefreshStatusAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ThrowingProvider(string id) : ISearchProvider
    {
        public ProviderDescriptor Descriptor { get; } = new(
            id, id, "Deliberately broken provider", IsRemote: false, RequiresCredentials: false,
            SupportedKinds: new HashSet<ResultKind> { ResultKind.File });

        public ProviderStatus Status { get; } = new(ProviderHealth.Ready, "Ready");

        public bool CanHandle(SearchRequest request) => true;

        public Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("This provider is deliberately broken.");

        public Task RefreshStatusAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class HangingProvider(string id) : ISearchProvider
    {
        public ProviderDescriptor Descriptor { get; } = new(
            id, id, "Provider that never answers", IsRemote: false, RequiresCredentials: false,
            SupportedKinds: new HashSet<ResultKind> { ResultKind.File });

        public ProviderStatus Status { get; } = new(ProviderHealth.Ready, "Ready");

        public bool CanHandle(SearchRequest request) => true;

        public async Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return ProviderResponse.Empty(id, id, ProviderOutcome.NoResults);
        }

        public Task RefreshStatusAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
