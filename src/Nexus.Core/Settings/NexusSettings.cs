namespace Nexus.Core.Settings;

using System.Text.Json.Serialization;
using Nexus.Core.Model;
using Nexus.Core.Query;

/// <summary>What pressing the window close button does.</summary>
public enum CloseBehavior
{
    /// <summary>Exit the application.</summary>
    Exit = 0,

    /// <summary>Hide the window and keep running in the notification area.</summary>
    MinimizeToTray,
}

/// <summary>How aggressively the indexer consumes CPU and disk.</summary>
public enum IndexingMode
{
    /// <summary>Single worker, throttled. Stays out of the way completely.</summary>
    Low = 0,

    /// <summary>Default. Uses roughly half the available cores.</summary>
    Balanced,

    /// <summary>Uses most available cores; finishes a first index noticeably faster.</summary>
    Fast,
}

/// <summary>When local OCR may run during indexing.</summary>
public enum OcrProcessingPolicy
{
    /// <summary>Never run OCR automatically.</summary>
    Disabled = 0,

    /// <summary>Reserve OCR for explicit user-triggered operations.</summary>
    Manual,

    /// <summary>Run OCR only in folders explicitly listed in OCR settings.</summary>
    SelectedFolders,

    /// <summary>Run OCR in the background for eligible indexed image files.</summary>
    Background,
}

/// <summary>Which general-web API the web provider talks to.</summary>
public enum WebSearchBackend
{
    /// <summary>No backend selected; the provider reports "Not configured".</summary>
    None = 0,

    /// <summary>Brave Search API.</summary>
    Brave,

    /// <summary>Google Programmable Search Engine (Custom Search JSON API).</summary>
    GoogleProgrammableSearch,

    /// <summary>Self-hosted SearXNG instance. No API key is required.</summary>
    SearXng,
}

/// <summary>Application-wide behaviour.</summary>
public sealed class GeneralSettings
{
    /// <summary>Register NEXUS to start with Windows.</summary>
    public bool LaunchAtStartup { get; set; }

    /// <summary>Start hidden in the notification area when launched at login.</summary>
    public bool StartMinimized { get; set; }

    /// <summary>Keep a notification-area icon while running.</summary>
    public bool ShowTrayIcon { get; set; } = true;

    /// <summary>What the window close button does.</summary>
    public CloseBehavior CloseBehavior { get; set; } = CloseBehavior.Exit;

    /// <summary>Mode selected when the search workspace opens.</summary>
    public SearchMode DefaultSearchMode { get; set; } = SearchMode.All;

    /// <summary>Enable the system-wide quick search overlay.</summary>
    public bool EnableGlobalHotkey { get; set; }

    /// <summary>Global hotkey in the form <c>Ctrl+Space</c>.</summary>
    public string GlobalHotkey { get; set; } = "Ctrl+Space";
}

/// <summary>Visual preferences.</summary>
public sealed class AppearanceSettings
{
    /// <summary>UI scale multiplier, 0.8–1.5.</summary>
    public double InterfaceScale { get; set; } = 1.0;

    /// <summary>Master switch for non-essential motion.</summary>
    public bool EnableAnimations { get; set; } = true;

    /// <summary>Denser result rows with smaller thumbnails.</summary>
    public bool CompactResults { get; set; }

    /// <summary>Strength of accent glow, 0–1.</summary>
    public double GlowIntensity { get; set; } = 0.55;

    /// <summary>Reserved for diagnostic source telemetry views.</summary>
    public bool ShowSourceGraph { get; set; }
}

/// <summary>Search behaviour.</summary>
public sealed class SearchSettings
{
    /// <summary>Maximum results kept after ranking.</summary>
    public int MaxResults { get; set; } = 300;

    /// <summary>Maximum results requested from any single provider.</summary>
    public int MaxResultsPerProvider { get; set; } = 100;

    /// <summary>Default grouping of the result list.</summary>
    public ResultGrouping Grouping { get; set; } = ResultGrouping.Relevance;

    /// <summary>Keystroke debounce in milliseconds before a local pass runs.</summary>
    public int DebounceMilliseconds { get; set; } = 140;

    /// <summary>Record recent queries locally.</summary>
    public bool KeepHistory { get; set; } = true;

    /// <summary>How many recent queries to retain.</summary>
    public int HistoryLimit { get; set; } = 200;

    /// <summary>
    /// Run remote providers while typing. Off by default: remote calls cost quota and
    /// latency, so they run when the user commits a query with Enter.
    /// </summary>
    public bool SearchRemoteWhileTyping { get; set; }

    /// <summary>Per-provider time budget in seconds.</summary>
    public int ProviderTimeoutSeconds { get; set; } = 12;

    /// <summary>Collapse results that resolve to the same resource.</summary>
    public bool CollapseDuplicates { get; set; } = true;
}

