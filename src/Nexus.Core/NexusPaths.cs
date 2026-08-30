namespace Nexus.Core;

/// <summary>
/// Resolves every on-disk location NEXUS owns. Nothing is ever written beside the
/// executable: the database, settings, logs and caches live under the user's local
/// application data folder and are kept in separate sub-trees so that a single
/// concern (for example "clear cache") can be satisfied without touching the rest.
/// </summary>
public static class NexusPaths
{
    private static string? _rootOverride;

    /// <summary>Folder name used under %LOCALAPPDATA%.</summary>
    public const string ProductFolderName = "NEXUS";

    /// <summary>
    /// Redirects every NEXUS path to <paramref name="root"/>. Used by tests and by the
    /// portable/diagnostic launch mode so a run can be fully isolated.
    /// </summary>
    public static void OverrideRoot(string? root) => _rootOverride = root;

    /// <summary>%LOCALAPPDATA%\NEXUS (or the override).</summary>
    public static string Root =>
        _rootOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
            ProductFolderName);

    /// <summary>Directory holding the search index database and its journals.</summary>
    public static string DataDirectory => Path.Combine(Root, "data");

    /// <summary>Default index database file.</summary>
    public static string DefaultDatabaseFile => Path.Combine(DataDirectory, "nexus.db");

    /// <summary>Rolling diagnostic logs.</summary>
    public static string LogDirectory => Path.Combine(Root, "logs");

    /// <summary>Root of all regenerable caches.</summary>
    public static string CacheDirectory => Path.Combine(Root, "cache");

    /// <summary>Cached remote provider responses.</summary>
    public static string ProviderCacheDirectory => Path.Combine(CacheDirectory, "providers");

    /// <summary>Generated thumbnails for local media.</summary>
    public static string ThumbnailCacheDirectory => Path.Combine(CacheDirectory, "thumbnails");

    /// <summary>Optional local model files installed by the user.</summary>
    public static string ModelDirectory => Path.Combine(Root, "models");

    /// <summary>
    /// Optional third-party tools NEXUS installs on the user's behalf, such as FFmpeg.
    /// They live outside the application directory so an upgrade or repair of NEXUS
    /// never has to re-download them.
    /// </summary>
    public static string ComponentDirectory => Path.Combine(Root, "components");

    /// <summary>Regenerable local AI indexes, transcripts and derived metadata.</summary>
    public static string IntelligenceDataDirectory => Path.Combine(Root, "intelligence");

    /// <summary>Regenerable local embedding stores.</summary>
    public static string EmbeddingsDirectory => Path.Combine(IntelligenceDataDirectory, "embeddings");

    /// <summary>Regenerable local speech transcripts.</summary>
    public static string TranscriptsDirectory => Path.Combine(IntelligenceDataDirectory, "transcripts");

    /// <summary>User settings document.</summary>
    public static string SettingsFile => Path.Combine(Root, "settings.json");

    /// <summary>Backup written before a settings file is replaced or repaired.</summary>
    public static string SettingsBackupFile => Path.Combine(Root, "settings.backup.json");

    /// <summary>Creates every directory NEXUS expects to exist. Safe to call repeatedly.</summary>
    public static void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(ProviderCacheDirectory);
        Directory.CreateDirectory(ThumbnailCacheDirectory);
        Directory.CreateDirectory(ModelDirectory);
        Directory.CreateDirectory(ComponentDirectory);
        Directory.CreateDirectory(IntelligenceDataDirectory);
        Directory.CreateDirectory(EmbeddingsDirectory);
        Directory.CreateDirectory(TranscriptsDirectory);
    }
}
