namespace Nexus.Tests.Integration;

using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Providers.Remote;
using Nexus.Search;
using Nexus.Storage;
using Xunit;

/// <summary>
/// Drives the real Web provider against the SearXNG service running on this machine.
///
/// These are not mocked. They skip only when nothing is listening on the local SearXNG
/// endpoint, which is the one situation where the behaviour genuinely cannot be observed.
/// When a service is present they perform real HTTP requests and assert on real results.
/// </summary>
public sealed class WebRuntimeTests
{
    private const string Endpoint = "http://127.0.0.1:8888";

    [WebRuntimeFact]
    public async Task Real_searxng_answers_the_documented_json_api()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var probe = await WebSearchProvider.ProbeSearXngAsync(Endpoint, client, CancellationToken.None);

        Assert.True(probe.IsHealthy, probe.Detail ?? probe.Message);
        Assert.Contains("answered", probe.Message, StringComparison.OrdinalIgnoreCase);
    }

    [WebRuntimeFact]
    public async Task Real_web_provider_returns_usable_results_for_a_real_query()
    {
        var provider = CreateProvider();

        await provider.RefreshStatusAsync(CancellationToken.None);
        Assert.Equal(ProviderHealth.Ready, provider.Status.Health);
        Assert.NotNull(provider.Status.LastSuccessUtc);

        var response = await provider.SearchAsync(
            BuildRequest("source:web open source search engine"),
            CancellationToken.None);

        Assert.Equal(ProviderOutcome.Succeeded, response.Outcome);
        Assert.NotEmpty(response.Results);

        foreach (var result in response.Results)
        {
            Assert.Equal(ResultKind.WebPage, result.Kind);

            // A provider response is untrusted input: only http(s) links may ever reach
            // the shell, and every result must be openable.
            Assert.True(
                Uri.TryCreate(result.Location, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps),
                "Web result had a non-web location: " + result.Location);

            Assert.False(string.IsNullOrWhiteSpace(result.Title));
        }
    }

    [WebRuntimeFact]
    public async Task A_web_search_runs_through_the_orchestrator_alongside_local_results()
    {
        await using var db = await TempDatabase.CreateAsync();
        var local = new Nexus.Providers.Local.LocalSearchProvider(
            db.Store, NullLogger<Nexus.Providers.Local.LocalSearchProvider>.Instance);

        var orchestrator = new SearchOrchestrator(
            [local, CreateProvider()],
            new RelevanceRanker(),
            UnavailableSemanticSearchProvider.Instance,
            NullLogger<SearchOrchestrator>.Instance);

        var response = await orchestrator.SearchOnceAsync(
            BuildRequest("source:web nexus search"),
            CancellationToken.None);

        var web = Assert.Single(response.Providers, p => p.SourceId == WebSearchProvider.ProviderId);
        Assert.Equal(ProviderOutcome.Succeeded, web.Outcome);
        Assert.NotEmpty(response.Results);
    }

    [WebRuntimeFact]
    public async Task An_offline_search_never_reaches_the_web_provider()
    {
        // Web is an online provider. Offline mode has to keep it out of the search
        // entirely rather than relying on it to fail fast.
        var orchestrator = new SearchOrchestrator(
            [CreateProvider()],
            new RelevanceRanker(),
            UnavailableSemanticSearchProvider.Instance,
            NullLogger<SearchOrchestrator>.Instance);

        var response = await orchestrator.SearchOnceAsync(
            BuildRequest("source:web nexus") with { IsOffline = true },
            CancellationToken.None);

        Assert.Empty(response.Providers);
        Assert.Empty(response.Results);
    }

    [Fact]
    public async Task An_endpoint_with_nothing_listening_is_never_reported_connected()
    {
        // Port 1 is reserved and nothing sane listens there, so this exercises the
        // disconnected path deterministically on any machine.
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var probe = await WebSearchProvider.ProbeSearXngAsync(
            "http://127.0.0.1:1", client, CancellationToken.None);

        Assert.False(probe.IsHealthy);
        Assert.DoesNotContain("Exception", probe.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static WebSearchProvider CreateProvider()
    {
        var settings = new NexusSettings();
        settings.Providers.Web.Enabled = true;
        settings.Providers.WebBackend = WebSearchBackend.SearXng;
        settings.Providers.Web.Options["searxngEndpoint"] = Endpoint;

        return new WebSearchProvider(
            new WebTestHttpClientFactory(),
            new WebTestSettingsService(settings),
            new WebTestSecretStore(),
            new NullProviderCache(),
            NullLogger<WebSearchProvider>.Instance);
    }

    private static SearchRequest BuildRequest(string query) => new()
    {
        Query = new QueryParser().Parse(query),
        Mode = SearchMode.Web,
        MaxResultsPerProvider = 20,
        MaxTotalResults = 40,
        ProviderTimeout = TimeSpan.FromSeconds(45),
    };

    private sealed class WebTestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(45) };
    }

    private sealed class WebTestSettingsService(NexusSettings settings) : ISettingsService
    {
        public NexusSettings Current { get; private set; } = settings;

        public IReadOnlyList<SettingsIssue> LoadIssues => [];

        public event EventHandler<SettingsChangedEventArgs>? Changed;

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveAsync(NexusSettings value, CancellationToken cancellationToken = default)
        {
            var previous = Current;
            Current = value;
            Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
        {
            edit(Current);
            return Task.CompletedTask;
        }

        public Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default)
        {
            Current = new NexusSettings();
            return Task.CompletedTask;
        }
    }

    private sealed class WebTestSecretStore : Nexus.Core.Security.ISecretStore
    {
        public string? Get(string key) => null;

        public void Set(string key, string value)
        {
        }

        public void Remove(string key)
        {
        }

        public bool Has(string key) => false;

        public void Clear()
        {
        }
    }
}
