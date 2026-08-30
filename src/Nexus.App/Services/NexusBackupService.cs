namespace Nexus.App.Services;

using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Nexus.Core;
using Nexus.Core.Model;
using Nexus.Core.Settings;
using Nexus.Storage;

/// <summary>Backup manifest stored inside a .nexusbackup archive.</summary>
public sealed record NexusBackupManifest(
    int SchemaVersion,
    string AppVersion,
    DateTimeOffset CreatedUtc,
    bool IncludesSecrets);

/// <summary>A restorable resource row plus its collection memberships.</summary>
public sealed record SavedResourceBackup(SavedResource Resource, IReadOnlyList<string> CollectionNames);

/// <summary>Summary returned after creating or restoring a backup.</summary>
public sealed record BackupResult(
    string Path,
    int SavedResults,
    int SavedSearches,
    int Collections,
    int Resources);

/// <summary>Exports and restores NEXUS user configuration without secrets.</summary>
public interface INexusBackupService
{
    /// <summary>Creates a versioned backup archive at <paramref name="path"/>.</summary>
    Task<BackupResult> ExportAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Validates and restores a backup archive.</summary>
    Task<BackupResult> RestoreAsync(string path, CancellationToken cancellationToken = default);
}

/// <summary>
/// Portable backup service. Secrets live in the Windows-protected secret store and are
/// intentionally not exported; provider credentials must be re-entered after restore.
/// </summary>
public sealed class NexusBackupService : INexusBackupService
{
    private const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly ISettingsService _settings;
    private readonly ILibraryStore _library;
    private readonly IResourceStore _resources;

    /// <summary>Creates the backup service.</summary>
    public NexusBackupService(ISettingsService settings, ILibraryStore library, IResourceStore resources)
    {
        _settings = settings;
        _library = library;
        _resources = resources;
    }

    /// <inheritdoc />
    public async Task<BackupResult> ExportAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Backup path is required.", nameof(path));
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(path))
        {
            File.Delete(path);
        }

        var settings = SanitizeSettings(_settings.Current);
        var savedResults = await _library.GetSavedResultsAsync(cancellationToken);
        var savedSearches = await _library.GetSavedSearchesAsync(cancellationToken);
        var collections = await _resources.GetCollectionsAsync(cancellationToken);
        var resourceRows = await _resources.GetResourcesAsync(cancellationToken: cancellationToken);
        var resourceBackups = resourceRows
            .Select(r => new SavedResourceBackup(r, r.CollectionNames))
            .ToList();

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        await WriteJsonAsync(archive, "manifest.json", new NexusBackupManifest(
            SchemaVersion,
            AppInfo.Version,
            DateTimeOffset.UtcNow,
            IncludesSecrets: false), cancellationToken);
        await WriteJsonAsync(archive, "settings.json", settings, cancellationToken);
        await WriteJsonAsync(archive, "saved-results.json", savedResults, cancellationToken);
        await WriteJsonAsync(archive, "saved-searches.json", savedSearches, cancellationToken);
        await WriteJsonAsync(archive, "resource-collections.json", collections, cancellationToken);
        await WriteJsonAsync(archive, "saved-resources.json", resourceBackups, cancellationToken);

        return new BackupResult(path, savedResults.Count, savedSearches.Count, collections.Count, resourceBackups.Count);
    }

    /// <inheritdoc />
    public async Task<BackupResult> RestoreAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("Backup archive was not found.", path);
        }

        using var archive = ZipFile.OpenRead(path);
        var manifest = await ReadJsonAsync<NexusBackupManifest>(archive, "manifest.json", cancellationToken);
        if (manifest.SchemaVersion is < 1 or > SchemaVersion)
        {
            throw new InvalidDataException($"Unsupported NEXUS backup schema {manifest.SchemaVersion}.");
        }

        if (manifest.IncludesSecrets)
        {
            throw new InvalidDataException("This backup claims to contain secrets; this build refuses to import them.");
        }

        var settings = await ReadJsonAsync<NexusSettings>(archive, "settings.json", cancellationToken);
        var savedResults = await ReadJsonAsync<List<SavedResult>>(archive, "saved-results.json", cancellationToken);
        var savedSearches = await ReadJsonAsync<List<SavedSearch>>(archive, "saved-searches.json", cancellationToken);
        var collections = await ReadJsonAsync<List<ResourceCollection>>(archive, "resource-collections.json", cancellationToken);
        var resourceBackups = await ReadJsonAsync<List<SavedResourceBackup>>(archive, "saved-resources.json", cancellationToken);

        await _settings.SaveAsync(SanitizeSettings(settings), cancellationToken);

        foreach (var result in savedResults)
        {
            await _library.SaveResultAsync(result, cancellationToken);
        }

        foreach (var search in savedSearches)
        {
            await _library.SaveSearchAsync(search, cancellationToken);
        }

        var collectionIds = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var collection in collections.OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            var restored = await _resources.CreateCollectionAsync(collection.Name, collection.Description, cancellationToken);
            restored.SortOrder = collection.SortOrder;
            restored.IsPinned = collection.IsPinned;
            restored.IconKey = collection.IconKey;
            await _resources.UpdateCollectionAsync(restored, cancellationToken);
            collectionIds[restored.Name] = restored.Id;
        }

        foreach (var backup in resourceBackups)
        {
            var collectionNames = backup.CollectionNames.Count > 0
                ? backup.CollectionNames
                : ["Restored"];

            foreach (var name in collectionNames)
            {
                if (!collectionIds.TryGetValue(name, out var collectionId))
                {
                    var restored = await _resources.CreateCollectionAsync(name, cancellationToken: cancellationToken);
                    collectionIds[restored.Name] = restored.Id;
                    collectionId = restored.Id;
                }

                var resource = CloneResource(backup.Resource);
                resource.Id = 0;
                resource.CollectionId = collectionId;
                await _resources.SaveResourceAsync(collectionId, resource, allowDuplicate: false, cancellationToken);
            }
        }

        return new BackupResult(path, savedResults.Count, savedSearches.Count, collections.Count, resourceBackups.Count);
    }

    private static NexusSettings SanitizeSettings(NexusSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var clone = JsonSerializer.Deserialize<NexusSettings>(json, JsonOptions) ?? new NexusSettings();
        ScrubOptions(clone.Providers.GitHub.Options);
        ScrubOptions(clone.Providers.YouTube.Options);
        ScrubOptions(clone.Providers.Web.Options);
        ScrubOptions(clone.Providers.Browser.Options);
        return clone;
    }

    private static SavedResource CloneResource(SavedResource resource)
    {
        var json = JsonSerializer.Serialize(resource, JsonOptions);
        return JsonSerializer.Deserialize<SavedResource>(json, JsonOptions) ?? new SavedResource();
    }

    private static void ScrubOptions(Dictionary<string, string> options)
    {
        foreach (var key in options.Keys
                     .Where(key => key.Contains("key", StringComparison.OrdinalIgnoreCase)
                                   || key.Contains("token", StringComparison.OrdinalIgnoreCase)
                                   || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
                                   || key.Contains("password", StringComparison.OrdinalIgnoreCase)
                                   || key.Contains("cookie", StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            options.Remove(key);
        }
    }

    private static async Task WriteJsonAsync<T>(
        ZipArchive archive, string name, T value, CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
    }

    private static async Task<T> ReadJsonAsync<T>(
        ZipArchive archive, string name, CancellationToken cancellationToken)
    {
        var entry = archive.GetEntry(name)
            ?? throw new InvalidDataException($"Backup is missing {name}.");

        await using var stream = entry.Open();
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException($"Backup entry {name} could not be read.");
    }
}
