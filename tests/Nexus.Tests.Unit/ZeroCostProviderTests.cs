namespace Nexus.Tests.Unit;

using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Core.Security;
using Nexus.Core.Settings;
using Nexus.Providers.Local;
using Nexus.Providers.Remote;
using Nexus.Search;
using Nexus.Storage;
using Xunit;

public sealed class ZeroCostProviderTests
{
    [Fact]
    public async Task Browser_provider_reads_chromium_history_bookmarks_and_downloads_from_snapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-browser-tests", Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(root, "Default");
        Directory.CreateDirectory(profile);

        CreateChromiumHistory(Path.Combine(profile, "History"));
        File.WriteAllText(Path.Combine(profile, "Bookmarks"), """
            {
              "roots": {
                "bookmark_bar": {
                  "type": "folder",
                  "name": "Bookmarks bar",
                  "children": [
                    { "type": "url", "name": "NEXUS docs", "url": "https://docs.example.com/nexus", "date_added": "13300000000000000" }
                  ]
                }
              }
            }
            """);

        try
        {
            var settings = new NexusSettings();
            settings.Providers.Browser.Options["chromeRoot"] = root;
            settings.Providers.Browser.Options["edge"] = "false";
            settings.Providers.Browser.Options["firefox"] = "false";

            var provider = new BrowserSearchProvider(
                new TestSettingsService(settings),
                new BrowserProfileLocator(),
                NullLogger<BrowserSearchProvider>.Instance);

            var response = await provider.SearchAsync(new SearchRequest
            {
                Query = new QueryParser().Parse("source:browser nexus"),
                Mode = SearchMode.All,
                IsOffline = true,
            }, CancellationToken.None);

            Assert.Equal(ProviderOutcome.Succeeded, response.Outcome);
            Assert.Contains(response.Results, r => r.Kind == ResultKind.BrowserHistory && r.Location == "https://example.com/nexus");
            Assert.Contains(response.Results, r => r.Kind == ResultKind.BrowserBookmark && r.Title == "NEXUS docs");
            Assert.Contains(response.Results, r => r.Kind == ResultKind.BrowserDownload && r.Title == "nexus.zip");
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task Searxng_backend_returns_web_results_without_credentials()
    {
        var settings = new NexusSettings();
        settings.Providers.Web.Enabled = true;
        settings.Providers.WebBackend = WebSearchBackend.SearXng;
        settings.Providers.Web.Options["searxngEndpoint"] = "http://localhost:8888";

        var handler = new StaticJsonHandler("""
            {
              "results": [
                { "title": "NEXUS Search", "url": "https://example.com/nexus?q=1", "content": "Local-first search result" }
              ]
            }
            """);

        var provider = new WebSearchProvider(
            new TestHttpClientFactory(handler),
            new TestSettingsService(settings),
            new TestSecretStore(),
            new NullProviderCache(),
            NullLogger<WebSearchProvider>.Instance);

        await provider.RefreshStatusAsync(CancellationToken.None);
        Assert.True(provider.CanHandle(new SearchRequest
        {
            Query = new QueryParser().Parse("source:web nexus"),
            Mode = SearchMode.Web,
            IsOffline = false,
        }));

        var response = await provider.SearchAsync(new SearchRequest
        {
            Query = new QueryParser().Parse("source:web nexus"),
            Mode = SearchMode.Web,
            IsOffline = false,
        }, CancellationToken.None);

        var hit = Assert.Single(response.Results);
        Assert.Equal(ResultKind.WebPage, hit.Kind);
        Assert.Equal("https://example.com/nexus?q=1", hit.Location);
        Assert.Contains("format=json", handler.LastRequest!.Query);
    }

    private static void CreateChromiumHistory(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        connection.Open();

        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE urls (id INTEGER PRIMARY KEY, url TEXT, title TEXT, last_visit_time INTEGER, visit_count INTEGER);
                CREATE TABLE downloads (id INTEGER PRIMARY KEY, target_path TEXT, tab_url TEXT, site_url TEXT, start_time INTEGER, received_bytes INTEGER, total_bytes INTEGER);
                INSERT INTO urls (url, title, last_visit_time, visit_count)
                VALUES ('https://example.com/nexus', 'NEXUS home', 13300000000000000, 4);
                INSERT INTO downloads (target_path, tab_url, site_url, start_time, received_bytes, total_bytes)
                VALUES ('C:\Downloads\nexus.zip', 'https://example.com/download', 'https://example.com', 13300000001000000, 42, 42);
                """;
            command.ExecuteNonQuery();
        }
    }

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        public Uri? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class TestHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class TestSettingsService(NexusSettings settings) : ISettingsService
    {
        public NexusSettings Current { get; private set; } = settings;

        public IReadOnlyList<SettingsIssue> LoadIssues => [];

        public event EventHandler<SettingsChangedEventArgs>? Changed;

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default)
        {
            var previous = Current;
            Current = settings;
            Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
        {
            var previous = Current.Clone();
            edit(Current);
            Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
            return Task.CompletedTask;
        }

        public Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default)
        {
            Current = new NexusSettings();
            return Task.CompletedTask;
        }
    }

    private sealed class TestSecretStore : ISecretStore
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
