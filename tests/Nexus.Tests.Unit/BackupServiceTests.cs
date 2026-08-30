namespace Nexus.Tests.Unit;

using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.App.Services;
using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Storage;
using Xunit;

public sealed class BackupServiceTests
{
    [Fact]
    public async Task Backup_export_scrubs_secrets_and_restore_merges_saved_data()
    {
        using var source = await BackupFixture.CreateAsync(new NexusSettings
        {
            General = new GeneralSettings { GlobalHotkey = "Ctrl+Alt+N" },
            Providers = new ProvidersSettings
            {
                Web = new ProviderSettings
                {
                    Options =
                    {
                        ["searxngEndpoint"] = "http://localhost:8888",
                        ["apiKey"] = "SHOULD_NOT_EXPORT",
                    },
                },
            },
        });

        await source.Library.SaveResultAsync(new SavedResult
        {
            SourceId = "local",
            Location = @"C:\NEXUS\Nexus.sln",
            Title = "Nexus.sln",
            Kind = ResultKind.Code,
            SavedUtc = DateTimeOffset.UtcNow,
        });
        await source.Library.SaveSearchAsync(new SavedSearch
        {
            Name = "Spider",
            QueryText = "spider swing",
            Mode = SearchMode.All,
            Sort = SearchSort.Relevance,
            SavedUtc = DateTimeOffset.UtcNow,
        });
        var collection = await source.Resources.CreateCollectionAsync("References", "Useful links");
        await source.Resources.SaveResourceAsync(collection.Id, new SavedResource
        {
            Title = "NEXUS docs",
            Url = "https://example.com/nexus",
            NormalizedUrl = "https://example.com/nexus",
            Domain = "example.com",
            Description = "Docs",
            Tags = ["docs"],
            ResourceType = ResourceType.Documentation,
        });

        var backupPath = Path.Combine(source.Root, "nexus.nexusbackup");
        await source.Backup.ExportAsync(backupPath);

        using (var archive = ZipFile.OpenRead(backupPath))
        await using (var settingsStream = archive.GetEntry("settings.json")!.Open())
        {
            using var reader = new StreamReader(settingsStream);
            var exportedSettings = await reader.ReadToEndAsync();
            Assert.DoesNotContain("SHOULD_NOT_EXPORT", exportedSettings);
            Assert.Contains("searxngEndpoint", exportedSettings);
        }

        using var target = await BackupFixture.CreateAsync(new NexusSettings());
        await target.Backup.RestoreAsync(backupPath);

        Assert.Equal("Ctrl+Alt+N", target.Settings.Current.General.GlobalHotkey);
        Assert.False(target.Settings.Current.Providers.Web.Options.ContainsKey("apiKey"));
        Assert.Single(await target.Library.GetSavedResultsAsync());
        Assert.Single(await target.Library.GetSavedSearchesAsync());
        Assert.Single(await target.Resources.GetCollectionsAsync());
        Assert.Single(await target.Resources.GetResourcesAsync());
    }

    private sealed class BackupFixture : IDisposable
    {
        private readonly NexusDatabase _database;

        private BackupFixture(
            string root,
            NexusDatabase database,
            FakeSettingsService settings,
            SqliteLibraryStore library,
            SqliteResourceStore resources)
        {
            Root = root;
            _database = database;
            Settings = settings;
            Library = library;
            Resources = resources;
            Backup = new NexusBackupService(settings, library, resources);
        }

        public string Root { get; }

        public FakeSettingsService Settings { get; }

        public SqliteLibraryStore Library { get; }

        public SqliteResourceStore Resources { get; }

        public NexusBackupService Backup { get; }

        public static async Task<BackupFixture> CreateAsync(NexusSettings settings)
        {
            var root = Path.Combine(Path.GetTempPath(), "nexus-backup-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var database = new NexusDatabase(NullLogger<NexusDatabase>.Instance, Path.Combine(root, "index.db"));
            var index = new SqliteIndexStore(database, NullLogger<SqliteIndexStore>.Instance);
            await index.InitializeAsync();
            var library = new SqliteLibraryStore(database);
            var resources = new SqliteResourceStore(database);
            return new BackupFixture(root, database, new FakeSettingsService(settings), library, resources);
        }

        public void Dispose()
        {
            _database.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public FakeSettingsService(NexusSettings current)
        {
            Current = current;
            SettingsValidator.Validate(Current);
        }

        public NexusSettings Current { get; private set; }

        public IReadOnlyList<SettingsIssue> LoadIssues { get; private set; } = [];

        public event EventHandler<SettingsChangedEventArgs>? Changed;

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default)
        {
            var previous = Current;
            SettingsValidator.Validate(settings);
            Current = settings;
            Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
        {
            edit(Current);
            SettingsValidator.Validate(Current);
            return Task.CompletedTask;
        }

        public Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default)
        {
            Current = new NexusSettings { OnboardingCompleted = keepOnboarding && Current.OnboardingCompleted };
            return Task.CompletedTask;
        }
    }
}
