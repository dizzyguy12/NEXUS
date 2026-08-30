namespace Nexus.Tests.Unit;

using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Model;
using Nexus.Core.Release;
using Nexus.Core.Settings;
using Xunit;

/// <summary>
/// Upgrading NEXUS must never cost the user their configuration.
///
/// These tests read documents written by an older schema exactly as they would exist on
/// disk, then assert both that the upgrade happened and that everything the user had
/// chosen survived it.
/// </summary>
[Collection(NexusPathsCollection.Name)]
public sealed class SettingsMigrationTests
{
    [Fact]
    public async Task A_version_one_document_upgrades_and_keeps_every_user_choice()
    {
        var path = NewSettingsFile("""
            {
              "version": 1,
              "onboardingCompleted": true,
              "general": {
                "closeBehavior": "MinimizeToTray",
                "defaultSearchMode": "Code",
                "globalHotkey": "Ctrl+Shift+Space"
              },
              "search": { "maxResults": 500, "debounceMilliseconds": 90 },
              "index": {
                "locations": [ "C:\\Projects", "D:\\Media" ],
                "exclusions": [ "node_modules", "MyOwnFolder" ],
                "maxContentFileSizeMb": 40
              },
              "providers": {
                "webBackend": "None",
                "web": { "enabled": true, "options": { "searxngEndpoint": "http://localhost:8888" } }
              },
              "privacy": { "storeSearchHistory": false }
            }
            """);

        try
        {
            var service = new JsonSettingsService(NullLogger<JsonSettingsService>.Instance, path);
            await service.LoadAsync();
            var settings = service.Current;

            Assert.Equal(NexusSettings.CurrentVersion, settings.Version);

            // Everything the user configured under v1 is still exactly as they left it.
            Assert.True(settings.OnboardingCompleted);
            Assert.Equal(CloseBehavior.MinimizeToTray, settings.General.CloseBehavior);
            Assert.Equal(SearchMode.Code, settings.General.DefaultSearchMode);
            Assert.Equal("Ctrl+Shift+Space", settings.General.GlobalHotkey);
            Assert.Equal(500, settings.Search.MaxResults);
            Assert.Equal(90, settings.Search.DebounceMilliseconds);
            Assert.Equal(["C:\\Projects", "D:\\Media"], settings.Index.Locations);
            Assert.Contains("MyOwnFolder", settings.Index.Exclusions);
            Assert.Equal(40, settings.Index.MaxContentFileSizeMb);
            Assert.False(settings.Privacy.StoreSearchHistory);

            // v2 sections exist with their defaults rather than being null.
            Assert.NotNull(settings.Media);
            Assert.Equal(IntelligenceDevice.Automatic, settings.Intelligence.Device);

            // And the one genuine v1 inconsistency is repaired: an address was saved but
            // the backend was never selected, so web search could never have run.
            Assert.Equal(WebSearchBackend.SearXng, settings.Providers.WebBackend);
            Assert.Contains(service.LoadIssues, i => i.Path == "providers.webBackend");
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Migration_is_safe_to_repeat()
    {
        var settings = new NexusSettings { Version = 1 };
        settings.Providers.Web.Options["searxngEndpoint"] = "http://localhost:8888";

        var first = SettingsMigrator.Migrate(settings);
        Assert.Equal(NexusSettings.CurrentVersion, settings.Version);
        Assert.NotEmpty(first);

        var second = SettingsMigrator.Migrate(settings);
        Assert.Empty(second);
        Assert.Equal(NexusSettings.CurrentVersion, settings.Version);
        Assert.Equal(WebSearchBackend.SearXng, settings.Providers.WebBackend);
    }

    [Fact]
    public void An_unversioned_document_is_adopted_rather_than_treated_as_corrupt()
    {
        var settings = new NexusSettings { Version = 0 };
        settings.Index.Locations.Add(@"C:\Keep");

        var issues = SettingsMigrator.Migrate(settings);

        Assert.Equal(NexusSettings.CurrentVersion, settings.Version);
        Assert.Contains(@"C:\Keep", settings.Index.Locations);
        Assert.Contains(issues, i => i.Message.Contains("unversioned", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_document_from_a_newer_release_is_left_untouched()
    {
        // Downgrading is a real situation. Rewriting the document would destroy options
        // this build does not understand, so it reports and moves on instead.
        var settings = new NexusSettings { Version = NexusSettings.CurrentVersion + 5 };
        settings.Index.Locations.Add(@"D:\FromTheFuture");

        var issues = SettingsMigrator.Migrate(settings);

        Assert.Equal(NexusSettings.CurrentVersion + 5, settings.Version);
        Assert.Contains(@"D:\FromTheFuture", settings.Index.Locations);
        Assert.Contains(issues, i => i.Path == "version");
    }

    [Fact]
    public void An_explicitly_chosen_backend_is_not_overwritten_by_the_migration()
    {
        var settings = new NexusSettings { Version = 1 };
        settings.Providers.WebBackend = WebSearchBackend.Brave;
        settings.Providers.Web.Options["searxngEndpoint"] = "http://localhost:8888";

        SettingsMigrator.Migrate(settings);

        Assert.Equal(WebSearchBackend.Brave, settings.Providers.WebBackend);
    }

    [Fact]
    public void A_one_zero_build_turns_off_settings_for_modules_it_does_not_ship()
    {
        using var tier = new Nexus.Tests.Unit.ReleaseTierScope(ReleaseTier.V10);

        var settings = new NexusSettings
        {
            Intelligence = { Enabled = true },
            Index = { Ocr = { Policy = OcrProcessingPolicy.Background } },
            General = { EnableGlobalHotkey = true },
            Updates = { CheckAutomatically = true },
        };

        var issues = SettingsValidator.Validate(settings);

        Assert.False(settings.Intelligence.Enabled);
        Assert.Equal(OcrProcessingPolicy.Disabled, settings.Index.Ocr.Policy);
        Assert.False(settings.General.EnableGlobalHotkey);
        Assert.False(settings.Updates.CheckAutomatically);
        Assert.Contains(issues, i => i.Path == "intelligence.enabled");
        Assert.Contains(issues, i => i.Path == "index.ocr.policy");
    }

    [Fact]
    public void A_two_zero_build_leaves_those_settings_alone()
    {
        using var tier = new Nexus.Tests.Unit.ReleaseTierScope(ReleaseTier.V20);

        var settings = new NexusSettings
        {
            Intelligence = { Enabled = true },
            Index = { Ocr = { Policy = OcrProcessingPolicy.Background } },
            General = { EnableGlobalHotkey = true },
        };

        SettingsValidator.Validate(settings);

        Assert.True(settings.Intelligence.Enabled);
        Assert.Equal(OcrProcessingPolicy.Background, settings.Index.Ocr.Policy);
        Assert.True(settings.General.EnableGlobalHotkey);
    }

    [Fact]
    public async Task A_damaged_document_is_preserved_rather_than_destroyed()
    {
        var path = NewSettingsFile("{ this is not json");
        var root = Path.GetDirectoryName(path)!;
        Nexus.Core.NexusPaths.OverrideRoot(root);

        try
        {
            var service = new JsonSettingsService(NullLogger<JsonSettingsService>.Instance, path);
            await service.LoadAsync();

            Assert.Equal(NexusSettings.CurrentVersion, service.Current.Version);
            Assert.True(File.Exists(Nexus.Core.NexusPaths.SettingsBackupFile));
            Assert.Contains("not json", await File.ReadAllTextAsync(Nexus.Core.NexusPaths.SettingsBackupFile));
        }
        finally
        {
            Nexus.Core.NexusPaths.OverrideRoot(null);
            Cleanup(path);
        }
    }

    [Fact]
    public async Task An_upgraded_document_round_trips_through_the_current_schema()
    {
        var path = NewSettingsFile("""{ "version": 1, "index": { "locations": [ "C:\\Keep" ] } }""");

        try
        {
            var service = new JsonSettingsService(NullLogger<JsonSettingsService>.Instance, path);
            await service.LoadAsync();

            // The migration writes the repaired document straight back, so reopening it
            // must produce the same values rather than migrating a second time.
            var reloaded = new JsonSettingsService(NullLogger<JsonSettingsService>.Instance, path);
            await reloaded.LoadAsync();

            Assert.Equal(NexusSettings.CurrentVersion, reloaded.Current.Version);
            Assert.Contains(@"C:\Keep", reloaded.Current.Index.Locations);

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.Equal(NexusSettings.CurrentVersion, document.RootElement.GetProperty("version").GetInt32());
        }
        finally
        {
            Cleanup(path);
        }
    }

    private static string NewSettingsFile(string json)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "nexus-settings-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "settings.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static void Cleanup(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is { Length: > 0 } && Directory.Exists(directory))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