/// <summary>Indexing scope and resource limits.</summary>
public sealed class IndexSettings
{
    /// <summary>Root folders NEXUS is allowed to crawl.</summary>
    public List<string> Locations { get; set; } = [];

    /// <summary>Locations the user paused; retained but not crawled.</summary>
    public List<string> PausedLocations { get; set; } = [];

    /// <summary>Glob-ish folder and file patterns that are never indexed.</summary>
    public List<string> Exclusions { get; set; } = [.. DefaultExclusions];

    /// <summary>Extract and index file contents, not just names and metadata.</summary>
    public bool IndexFileContent { get; set; } = true;

    /// <summary>Index the member names inside supported archives.</summary>
    public bool IndexArchiveContents { get; set; } = true;

    /// <summary>Skip content extraction for files larger than this many megabytes.</summary>
    public int MaxContentFileSizeMb { get; set; } = 24;

    /// <summary>Maximum characters of extracted text stored per file.</summary>
    public int MaxContentCharacters { get; set; } = 120_000;

    /// <summary>CPU and IO budget for crawling.</summary>
    public IndexingMode Mode { get; set; } = IndexingMode.Balanced;

    /// <summary>Minutes between reconciliation sweeps that catch missed filesystem events.</summary>
    public int ReconcileIntervalMinutes { get; set; } = 30;

    /// <summary>Include hidden and system files.</summary>
    public bool IncludeHiddenFiles { get; set; }

    /// <summary>Local OCR settings for image-derived text. Disabled by default.</summary>
    public OcrSettings Ocr { get; set; } = new();

    /// <summary>Override for the database file. Empty means the default location.</summary>
    public string DatabasePath { get; set; } = string.Empty;

    /// <summary>
    /// Directories that are almost never worth indexing: dependency caches, build output
    /// and generated engine data. The user can remove any of these.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultExclusions =
    [
        "node_modules",
        ".git/objects",
        ".git/lfs",
        ".svn",
        ".hg",
        ".vs",
        ".vscode/.ropeproject",
        ".idea",
        "bin/Debug",
        "bin/Release",
        "obj",
        "packages",
        "__pycache__",
        ".venv",
        "venv",
        "env/Scripts",
        ".tox",
        ".pytest_cache",
        ".mypy_cache",
        "target/debug",
        "target/release",
        "dist",
        "build/intermediate",
        "Binaries",
        "Intermediate",
        "DerivedDataCache",
        "Saved/Autosaves",
        "Saved/Logs",
        "Library/ShaderCache",
        "Library/Artifacts",
        "Library/PackageCache",
        "Temp",
        "AppData/Local/Temp",
        "AppData/Local/Microsoft/Windows/INetCache",
        "AppData/Local/Google/Chrome/User Data",
        "AppData/Local/Mozilla/Firefox/Profiles",
        "AppData/Roaming/Microsoft/Windows/Recent",
        "$RECYCLE.BIN",
        "System Volume Information",
        "Windows/WinSxS",
        "Windows/Installer",
    ];
}

/// <summary>Local OCR configuration. OCR is deliberately opt-in because it is CPU-heavy.</summary>
public sealed class OcrSettings
{
    /// <summary>Controls if and where OCR runs during indexing.</summary>
    public OcrProcessingPolicy Policy { get; set; } = OcrProcessingPolicy.Disabled;

    /// <summary>Folders opted into OCR when <see cref="Policy"/> is <see cref="OcrProcessingPolicy.SelectedFolders"/>.</summary>
    public List<string> SelectedFolders { get; set; } = [];

    /// <summary>Tesseract language code. English is bundled with NEXUS 1.5.</summary>
    public string Language { get; set; } = "eng";

    /// <summary>Skip OCR for image files larger than this many megabytes.</summary>
    public int MaxImageFileSizeMb { get; set; } = 16;

    /// <summary>Maximum OCR text retained per file.</summary>
    public int MaxCharacters { get; set; } = 40_000;

    /// <summary>Allow OCR on scanned PDF pages once a renderer is available and the user opts in.</summary>
    public bool IncludeScannedPdfPages { get; set; }
}

