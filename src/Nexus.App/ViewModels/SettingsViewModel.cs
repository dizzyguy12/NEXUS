namespace Nexus.App.ViewModels;

using System.Diagnostics;
using System.IO;
using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using Nexus.App.Infrastructure;
using Nexus.App.Services;
using Nexus.Core;
using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Core.Security;
using Nexus.Core.Settings;
using Nexus.Platform.Windows;
using Nexus.Search;
using Nexus.Storage;

/// <summary>
/// Settings.
///
/// Every control writes through to the persisted document immediately, and every setting
/// is honoured by real code: there are no switches here that only change their own state.
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly ISecretStore _secrets;
    private readonly IStartupRegistration _startup;
    private readonly IShellService _shell;
    private readonly IDialogService _dialogs;
    private readonly IToastService _toasts;
    private readonly IProviderCache _cache;
    private readonly ILibraryStore _library;
    private readonly ISearchOrchestrator _orchestrator;
    private readonly INexusBackupService _backup;
    private readonly IUpdateService _updates;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly IWebSearchSetupService _webSetup;
    private string _webSearchStatus = "Not checked yet";
    private string _webSearchDetail = string.Empty;
    private bool _loading;

    /// <summary>Creates the view model.</summary>
    public SettingsViewModel(
        ISettingsService settings,
        ISecretStore secrets,
        IStartupRegistration startup,
        IShellService shell,
        IDialogService dialogs,
        IToastService toasts,
        IProviderCache cache,
        ILibraryStore library,
        ISearchOrchestrator orchestrator,
        INexusBackupService backup,
        IUpdateService updates,
        IWebSearchSetupService webSetup,
        ILogger<SettingsViewModel> logger)
    {
        _settings = settings;
        _secrets = secrets;
        _startup = startup;
        _shell = shell;
        _dialogs = dialogs;
        _toasts = toasts;
        _cache = cache;
        _library = library;
        _orchestrator = orchestrator;
        _backup = backup;
        _updates = updates;
        _logger = logger;
        _webSetup = webSetup;

        OpenLogsCommand = new RelayCommand(() => _shell.OpenPath(NexusPaths.LogDirectory));
        OpenDataFolderCommand = new RelayCommand(() => _shell.OpenPath(NexusPaths.Root));
        ClearCacheCommand = new AsyncRelayCommand(ClearCacheAsync);
        ClearHistoryCommand = new AsyncRelayCommand(ClearHistoryAsync);
        ResetSettingsCommand = new AsyncRelayCommand(ResetAsync);
        SaveCredentialCommand = new AsyncRelayCommand(async p => await SaveCredentialAsync(p as string));
        RemoveCredentialCommand = new AsyncRelayCommand(async p => await RemoveCredentialAsync(p as string));
        ClearAllCredentialsCommand = new AsyncRelayCommand(ClearAllCredentialsAsync);
        SetUpWebSearchCommand = new AsyncRelayCommand(SetUpWebSearchAsync);
        StopWebSearchCommand = new AsyncRelayCommand(StopWebSearchAsync);
        TestWebSearchCommand = new AsyncRelayCommand(TestWebSearchAsync);
        RepairWebSearchCommand = new AsyncRelayCommand(RepairWebSearchAsync);
        ExportBackupCommand = new AsyncRelayCommand(ExportBackupAsync);
        RestoreBackupCommand = new AsyncRelayCommand(RestoreBackupAsync);
        CheckForUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync);
    }

    // ---- General ---------------------------------------------------------

    /// <summary>Register NEXUS to start with Windows.</summary>
    public bool LaunchAtStartup
    {
        get => _settings.Current.General.LaunchAtStartup;
        set => Update(s =>
        {
            s.General.LaunchAtStartup = value;
            // The registry write is the actual behaviour; the flag only records intent.
            if (!_startup.SetEnabled(value, s.General.StartMinimized))
            {
                s.General.LaunchAtStartup = false;
                _toasts.Show(ToastKind.Warning, "Startup entry could not be changed",
                    "Windows refused the registry change.");
            }
        });
    }

    /// <summary>Start hidden in the notification area when launched at sign-in.</summary>
    public bool StartMinimized
    {
        get => _settings.Current.General.StartMinimized;
        set => Update(s =>
        {
            s.General.StartMinimized = value;
            if (s.General.LaunchAtStartup)
            {
                _startup.SetEnabled(true, value);
            }
        });
    }

    /// <summary>Keep an icon in the notification area.</summary>
    public bool ShowTrayIcon
    {
        get => _settings.Current.General.ShowTrayIcon;
        set => Update(s => s.General.ShowTrayIcon = value, restartHint: true);
    }

    /// <summary>True when closing the window should hide it rather than exit.</summary>
    public bool MinimizeToTrayOnClose
    {
        get => _settings.Current.General.CloseBehavior == CloseBehavior.MinimizeToTray;
        set => Update(s => s.General.CloseBehavior = value ? CloseBehavior.MinimizeToTray : CloseBehavior.Exit);
    }

    /// <summary>Mode selected when the search workspace opens.</summary>
    public SearchMode DefaultSearchMode
    {
        get => _settings.Current.General.DefaultSearchMode;
        set => Update(s => s.General.DefaultSearchMode = value);
    }

    /// <summary>Every mode, for the picker.</summary>
    public IReadOnlyList<SearchMode> SearchModeOptions => SearchModes.DisplayOrder;

    /// <summary>Enable the system-wide quick search overlay.</summary>
    public bool EnableGlobalHotkey
    {
        get => _settings.Current.General.EnableGlobalHotkey;
        set => Update(s => s.General.EnableGlobalHotkey = value, restartHint: true);
    }

    /// <summary>The configured global shortcut.</summary>
    public string GlobalHotkey
    {
        get => _settings.Current.General.GlobalHotkey;
        set => Update(s => s.General.GlobalHotkey = value, restartHint: true);
    }

    // ---- Appearance ------------------------------------------------------

    /// <summary>Interface scale multiplier.</summary>
    public double InterfaceScale
    {
        get => _settings.Current.Appearance.InterfaceScale;
        set => Update(s => s.Appearance.InterfaceScale = Math.Round(value, 2));
    }

    /// <summary>Master switch for non-essential motion.</summary>
    public bool EnableAnimations
    {
        get => _settings.Current.Appearance.EnableAnimations;
        set => Update(s => s.Appearance.EnableAnimations = value);
    }

    /// <summary>Denser result rows.</summary>
    public bool CompactResults
    {
        get => _settings.Current.Appearance.CompactResults;
        set => Update(s => s.Appearance.CompactResults = value);
    }

    /// <summary>Strength of accent glow.</summary>
    public double GlowIntensity
    {
        get => _settings.Current.Appearance.GlowIntensity;
        set => Update(s => s.Appearance.GlowIntensity = Math.Round(value, 2));
    }

    /// <summary>Reserved for diagnostic source telemetry views.</summary>
    public bool ShowSourceGraph
    {
        get => _settings.Current.Appearance.ShowSourceGraph;
        set => Update(s => s.Appearance.ShowSourceGraph = value);
    }

    // ---- Search ----------------------------------------------------------

    /// <summary>Maximum results kept after ranking.</summary>
    public int MaxResults
    {
        get => _settings.Current.Search.MaxResults;
        set => Update(s => s.Search.MaxResults = value);
    }

    /// <summary>Keystroke debounce before a local pass runs.</summary>
    public int DebounceMilliseconds
    {
        get => _settings.Current.Search.DebounceMilliseconds;
        set => Update(s => s.Search.DebounceMilliseconds = value);
    }

    /// <summary>Default grouping of the result list.</summary>
    public ResultGrouping Grouping
    {
        get => _settings.Current.Search.Grouping;
        set => Update(s => s.Search.Grouping = value);
    }

    /// <summary>Every grouping option.</summary>
    public IReadOnlyList<ResultGrouping> GroupingOptions { get; } =
        [ResultGrouping.Relevance, ResultGrouping.Source, ResultGrouping.Type];

    /// <summary>Record recent queries.</summary>
    public bool KeepHistory
    {
        get => _settings.Current.Search.KeepHistory;
        set => Update(s => s.Search.KeepHistory = value);
    }

    /// <summary>Run remote providers while typing.</summary>
    public bool SearchRemoteWhileTyping
    {
        get => _settings.Current.Search.SearchRemoteWhileTyping;
        set => Update(s => s.Search.SearchRemoteWhileTyping = value);
    }

    /// <summary>Collapse duplicate results.</summary>
    public bool CollapseDuplicates
    {
        get => _settings.Current.Search.CollapseDuplicates;
        set => Update(s => s.Search.CollapseDuplicates = value);
    }

    /// <summary>Per-provider timeout in seconds.</summary>
    public int ProviderTimeoutSeconds
    {
        get => _settings.Current.Search.ProviderTimeoutSeconds;
        set => Update(s => s.Search.ProviderTimeoutSeconds = value);
    }

    // ---- Index -----------------------------------------------------------

    /// <summary>Extract and index file contents.</summary>
    public bool IndexFileContent
    {
        get => _settings.Current.Index.IndexFileContent;
        set => Update(s => s.Index.IndexFileContent = value);
    }

    /// <summary>Index the names inside supported archives.</summary>
    public bool IndexArchiveContents
    {
        get => _settings.Current.Index.IndexArchiveContents;
        set => Update(s => s.Index.IndexArchiveContents = value);
    }

    /// <summary>Include hidden and system files.</summary>
    public bool IncludeHiddenFiles
    {
        get => _settings.Current.Index.IncludeHiddenFiles;
        set => Update(s => s.Index.IncludeHiddenFiles = value);
    }

    /// <summary>Skip content extraction above this size, in megabytes.</summary>
    public int MaxContentFileSizeMb
    {
        get => _settings.Current.Index.MaxContentFileSizeMb;
        set => Update(s => s.Index.MaxContentFileSizeMb = value);
    }

    /// <summary>Indexing resource budget.</summary>
    public IndexingMode IndexingMode
    {
        get => _settings.Current.Index.Mode;
        set => Update(s => s.Index.Mode = value);
    }

    /// <summary>Every indexing mode.</summary>
    public IReadOnlyList<IndexingMode> IndexingModeOptions { get; } =
        [Nexus.Core.Settings.IndexingMode.Low, Nexus.Core.Settings.IndexingMode.Balanced, Nexus.Core.Settings.IndexingMode.Fast];

    /// <summary>When local OCR may run.</summary>
    public OcrProcessingPolicy OcrPolicy
    {
        get => _settings.Current.Index.Ocr.Policy;
        set => Update(s => s.Index.Ocr.Policy = value);
    }

    /// <summary>OCR policy choices.</summary>
    public IReadOnlyList<OcrProcessingPolicy> OcrPolicyOptions { get; } =
        [OcrProcessingPolicy.Disabled, OcrProcessingPolicy.Manual, OcrProcessingPolicy.SelectedFolders, OcrProcessingPolicy.Background];

    /// <summary>OCR image size limit in megabytes.</summary>
    public int OcrMaxImageFileSizeMb
    {
        get => _settings.Current.Index.Ocr.MaxImageFileSizeMb;
        set => Update(s => s.Index.Ocr.MaxImageFileSizeMb = value);
    }

    /// <summary>OCR scanned PDF opt-in.</summary>
    public bool OcrIncludeScannedPdfPages
    {
        get => _settings.Current.Index.Ocr.IncludeScannedPdfPages;
        set => Update(s => s.Index.Ocr.IncludeScannedPdfPages = value);
    }

    /// <summary>OCR selected folders, one per line.</summary>
    public string OcrSelectedFoldersText
    {
        get => string.Join(Environment.NewLine, _settings.Current.Index.Ocr.SelectedFolders);
        set => Update(s => s.Index.Ocr.SelectedFolders =
        [
            .. value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
        ]);
    }

    /// <summary>Exclusion patterns, one per line.</summary>
    public string ExclusionText
    {
        get => string.Join(Environment.NewLine, _settings.Current.Index.Exclusions);
        set => Update(s => s.Index.Exclusions =
        [
            .. value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
        ]);
    }

    // ---- Providers -------------------------------------------------------

    /// <summary>GitHub participates in searches.</summary>
    public bool GitHubEnabled
    {
        get => _settings.Current.Providers.GitHub.Enabled;
        set => Update(s => s.Providers.GitHub.Enabled = value, refreshProviders: true);
    }

    /// <summary>YouTube participates in searches.</summary>
    public bool YouTubeEnabled
    {
        get => _settings.Current.Providers.YouTube.Enabled;
        set => Update(s => s.Providers.YouTube.Enabled = value, refreshProviders: true);
    }

    /// <summary>The web provider participates in searches.</summary>
    public bool WebEnabled
    {
        get => _settings.Current.Providers.Web.Enabled;
        set => Update(s => s.Providers.Web.Enabled = value, refreshProviders: true);
    }

    /// <summary>Browser history, bookmarks and downloads participate in searches.</summary>
    public bool BrowserEnabled
    {
        get => _settings.Current.Providers.Browser.Enabled;
        set => Update(s => s.Providers.Browser.Enabled = value, refreshProviders: true);
    }

    /// <summary>Read local Chrome profiles.</summary>
    public bool BrowserChromeEnabled
    {
        get => ProviderOptionBool(_settings.Current.Providers.Browser, "chrome", defaultValue: true);
        set => Update(s => s.Providers.Browser.Options["chrome"] = value.ToString(), refreshProviders: true);
    }

    /// <summary>Read local Edge profiles.</summary>
    public bool BrowserEdgeEnabled
    {
        get => ProviderOptionBool(_settings.Current.Providers.Browser, "edge", defaultValue: true);
        set => Update(s => s.Providers.Browser.Options["edge"] = value.ToString(), refreshProviders: true);
    }

    /// <summary>Read local Firefox profiles.</summary>
    public bool BrowserFirefoxEnabled
    {
        get => ProviderOptionBool(_settings.Current.Providers.Browser, "firefox", defaultValue: true);
        set => Update(s => s.Providers.Browser.Options["firefox"] = value.ToString(), refreshProviders: true);
    }

    /// <summary>Include browser history visits.</summary>
    public bool BrowserHistoryEnabled
    {
        get => ProviderOptionBool(_settings.Current.Providers.Browser, "history", defaultValue: true);
        set => Update(s => s.Providers.Browser.Options["history"] = value.ToString(), refreshProviders: true);
    }

    /// <summary>Include browser bookmarks.</summary>
    public bool BrowserBookmarksEnabled
    {
        get => ProviderOptionBool(_settings.Current.Providers.Browser, "bookmarks", defaultValue: true);
        set => Update(s => s.Providers.Browser.Options["bookmarks"] = value.ToString(), refreshProviders: true);
    }

    /// <summary>Include browser downloads.</summary>
    public bool BrowserDownloadsEnabled
    {
        get => ProviderOptionBool(_settings.Current.Providers.Browser, "downloads", defaultValue: true);
        set => Update(s => s.Providers.Browser.Options["downloads"] = value.ToString(), refreshProviders: true);
    }

    /// <summary>Which web API the web provider talks to.</summary>
    public WebSearchBackend WebBackend
    {
        get => _settings.Current.Providers.WebBackend;
        set => Update(s => s.Providers.WebBackend = value, refreshProviders: true);
    }

    /// <summary>Every supported web backend.</summary>
    public IReadOnlyList<WebSearchBackend> WebBackendOptions { get; } =
        [WebSearchBackend.None, WebSearchBackend.SearXng, WebSearchBackend.Brave, WebSearchBackend.GoogleProgrammableSearch];

    /// <summary>Google Programmable Search engine id. Not a secret.</summary>
    public string GoogleSearchEngineId
    {
        get => _settings.Current.Providers.Web.Options.TryGetValue("searchEngineId", out var v) ? v : string.Empty;
        set => Update(s => s.Providers.Web.Options["searchEngineId"] = value?.Trim() ?? string.Empty,
            refreshProviders: true);
    }

    /// <summary>SearXNG endpoint, e.g. http://localhost:8888.</summary>
    public string SearXngEndpoint
    {
        get => _settings.Current.Providers.Web.Options.TryGetValue("searxngEndpoint", out var v)
            ? v
            : "http://localhost:8888";
        set => Update(s => s.Providers.Web.Options["searxngEndpoint"] =
            string.IsNullOrWhiteSpace(value) ? "http://localhost:8888" : value.TrimEnd('/'),
            refreshProviders: true);
    }

    /// <summary>Minutes a cached remote response stays valid.</summary>
    public int CacheMinutes
    {
        get => _settings.Current.Providers.CacheMinutes;
        set => Update(s => s.Providers.CacheMinutes = value);
    }

    /// <summary>True when a GitHub token is stored.</summary>
    public bool HasGitHubToken => _secrets.Has(SecretKeys.GitHubToken);

    /// <summary>True when a YouTube API key is stored.</summary>
    public bool HasYouTubeKey => _secrets.Has(SecretKeys.YouTubeApiKey);

    /// <summary>True when a Brave API key is stored.</summary>
    public bool HasBraveKey => _secrets.Has(SecretKeys.BraveApiKey);

    /// <summary>True when a Google API key is stored.</summary>
    public bool HasGoogleKey => _secrets.Has(SecretKeys.GoogleApiKey);

    // ---- Privacy ---------------------------------------------------------

    /// <summary>Record search history.</summary>
    public bool StoreSearchHistory
    {
        get => _settings.Current.Privacy.StoreSearchHistory;
        set => Update(s =>
        {
            s.Privacy.StoreSearchHistory = value;
            if (!value)
            {
                s.Search.KeepHistory = false;
            }
        });
    }

    /// <summary>Persist remote responses to disk.</summary>
    public bool StoreProviderCache
    {
        get => _settings.Current.Privacy.StoreProviderCache;
        set => Update(s =>
        {
            s.Privacy.StoreProviderCache = value;
            if (!value)
            {
                s.Providers.EnableCache = false;
            }
        }, restartHint: true);
    }

    // ---- Intelligence ----------------------------------------------------

    /// <summary>Master switch for optional local intelligence modules.</summary>
    public bool LocalIntelligenceEnabled
    {
        get => _settings.Current.Intelligence.Enabled;
        set => Update(s => s.Intelligence.Enabled = value);
    }

    /// <summary>Pause optional background local AI work while on battery.</summary>
    public bool IntelligencePauseOnBattery
    {
        get => _settings.Current.Intelligence.PauseOnBattery;
        set => Update(s => s.Intelligence.PauseOnBattery = value);
    }

    /// <summary>Run optional background local AI work only while idle.</summary>
    public bool IntelligenceIdleOnly
    {
        get => _settings.Current.Intelligence.IdleOnly;
        set => Update(s => s.Intelligence.IdleOnly = value);
    }

    /// <summary>Local intelligence compute budget.</summary>
    public IntelligencePerformanceMode IntelligencePerformanceMode
    {
        get => _settings.Current.Intelligence.PerformanceMode;
        set => Update(s => s.Intelligence.PerformanceMode = value);
    }

    /// <summary>Available local intelligence compute budgets.</summary>
    public IReadOnlyList<IntelligencePerformanceMode> IntelligencePerformanceModeOptions { get; } =
        [IntelligencePerformanceMode.Low, IntelligencePerformanceMode.Balanced, IntelligencePerformanceMode.Maximum];

    /// <summary>Policy controlling derived local AI data generation.</summary>
    public IntelligenceProcessingPolicy IntelligenceProcessingPolicy
    {
        get => _settings.Current.Intelligence.ProcessingPolicy;
        set => Update(s => s.Intelligence.ProcessingPolicy = value);
    }

    /// <summary>Available local intelligence processing policies.</summary>
    public IReadOnlyList<IntelligenceProcessingPolicy> IntelligenceProcessingPolicyOptions { get; } =
        [IntelligenceProcessingPolicy.Manual, IntelligenceProcessingPolicy.SelectedFolders, IntelligenceProcessingPolicy.Background];

    /// <summary>Optional model catalog override path.</summary>
    public string IntelligenceManifestPath
    {
        get => _settings.Current.Intelligence.ManifestPath;
        set => Update(s => s.Intelligence.ManifestPath = value?.Trim() ?? string.Empty);
    }

    // ---- Updates ---------------------------------------------------------

    /// <summary>Check for updates automatically when a manifest is configured.</summary>
    public bool CheckUpdatesAutomatically
    {
        get => _settings.Current.Updates.CheckAutomatically;
        set => Update(s => s.Updates.CheckAutomatically = value);
    }

    /// <summary>HTTPS update manifest URL.</summary>
    public string UpdateManifestUrl
    {
        get => _settings.Current.Updates.ManifestUrl;
        set => Update(s => s.Updates.ManifestUrl = value?.Trim() ?? string.Empty);
    }

    /// <summary>Available update channels.</summary>
    public IReadOnlyList<ReleaseChannel> UpdateChannelOptions { get; } =
        [ReleaseChannel.Stable, ReleaseChannel.Beta];

    /// <summary>Selected update channel.</summary>
    public ReleaseChannel UpdateChannel
    {
        get => _settings.Current.Updates.Channel;
        set => Update(s => s.Updates.Channel = value);
    }

    // ---- About -----------------------------------------------------------

    /// <summary>Product name.</summary>
    public static string ProductName => AppInfo.Name;

    /// <summary>Product tagline.</summary>
    public static string Tagline => AppInfo.Tagline;

    /// <summary>Product version.</summary>
    public static string Version => AppInfo.Version;

    /// <summary>Where the database and logs live.</summary>
    public static string DataFolder => NexusPaths.Root;

    /// <summary>The detected code editor, or a plain statement that none was found.</summary>
    public string EditorName => _shell.DetectedEditorName ?? "None detected";

    /// <summary>Number of cached provider responses.</summary>
    public ObservableCollection<string> Diagnostics { get; } = [];

    // ---- Commands --------------------------------------------------------

    /// <summary>Opens the diagnostics log folder.</summary>
    public RelayCommand OpenLogsCommand { get; }

    /// <summary>Opens the application data folder.</summary>
    public RelayCommand OpenDataFolderCommand { get; }

    /// <summary>Clears cached remote responses.</summary>
    public AsyncRelayCommand ClearCacheCommand { get; }

    /// <summary>Clears recorded search history.</summary>
    public AsyncRelayCommand ClearHistoryCommand { get; }

    /// <summary>Restores factory settings.</summary>
    public AsyncRelayCommand ResetSettingsCommand { get; }

    /// <summary>Stores a provider credential.</summary>
    public AsyncRelayCommand SaveCredentialCommand { get; }

    /// <summary>Removes a provider credential.</summary>
    public AsyncRelayCommand RemoveCredentialCommand { get; }

    /// <summary>Removes every stored credential.</summary>
    public AsyncRelayCommand ClearAllCredentialsCommand { get; }

    /// <summary>Sets up free local web search, downloading the service if needed.</summary>
    public AsyncRelayCommand SetUpWebSearchCommand { get; }

    /// <summary>Stops the local web search service.</summary>
    public AsyncRelayCommand StopWebSearchCommand { get; }

    /// <summary>Performs a real request to the configured endpoint.</summary>
    public AsyncRelayCommand TestWebSearchCommand { get; }

    /// <summary>Recreates the local web search service from scratch.</summary>
    public AsyncRelayCommand RepairWebSearchCommand { get; }

    /// <summary>Live web search status. Only ever "connected" after a real request works.</summary>
    public string WebSearchStatus
    {
        get => _webSearchStatus;
        private set => SetProperty(ref _webSearchStatus, value);
    }

    /// <summary>Technical detail behind the current web search status.</summary>
    public string WebSearchDetail
    {
        get => _webSearchDetail;
        private set => SetProperty(ref _webSearchDetail, value);
    }

    /// <summary>Exports a portable NEXUS backup.</summary>
    public AsyncRelayCommand ExportBackupCommand { get; }

    /// <summary>Restores a portable NEXUS backup.</summary>
    public AsyncRelayCommand RestoreBackupCommand { get; }

    /// <summary>Checks the configured manifest for an update.</summary>
    public AsyncRelayCommand CheckForUpdatesCommand { get; }

    /// <summary>Refreshes derived values shown on the screen.</summary>
    public async Task RefreshAsync()
    {
        Diagnostics.Clear();
        Diagnostics.Add($"Data folder — {NexusPaths.Root}");
        Diagnostics.Add($"Database — {NexusPaths.DefaultDatabaseFile}");
        Diagnostics.Add($"Logs — {NexusPaths.LogDirectory}");
        Diagnostics.Add($"Code editor — {EditorName}");
        OnPropertyChanged(string.Empty);

        // Reading the live web status on entry means the panel is never showing a stale
        // "connected" from a previous session.
        await RefreshWebSearchStatusAsync();
    }

    private void Update(Action<NexusSettings> edit, bool restartHint = false, bool refreshProviders = false)
    {
        if (_loading)
        {
            return;
        }

        _ = UpdateAsync(edit, restartHint, refreshProviders);
    }

    private async Task UpdateAsync(Action<NexusSettings> edit, bool restartHint, bool refreshProviders)
    {
        try
        {
            await _settings.UpdateAsync(edit);
            OnPropertyChanged(string.Empty);

            if (refreshProviders)
            {
                await _orchestrator.RefreshProvidersAsync(CancellationToken.None);
            }

            if (restartHint)
            {
                _toasts.Show(ToastKind.Info, "Saved", "This setting takes effect the next time NEXUS starts.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A setting could not be saved.");
            _toasts.Show(ToastKind.Error, "That setting could not be saved",
                "Details were written to the diagnostics log.");
        }
    }

    private async Task SaveCredentialAsync(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        var label = DescribeKey(key);
        var value = _dialogs.PromptForText($"Connect {label}", $"Paste your {label} below. It is encrypted with Windows DPAPI and never written to settings or logs.");

        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        _secrets.Set(key, value.Trim());
        OnPropertyChanged(string.Empty);

        await _orchestrator.RefreshProvidersAsync(CancellationToken.None);
        _toasts.Show(ToastKind.Success, $"{label} saved");
    }

    private async Task RemoveCredentialAsync(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        _secrets.Remove(key);
        OnPropertyChanged(string.Empty);

        await _orchestrator.RefreshProvidersAsync(CancellationToken.None);
        _toasts.Show(ToastKind.Info, $"{DescribeKey(key)} removed");
    }

    private async Task ClearAllCredentialsAsync()
    {
        if (!_dialogs.Confirm("Remove all saved credentials?",
                "Every stored API key and token will be deleted. Online sources will report " +
                "\"Not configured\" until you add them again.",
                "Remove all", isDestructive: true))
        {
            return;
        }

        _secrets.Clear();
        OnPropertyChanged(string.Empty);
        await _orchestrator.RefreshProvidersAsync(CancellationToken.None);
        _toasts.Show(ToastKind.Info, "All credentials removed");
    }

    private static string DescribeKey(string key) => key switch
    {
        SecretKeys.GitHubToken => "GitHub access token",
        SecretKeys.YouTubeApiKey => "YouTube API key",
        SecretKeys.BraveApiKey => "Brave Search API key",
        SecretKeys.GoogleApiKey => "Google API key",
        _ => "credential",
    };

    private static bool ProviderOptionBool(ProviderSettings settings, string key, bool defaultValue)
    {
        if (!settings.Options.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return bool.TryParse(value, out var parsed) ? parsed : defaultValue;
    }

    private async Task ClearCacheAsync()
    {
        var count = await _cache.CountAsync();
        await _cache.ClearAsync();
        _toasts.Show(ToastKind.Success, "Search cache cleared",
            count > 0 ? $"{Format.Count(count)} cached responses removed." : null);
    }

    private async Task ClearHistoryAsync()
    {
        if (!_dialogs.Confirm("Clear search history?",
                "Every recorded query will be removed from this computer.", "Clear", isDestructive: true))
        {
            return;
        }

        await _library.ClearHistoryAsync();
        _toasts.Show(ToastKind.Info, "Search history cleared");
    }

    private async Task ExportBackupAsync()
    {
        var path = _dialogs.PickSaveFile(
            "Export NEXUS backup",
            "NEXUS Backup (*.nexusbackup)|*.nexusbackup|ZIP Archive (*.zip)|*.zip",
            $"NEXUS_Backup_{DateTimeOffset.Now:yyyyMMdd_HHmm}.nexusbackup");
        if (path is null)
        {
            return;
        }

        try
        {
            var result = await _backup.ExportAsync(path);
            _toasts.Show(ToastKind.Success, "Backup exported",
                $"{result.Collections} collections, {result.Resources} resources, {result.SavedResults} pinned results.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backup export failed.");
            _toasts.Show(ToastKind.Error, "Backup export failed", ex.Message);
        }
    }

    private async Task RestoreBackupAsync()
    {
        var path = _dialogs.PickOpenFile(
            "Restore NEXUS backup",
            "NEXUS Backup (*.nexusbackup)|*.nexusbackup|ZIP Archive (*.zip)|*.zip");
        if (path is null)
        {
            return;
        }

        if (!_dialogs.Confirm("Restore NEXUS backup?",
                "Settings will be replaced and saved items/resources will be merged. " +
                "Credentials are not imported. NEXUS will first create a backup of the current state.",
                "Restore", isDestructive: true))
        {
            return;
        }

        try
        {
            var backupDirectory = Path.Combine(NexusPaths.Root, "backups");
            Directory.CreateDirectory(backupDirectory);
            var safety = Path.Combine(backupDirectory, $"PreRestore_{DateTimeOffset.Now:yyyyMMdd_HHmmss}.nexusbackup");
            await _backup.ExportAsync(safety);

            var result = await _backup.RestoreAsync(path);
            OnPropertyChanged(string.Empty);
            await _orchestrator.RefreshProvidersAsync(CancellationToken.None);
            _toasts.Show(ToastKind.Success, "Backup restored",
                $"{result.Collections} collections, {result.Resources} resources. Current-state backup: {safety}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backup restore failed.");
            _toasts.Show(ToastKind.Error, "Backup restore failed", ex.Message);
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            var result = await _updates.CheckAsync();
            if (!result.IsUpdateAvailable || result.Manifest is null)
            {
                _toasts.Show(result.IsConfigured ? ToastKind.Info : ToastKind.Warning, result.Message);
                return;
            }

            if (!_dialogs.Confirm("Download verified update?",
                    result.Message + "\n\nNEXUS will download the package and verify its SHA-256 before staging it.",
                    "Download"))
            {
                _toasts.Show(ToastKind.Info, result.Message);
                return;
            }

            var package = await _updates.DownloadAndVerifyAsync(result.Manifest);
            var staged = await _updates.StageForInstallAsync(package);
            if (!_dialogs.Confirm("Install verified update now?",
                    $"NEXUS {staged.Version} is staged and verified.\n\nNEXUS will close, apply the update, relaunch, and roll back if installation fails.",
                    "Install"))
            {
                _toasts.Show(ToastKind.Success, "Update staged",
                    $"{package.Version} verified at {staged.PlanPath}");
                return;
            }

            await _updates.LaunchInstallerAsync(staged, Environment.ProcessId);
            if (System.Windows.Application.Current is Nexus.App.App app)
            {
                app.ExitApplication();
            }
            else
            {
                System.Windows.Application.Current?.Shutdown();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update check failed.");
            _toasts.Show(ToastKind.Warning, "Update check failed", ex.Message);
        }
    }

    /// <summary>
    /// Reads the live web search status. The panel never claims a connection NEXUS has
    /// not demonstrated with a real request.
    /// </summary>
    public async Task RefreshWebSearchStatusAsync()
    {
        try
        {
            var status = await _webSetup.GetStatusAsync();
            WebSearchStatus = status.IsConnected ? "Connected" : status.Headline;
            WebSearchDetail = status.Detail ?? string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Web search status could not be read.");
            WebSearchStatus = "Status unavailable";
            WebSearchDetail = ex.Message;
        }
    }

    private async Task SetUpWebSearchAsync() =>
        await RunWebSetupAsync(
            progress => _webSetup.StartAsync(progress, CancellationToken.None),
            "Web search is set up");

    private async Task RepairWebSearchAsync() =>
        await RunWebSetupAsync(
            progress => _webSetup.RepairAsync(progress, CancellationToken.None),
            "Web search repaired");

    private async Task StopWebSearchAsync()
    {
        try
        {
            var result = await _webSetup.StopAsync(CancellationToken.None);
            _toasts.Show(
                result.Succeeded ? ToastKind.Success : ToastKind.Warning,
                result.Succeeded ? "Web search stopped" : "Web search could not be stopped",
                result.Message);
            await RefreshWebSearchStatusAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Stopping web search failed.");
            _toasts.Show(ToastKind.Warning, "Web search could not be stopped", ex.Message);
        }
    }

    private async Task TestWebSearchAsync()
    {
        try
        {
            var result = await _webSetup.TestAsync(CancellationToken.None);
            WebSearchStatus = result.Succeeded ? "Connected" : result.Message;
            WebSearchDetail = result.Detail ?? string.Empty;
            _toasts.Show(
                result.Succeeded ? ToastKind.Success : ToastKind.Warning,
                result.Succeeded ? "Web search is working" : "Web search did not answer",
                result.Message);
            await _orchestrator.RefreshProvidersAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Web search test failed.");
            _toasts.Show(ToastKind.Warning, "Web search test failed", ex.Message);
        }
    }

    private async Task RunWebSetupAsync(
        Func<IProgress<string>, Task<WebSetupResult>> operation,
        string successTitle)
    {
        try
        {
            var result = await operation(new Progress<string>(message => WebSearchStatus = message));
            WebSearchStatus = result.Succeeded ? "Connected" : result.Message;
            WebSearchDetail = result.Detail ?? string.Empty;

            _toasts.Show(
                result.Succeeded ? ToastKind.Success : ToastKind.Warning,
                result.Succeeded ? successTitle : "Web search could not be set up",
                result.Message);

            await _orchestrator.RefreshProvidersAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Web search setup failed.");
            WebSearchStatus = "Setup failed";
            WebSearchDetail = ex.Message;
            _toasts.Show(ToastKind.Warning, "Web search could not be set up", ex.Message);
        }
    }

    private static string? LastLine(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? null
            : text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private async Task ResetAsync()
    {
        if (!_dialogs.Confirm("Reset all settings?",
                "Every preference returns to its default. Your index, saved items and history are kept.",
                "Reset", isDestructive: true))
        {
            return;
        }

        _loading = true;
        try
        {
            await _settings.ResetAsync();
        }
        finally
        {
            _loading = false;
        }

        OnPropertyChanged(string.Empty);
        _toasts.Show(ToastKind.Info, "Settings reset", "Some changes take effect after a restart.");
    }
}
