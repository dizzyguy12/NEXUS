namespace Nexus.Tests.Unit;

using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Providers;
using Nexus.Core.Settings;
using Nexus.Providers.Remote;
using Nexus.Storage;
using Xunit;

/// <summary>
/// The web provider is only ever allowed to report Connected after a real request came
/// back with real SearXNG JSON.
///
/// Every case below is one NEXUS used to be able to get wrong: a proxy that answers 200
/// with HTML, a server that is up but has the JSON format disabled, an unreachable
/// endpoint, and a rate-limited one.
/// </summary>
public sealed class WebSearchHealthTests
{
    private const string Endpoint = "http://localhost:8888";

    [Fact]
    public async Task Valid_searxng_json_is_the_only_thing_that_reports_connected()
    {
        var handler = new ScriptedHttpHandler().ThenJson("""
            {
              "query": "nexus",
              "number_of_results": 1,
              "results": [
                { "title": "NEXUS", "url": "https://example.com/nexus", "content": "Local-first search" }
              ]
            }
            """);

        using var client = new HttpClient(handler, disposeHandler: false);
        var probe = await WebSearchProvider.ProbeSearXngAsync(Endpoint, client, CancellationToken.None);

        Assert.True(probe.IsHealthy, probe.Detail);
        Assert.Contains("format=json", handler.Requests[0].Query, StringComparison.Ordinal);
        Assert.Contains("q=nexus", handler.Requests[0].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_endpoint_that_answers_with_html_is_not_connected()
    {
        // A captive portal, a reverse proxy or a completely unrelated web server will
        // happily return 200. Reaching something is not the same as reaching SearXNG.
        var handler = new ScriptedHttpHandler().ThenHtml("<html><body>Sign in to continue</body></html>");

        using var client = new HttpClient(handler, disposeHandler: false);
        var probe = await WebSearchProvider.ProbeSearXngAsync(Endpoint, client, CancellationToken.None);

        Assert.False(probe.IsHealthy);
        Assert.Contains("not with SearXNG", probe.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Json_without_a_results_array_is_not_connected()
    {
        // This is what a SearXNG instance returns when the JSON format is not enabled in
        // settings.yml. It is valid JSON and it is not a usable search backend.
        var handler = new ScriptedHttpHandler().ThenJson("""{ "detail": "Not Found" }""");

        using var client = new HttpClient(handler, disposeHandler: false);
        var probe = await WebSearchProvider.ProbeSearXngAsync(Endpoint, client, CancellationToken.None);

        Assert.False(probe.IsHealthy);
        Assert.Contains("results array", probe.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_unreachable_endpoint_reports_a_plain_reason()
    {
        var handler = new ScriptedHttpHandler().ThenFails("No connection could be made.");

        using var client = new HttpClient(handler, disposeHandler: false);
        var probe = await WebSearchProvider.ProbeSearXngAsync(Endpoint, client, CancellationToken.None);

        Assert.False(probe.IsHealthy);
        Assert.Equal("SearXNG is not reachable", probe.Message);
        Assert.Contains("No connection", probe.Detail ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_error_reports_the_status_code_rather_than_a_stack_trace()
    {
        var handler = new ScriptedHttpHandler()
            .Always(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        using var client = new HttpClient(handler, disposeHandler: false);
        var probe = await WebSearchProvider.ProbeSearXngAsync(Endpoint, client, CancellationToken.None);

        Assert.False(probe.IsHealthy);
        Assert.Contains("429", probe.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://localhost:8888")]
    [InlineData("file:///c:/windows")]
    public async Task Only_http_and_https_addresses_are_probed(string endpoint)
    {
        var handler = new ScriptedHttpHandler().ThenJson("""{ "results": [] }""");

        using var client = new HttpClient(handler, disposeHandler: false);
        var probe = await WebSearchProvider.ProbeSearXngAsync(endpoint, client, CancellationToken.None);

        Assert.False(probe.IsHealthy);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Provider_status_follows_the_probe_rather_than_the_configuration()
    {
        var settings = new NexusSettings();
        settings.Providers.Web.Enabled = true;
        settings.Providers.WebBackend = WebSearchBackend.SearXng;
        settings.Providers.Web.Options["searxngEndpoint"] = Endpoint;

        var handler = new ScriptedHttpHandler()
            .ThenHtml("<html>nope</html>")
            .ThenJson("""{ "results": [ { "title": "t", "url": "https://example.com" } ] }""");

        var provider = new WebSearchProvider(
            new StubHttpClientFactory(handler),
            new StubSettingsService(settings),
            new StubSecretStore(),
            new NullProviderCache(),
            NullLogger<WebSearchProvider>.Instance);

        await provider.RefreshStatusAsync(CancellationToken.None);
        Assert.Equal(ProviderHealth.Error, provider.Status.Health);
        Assert.Null(provider.Status.LastSuccessUtc);

        await provider.RefreshStatusAsync(CancellationToken.None);
        Assert.Equal(ProviderHealth.Ready, provider.Status.Health);
        Assert.NotNull(provider.Status.LastSuccessUtc);
    }

    [Fact]
    public async Task An_instance_whose_engines_are_all_suspended_is_not_connected()
    {
        // Observed on a real self-hosted instance: every engine rate-limited or CAPTCHA'd at
        // once. SearXNG still answers 200 with a well-formed document, so shape alone says
        // healthy while web search cannot return a single result.
        var handler = new ScriptedHttpHandler().ThenJson("""
            {
              "query": "nexus",
              "number_of_results": 0,
              "results": [],
              "unresponsive_engines": [
                ["brave", "Suspended: too many requests"],
                ["duckduckgo", "timeout"],
                ["startpage", "Suspended: CAPTCHA"]
              ]
            }
            """);

        using var client = new HttpClient(handler, disposeHandler: false);
        var probe = await WebSearchProvider.ProbeSearXngAsync(Endpoint, client, CancellationToken.None);

        Assert.False(probe.IsHealthy);
        Assert.Contains("every search engine", probe.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("brave", probe.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CAPTCHA", probe.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_empty_result_set_is_not_connected_even_without_an_engine_report()
    {
        var handler = new ScriptedHttpHandler().ThenJson("""{ "query": "nexus", "results": [] }""");

        using var client = new HttpClient(handler, disposeHandler: false);
        var probe = await WebSearchProvider.ProbeSearXngAsync(Endpoint, client, CancellationToken.None);

        Assert.False(probe.IsHealthy);
        Assert.Contains("no search engine returned anything", probe.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_disabled_web_provider_never_reaches_the_network()
    {
        var settings = new NexusSettings();
        settings.Providers.Web.Enabled = false;
        settings.Providers.WebBackend = WebSearchBackend.SearXng;

        var handler = new ScriptedHttpHandler().ThenJson("""{ "results": [] }""");
        var provider = new WebSearchProvider(
            new StubHttpClientFactory(handler),
            new StubSettingsService(settings),
            new StubSecretStore(),
            new NullProviderCache(),
            NullLogger<WebSearchProvider>.Instance);

        await provider.RefreshStatusAsync(CancellationToken.None);

        Assert.Equal(ProviderHealth.Disabled, provider.Status.Health);
        Assert.Empty(handler.Requests);
    }
}
