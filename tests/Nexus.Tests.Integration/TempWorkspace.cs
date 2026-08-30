namespace Nexus.Tests.Integration;

using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Activity;
using Nexus.Core.Indexing;
using Nexus.Core.Settings;
using Nexus.Indexing;
using Nexus.Providers.Local;
using Nexus.Search;
using Nexus.Storage;

/// <summary>Records activity in memory so tests can assert on what the app reported.</summary>
public sealed class RecordingActivityLog : IActivityLog
{
    private readonly List<ActivityEvent> _events = [];

    /// <summary>Everything recorded so far.</summary>
    public IReadOnlyList<ActivityEvent> Events
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler<ActivityEvent>? EventRecorded;

    /// <inheritdoc />
    public void Record(ActivityCategory category, ActivitySeverity severity, string message, string? detail = null)
    {
        var entry = new ActivityEvent
        {
            Category = category,
            Severity = severity,
            Message = message,
            Detail = detail,
        };

        lock (_events)
        {
            _events.Add(entry);
        }

        EventRecorded?.Invoke(this, entry);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ActivityEvent>> GetRecentAsync(int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ActivityEvent>>([.. Events.Take(limit)]);

    /// <inheritdoc />
    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        lock (_events)
        {
            _events.Clear();
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// A complete, isolated NEXUS stack over a temporary folder tree: real files, a real
/// SQLite index, the real crawler and the real search pipeline. Nothing here is mocked,
/// which is the point — these tests prove the product works, not that the wiring compiles.
/// </summary>
public sealed class TempWorkspace : IAsyncDisposable
{
    private readonly string _rootDirectory;

    private TempWorkspace(string rootDirectory, string contentDirectory, NexusDatabase database)
    {
        _rootDirectory = rootDirectory;
        ContentRoot = contentDirectory;
        Database = database;
    }

    /// <summary>Directory whose contents get indexed.</summary>
    public string ContentRoot { get; }

    /// <summary>The index database.</summary>
    public NexusDatabase Database { get; private set; }

    /// <summary>The index store.</summary>
    public SqliteIndexStore Store { get; private set; } = null!;

    /// <summary>Settings for this workspace.</summary>
    public NexusSettings Settings { get; private set; } = null!;

    /// <summary>Settings service backing <see cref="Settings"/>.</summary>
    public JsonSettingsService SettingsService { get; private set; } = null!;

    /// <summary>Activity recorded during the test.</summary>
    public RecordingActivityLog Activity { get; } = new();

    /// <summary>The crawler under test.</summary>
    public FileCrawler Crawler { get; private set; } = null!;

    /// <summary>The full indexing service, including watcher and reconciliation.</summary>
    public IndexingService Indexing { get; private set; } = null!;

    /// <summary>Creates a workspace with an initialized database and settings.</summary>
    public static async Task<TempWorkspace> CreateAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-tests", Guid.NewGuid().ToString("N"));
        var content = Path.Combine(root, "content");
        Directory.CreateDirectory(content);

        var database = new NexusDatabase(NullLogger<NexusDatabase>.Instance, Path.Combine(root, "index.db"));
        var workspace = new TempWorkspace(root, content, database);

        workspace.Store = new SqliteIndexStore(database, NullLogger<SqliteIndexStore>.Instance);
        await workspace.Store.InitializeAsync();

        workspace.SettingsService = new JsonSettingsService(
            NullLogger<JsonSettingsService>.Instance, Path.Combine(root, "settings.json"));
        await workspace.SettingsService.LoadAsync();
        await workspace.SettingsService.UpdateAsync(s =>
        {
            s.Index.Locations.Add(content);
            s.Index.IndexFileContent = true;
            s.Index.IndexArchiveContents = true;
            s.Index.Mode = IndexingMode.Fast;
        });
        workspace.Settings = workspace.SettingsService.Current;

        workspace.Crawler = new FileCrawler(
            workspace.Store,
            new TextExtractor(NullLogger<TextExtractor>.Instance),
            new TesseractOcrEngine(NullLogger<TesseractOcrEngine>.Instance),
            NullLogger<FileCrawler>.Instance);

        workspace.Indexing = new IndexingService(
            workspace.Store,
            workspace.Crawler,
            new FileSystemMonitor(NullLogger<FileSystemMonitor>.Instance),
            new UsnChangeJournal(workspace.Store, new UsnVolumeEnumerator(NullLogger<UsnVolumeEnumerator>.Instance), NullLogger<UsnChangeJournal>.Instance),
            workspace.SettingsService,
            workspace.Activity,
            NullLogger<IndexingService>.Instance);

        return workspace;
    }

    /// <summary>Writes a file below <see cref="ContentRoot"/>, creating directories as needed.</summary>
    public string WriteFile(string relativePath, string contents = "")
    {
        var full = Path.Combine(ContentRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, contents);
        return full;
    }

    /// <summary>Creates a directory below <see cref="ContentRoot"/>.</summary>
    public string CreateDirectory(string relativePath)
    {
        var full = Path.Combine(ContentRoot, relativePath);
        Directory.CreateDirectory(full);
        return full;
    }

    /// <summary>Runs one full crawl pass followed by the stale sweep, exactly as the service does.</summary>
    public async Task<CrawlSummary> IndexAsync()
    {
        var settings = SettingsService.Current;
        var location = new IndexedLocation
        {
            Path = ContentRoot,
            DisplayName = "content",
            IsEnabled = true,
            IndexContent = true,
        };

        location.Id = await Store.UpsertLocationAsync(location);

        var scanStarted = DateTimeOffset.UtcNow;
        var summary = await Crawler.CrawlAsync(
            location,
            settings.Index,
            new ExclusionMatcher(settings.Index.Exclusions),
            scanStarted,
            _ => Task.CompletedTask,
            CancellationToken.None);

        await Store.SweepStaleAsync(location.Id, scanStarted);
        await Store.RemoveMissingProjectsAsync(Crawler.LiveProjectPaths);
        await Store.RefreshProjectFileCountsAsync();
        return summary;
    }

    /// <summary>Runs a search through the real orchestrator, provider and ranker.</summary>
    public async Task<IReadOnlyList<Nexus.Core.Model.SearchResult>> SearchAsync(
        string queryText, Nexus.Core.Model.SearchMode mode = Nexus.Core.Model.SearchMode.All)
    {
        var orchestrator = new SearchOrchestrator(
            [
                new LocalSearchProvider(Store, NullLogger<LocalSearchProvider>.Instance),
                new ProjectSearchProvider(Store, NullLogger<ProjectSearchProvider>.Instance),
            ],
            new RelevanceRanker(),
            Nexus.Core.Providers.UnavailableSemanticSearchProvider.Instance,
            NullLogger<SearchOrchestrator>.Instance);

        var response = await orchestrator.SearchOnceAsync(
            new Nexus.Core.Query.SearchRequest
            {
                Query = new QueryParser().Parse(queryText),
                Mode = mode,
                IsOffline = true,
            },
            CancellationToken.None);

        return response.Results;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Indexing.DisposeAsync();
        Database.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        try
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover temp directory is harmless.
        }
    }
}
