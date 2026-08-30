namespace Nexus.Core.Settings;

using System.Text.Json;
using Microsoft.Extensions.Logging;

/// <summary>
/// File-backed settings store. Writes are atomic (write-temp then replace) and reads
/// tolerate damage: an unparseable document is preserved as a backup and replaced with
/// defaults rather than blocking startup.
/// </summary>
public sealed class JsonSettingsService : ISettingsService
{
    private readonly ILogger<JsonSettingsService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private NexusSettings _current = new();
    private IReadOnlyList<SettingsIssue> _issues = [];

    /// <summary>Creates a store over the default settings file.</summary>
    public JsonSettingsService(ILogger<JsonSettingsService> logger)
        : this(logger, NexusPaths.SettingsFile)
    {
    }

    /// <summary>Creates a store over an explicit file, used by tests.</summary>
    public JsonSettingsService(ILogger<JsonSettingsService> logger, string path)
    {
        _logger = logger;
        _path = path;
    }

    /// <inheritdoc />
    public NexusSettings Current => _current;

    /// <inheritdoc />
    public IReadOnlyList<SettingsIssue> LoadIssues => _issues;

    /// <inheritdoc />
    public event EventHandler<SettingsChangedEventArgs>? Changed;

    /// <inheritdoc />
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var loaded = await ReadOrDefaultAsync(cancellationToken);
            var issues = new List<SettingsIssue>();

            var versionOnDisk = loaded.Version;
            issues.AddRange(SettingsMigrator.Migrate(loaded));
            var upgraded = loaded.Version != versionOnDisk;
            issues.AddRange(SettingsValidator.Validate(loaded));

            _current = loaded;
            _issues = issues;

            foreach (var issue in issues)
            {
                _logger.LogWarning("Settings repaired at {Path}: {Message}", issue.Path, issue.Message);
            }

            // Persist immediately when the document was upgraded, repaired or created, so
            // the file on disk always reflects what the running application believes. An
            // upgrade that changed nothing visible still has to be written, or every
            // launch would migrate the same document again.
            if (upgraded || issues.Count > 0 || !File.Exists(_path))
            {
                await WriteAsync(_current, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        NexusSettings previous;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            SettingsValidator.Validate(settings);
            settings.Version = NexusSettings.CurrentVersion;
            previous = _current;
            await WriteAsync(settings, cancellationToken);
            _current = settings;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, new SettingsChangedEventArgs(previous, settings));
    }

    /// <inheritdoc />
    public async Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var draft = _current.Clone();
        edit(draft);
        await SaveAsync(draft, cancellationToken);
    }

    /// <inheritdoc />
    public async Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default)
    {
        var fresh = new NexusSettings { OnboardingCompleted = keepOnboarding && _current.OnboardingCompleted };
        await SaveAsync(fresh, cancellationToken);
    }

    private async Task<NexusSettings> ReadOrDefaultAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            _logger.LogInformation("No settings file at {Path}; starting from defaults.", _path);
            return new NexusSettings();
        }

        try
        {
            await using var stream = new FileStream(
                _path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
            var parsed = await JsonSerializer.DeserializeAsync<NexusSettings>(
                stream, SettingsSerialization.Options, cancellationToken);
            return parsed ?? new NexusSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Never destroy the user's file silently: keep it beside the new one.
            _logger.LogError(ex, "Settings file at {Path} could not be read; falling back to defaults.", _path);
            TryPreserveDamagedFile();
            return new NexusSettings();
        }
    }

    private void TryPreserveDamagedFile()
    {
        try
        {
            File.Copy(_path, NexusPaths.SettingsBackupFile, overwrite: true);
            _logger.LogInformation("Damaged settings preserved at {Backup}.", NexusPaths.SettingsBackupFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not preserve the damaged settings file.");
        }
    }

    private async Task WriteAsync(NexusSettings settings, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Write to a sibling temp file and swap, so a crash mid-write cannot leave a
        // truncated settings document behind.
        var temp = _path + ".tmp";
        await using (var stream = new FileStream(
            temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(stream, settings, SettingsSerialization.Options, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        if (File.Exists(_path))
        {
            File.Replace(temp, _path, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, _path);
        }
    }
}

/// <summary>
/// Upgrades older settings documents in place.
///
/// Migrations run forward one version at a time and are written to be safe to repeat: a
/// document that has already been upgraded passes through unchanged. Nothing a user
/// configured is ever discarded to accommodate a schema change - a value that no longer
/// applies is carried forward, not deleted.
/// </summary>
public static class SettingsMigrator
{
    /// <summary>Applies every migration needed to reach <see cref="NexusSettings.CurrentVersion"/>.</summary>
    public static IReadOnlyList<SettingsIssue> Migrate(NexusSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var issues = new List<SettingsIssue>();

        if (settings.Version <= 0)
        {
            // Documents written before versioning existed: adopt them as v1 rather than
            // treating them as corrupt.
            settings.Version = 1;
            issues.Add(new SettingsIssue(
                "version", "Adopted an unversioned settings file as version 1.", Corrected: true));
        }

        if (settings.Version > NexusSettings.CurrentVersion)
        {
            // A newer NEXUS wrote this. Leave every value alone and let the validator
            // clamp anything this build cannot honour.
            issues.Add(new SettingsIssue(
                "version",
                $"This settings file was written by a newer version of NEXUS (v{settings.Version}). "
                    + "Unknown options were left untouched.",
                Corrected: false));
            return issues;
        }

        while (settings.Version < NexusSettings.CurrentVersion)
        {
            switch (settings.Version)
            {
                case 1:
                    MigrateToV2(settings, issues);
                    break;

                default:
                    // Nothing is defined for this step, so stop rather than loop forever.
                    settings.Version = NexusSettings.CurrentVersion;
                    return issues;
            }
        }

        return issues;
    }

    /// <summary>
    /// v1 to v2. Adds the media and intelligence-device sections, and fixes the one real
    /// inconsistency v1 allowed: a SearXNG address could be saved while the web backend
    /// stayed unselected, so web search silently never ran.
    /// </summary>
    private static void MigrateToV2(NexusSettings settings, List<SettingsIssue> issues)
    {
        settings.Media ??= new MediaSettings();
        settings.Intelligence ??= new IntelligenceSettings();
        settings.Providers ??= new ProvidersSettings();
        settings.Providers.Web ??= new ProviderSettings();

        var hasEndpoint = settings.Providers.Web.Options is not null
            && settings.Providers.Web.Options.TryGetValue("searxngEndpoint", out var endpoint)
            && !string.IsNullOrWhiteSpace(endpoint);

        if (hasEndpoint && settings.Providers.WebBackend == WebSearchBackend.None)
        {
            settings.Providers.WebBackend = WebSearchBackend.SearXng;
            issues.Add(new SettingsIssue(
                "providers.webBackend",
                "A SearXNG address was configured without a backend selected; web search now uses SearXNG.",
                Corrected: true));
        }

        settings.Version = 2;
    }
}