/// <summary>Configuration for one remote provider.</summary>
public sealed class ProviderSettings
{
    /// <summary>Whether the provider participates in searches.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Non-secret configuration such as a Google search-engine id. Secrets are never
    /// stored here; they live in the Windows-protected secret store.
    /// </summary>
    public Dictionary<string, string> Options { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Remote provider configuration.</summary>
public sealed class ProvidersSettings
{
    /// <summary>GitHub code and repository search.</summary>
    public ProviderSettings GitHub { get; set; } = new();

    /// <summary>YouTube Data API search.</summary>
    public ProviderSettings YouTube { get; set; } = new() { Enabled = false };

    /// <summary>General web search adapter.</summary>
    public ProviderSettings Web { get; set; } = new() { Enabled = false };

    /// <summary>Local browser history, bookmarks and downloads.</summary>
    public ProviderSettings Browser { get; set; } = new();

    /// <summary>Which web API the web provider uses.</summary>
    public WebSearchBackend WebBackend { get; set; } = WebSearchBackend.None;

    /// <summary>Minutes a cached remote response stays valid.</summary>
    public int CacheMinutes { get; set; } = 20;

    /// <summary>Cache remote responses at all.</summary>
    public bool EnableCache { get; set; } = true;
}

/// <summary>Privacy controls. Every one of these is honoured by real code paths.</summary>
public sealed class PrivacySettings
{
    /// <summary>Record search history.</summary>
    public bool StoreSearchHistory { get; set; } = true;

    /// <summary>Persist remote responses to disk.</summary>
    public bool StoreProviderCache { get; set; } = true;

    /// <summary>
    /// Telemetry. NEXUS V1 collects and transmits nothing; the flag exists so the
    /// Privacy screen can state the fact rather than imply a hidden default.
    /// </summary>
    public bool AllowTelemetry { get; set; }
}

/// <summary>Release channels supported by the safe updater.</summary>
public enum ReleaseChannel
{
    /// <summary>Default production channel.</summary>
    Stable = 0,

    /// <summary>Opt-in preview channel.</summary>
    Beta,
}

/// <summary>Safe update-check configuration.</summary>
public sealed class UpdateSettings
{
    /// <summary>Check the configured manifest without blocking startup.</summary>
    public bool CheckAutomatically { get; set; } = true;

    /// <summary>HTTPS manifest URL. Empty disables update checks.</summary>
    public string ManifestUrl { get; set; } = string.Empty;

    /// <summary>Selected release channel.</summary>
    public ReleaseChannel Channel { get; set; } = ReleaseChannel.Stable;
}

/// <summary>How much local compute optional intelligence features may use.</summary>
public enum IntelligencePerformanceMode
{
    /// <summary>Use minimal workers and avoid background-heavy work.</summary>
    Low = 0,

    /// <summary>Default mode that balances latency and resource use.</summary>
    Balanced,

    /// <summary>Use more local resources when the user explicitly opts in.</summary>
    Maximum,
}

/// <summary>When optional intelligence processors may generate derived data.</summary>
public enum IntelligenceProcessingPolicy
{
    /// <summary>Run only when the user explicitly requests an action.</summary>
    Manual = 0,

    /// <summary>Process only folders selected for intelligence features.</summary>
    SelectedFolders,

    /// <summary>Allow background processing for eligible indexed items.</summary>
    Background,
}

/// <summary>Configuration for one optional local intelligence module.</summary>
public sealed class IntelligenceModuleSettings
{
    /// <summary>Whether this module can run. It is ignored until its model is installed.</summary>
    public bool Enabled { get; set; }

    /// <summary>Model id from the local model catalog.</summary>
    public string ModelId { get; set; } = string.Empty;

    /// <summary>Exact runtime model name or model path. Empty means the built-in default.</summary>
    public string ModelName { get; set; } = string.Empty;

    /// <summary>Optional local file/folder override for file-backed models.</summary>
    public string ModelPath { get; set; } = string.Empty;

    /// <summary>Maximum vector results returned by the module.</summary>
    public int MaxResults { get; set; } = 40;

    /// <summary>Minimum cosine similarity for vector results. This is not a probability.</summary>
    public double MinimumSimilarity { get; set; } = 0.30;

    /// <summary>Controls whether the module is user-triggered, folder-scoped or background.</summary>
    public IntelligenceProcessingPolicy ProcessingPolicy { get; set; } = IntelligenceProcessingPolicy.Manual;

    /// <summary>Folders explicitly opted into this module when selected-folder processing is active.</summary>
    public List<string> SelectedFolders { get; set; } = [];
}

/// <summary>Optional local-only intelligence settings.</summary>
public sealed class IntelligenceSettings
{
    /// <summary>Master switch for local intelligence modules.</summary>
    public bool Enabled { get; set; }

    /// <summary>Processor local models should prefer, where the runtime can choose.</summary>
    public IntelligenceDevice Device { get; set; } = IntelligenceDevice.Automatic;

    /// <summary>Optional override path for a model catalog manifest.</summary>
    public string ManifestPath { get; set; } = string.Empty;

    /// <summary>Local compute budget.</summary>
    public IntelligencePerformanceMode PerformanceMode { get; set; } = IntelligencePerformanceMode.Balanced;

    /// <summary>When derived embeddings, transcripts and indexes may be generated.</summary>
    public IntelligenceProcessingPolicy ProcessingPolicy { get; set; } = IntelligenceProcessingPolicy.Manual;

    /// <summary>Pause background local AI work while Windows reports battery power.</summary>
    public bool PauseOnBattery { get; set; } = true;

    /// <summary>Run background local AI work only while the system is idle.</summary>
    public bool IdleOnly { get; set; } = true;

    /// <summary>Local semantic text/code search.</summary>
    public IntelligenceModuleSettings SemanticSearch { get; set; } = new()
    {
        ModelId = "qwen3-embedding-0.6b",
        ModelName = "qwen3-embedding:0.6b",
        MinimumSimilarity = 0.30,
        MaxResults = 40,
    };

    /// <summary>Local visual/image similarity search.</summary>
    public IntelligenceModuleSettings VisualSearch { get; set; } = new()
    {
        ModelId = "siglip2-base-patch16-224",
        ModelPath = "%LOCALAPPDATA%\\NEXUS\\Models\\siglip2-base-patch16-224",
        MinimumSimilarity = 0.22,
        ProcessingPolicy = IntelligenceProcessingPolicy.Manual,
    };

    /// <summary>Local speech-to-text transcription.</summary>
    public IntelligenceModuleSettings SpeechTranscription { get; set; } = new()
    {
        ModelId = "whisper-small",
        ModelPath = "%LOCALAPPDATA%\\NEXUS\\Models\\whisper-small\\ggml-small.bin",
        ProcessingPolicy = IntelligenceProcessingPolicy.Manual,
    };

    /// <summary>Local natural-language query parsing.</summary>
    public IntelligenceModuleSettings QueryInterpreter { get; set; } = new()
    {
        ModelId = "qwen3-4b",
        ModelName = "qwen3:4b",
    };

    /// <summary>Folders opted into background intelligence processing.</summary>
    public List<string> SelectedScopes { get; set; } = [];
}

/// <summary>Which processor optional local models should prefer.</summary>
public enum IntelligenceDevice
{
    /// <summary>Let each runtime choose. In practice this means CPU today.</summary>
    Automatic = 0,

    /// <summary>Force CPU execution.</summary>
    Cpu,

    /// <summary>Prefer GPU execution where the runtime supports it, falling back to CPU.</summary>
    Gpu,
}

/// <summary>External media tooling NEXUS uses for video and audio details.</summary>
public sealed class MediaSettings
{
    /// <summary>
    /// Folder containing ffmpeg.exe and ffprobe.exe. Empty means NEXUS looks in its own
    /// component folder first, then the system PATH.
    /// </summary>
    public string FfmpegDirectory { get; set; } = string.Empty;

    /// <summary>Read duration, resolution and codec details from video and audio files.</summary>
    public bool ReadMediaMetadata { get; set; } = true;
}

/// <summary>The complete NEXUS configuration document.</summary>
public sealed class NexusSettings
{
    /// <summary>
    /// Current schema version understood by this build.
    ///
    /// v1 shipped with NEXUS 1.0. v2 adds media tooling and the intelligence device
    /// preference, and repairs web-search documents that named an endpoint without ever
    /// selecting the backend.
    /// </summary>
    public const int CurrentVersion = 2;

    /// <summary>Schema version of the document as loaded.</summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>True once the first-run flow has been completed.</summary>
    public bool OnboardingCompleted { get; set; }

    /// <summary>General behaviour.</summary>
    public GeneralSettings General { get; set; } = new();

    /// <summary>Visual preferences.</summary>
    public AppearanceSettings Appearance { get; set; } = new();

    /// <summary>Search behaviour.</summary>
    public SearchSettings Search { get; set; } = new();

    /// <summary>Indexing scope and limits.</summary>
    public IndexSettings Index { get; set; } = new();

    /// <summary>Remote providers.</summary>
    public ProvidersSettings Providers { get; set; } = new();

    /// <summary>Privacy controls.</summary>
    public PrivacySettings Privacy { get; set; } = new();

    /// <summary>Safe updater configuration.</summary>
    public UpdateSettings Updates { get; set; } = new();

    /// <summary>Optional local-only intelligence configuration.</summary>
    public IntelligenceSettings Intelligence { get; set; } = new();

    /// <summary>External media tooling.</summary>
    public MediaSettings Media { get; set; } = new();

    /// <summary>Deep copy, used so the settings UI can edit a draft and cancel cleanly.</summary>
    public NexusSettings Clone()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(this, SettingsSerialization.Options);
        return System.Text.Json.JsonSerializer.Deserialize<NexusSettings>(json, SettingsSerialization.Options)
            ?? new NexusSettings();
    }
}

/// <summary>Shared JSON options so settings round-trip identically everywhere.</summary>
public static class SettingsSerialization
{
    /// <summary>Serializer options: indented, camel-cased, enums written as names.</summary>
    public static readonly System.Text.Json.JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };
}
