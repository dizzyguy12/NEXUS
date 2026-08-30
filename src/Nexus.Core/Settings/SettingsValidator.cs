namespace Nexus.Core.Settings;

using Nexus.Core.Release;

/// <summary>A single problem found while validating a settings document.</summary>
/// <param name="Path">Dotted path of the offending property.</param>
/// <param name="Message">What was wrong.</param>
/// <param name="Corrected">True when the value was clamped or replaced rather than rejected.</param>
public sealed record SettingsIssue(string Path, string Message, bool Corrected);

/// <summary>
/// Validates and repairs a settings document. Repair rather than rejection is deliberate:
/// a single out-of-range number must never stop NEXUS from starting.
/// </summary>
public static class SettingsValidator
{
    /// <summary>
    /// Clamps every bounded value into range and drops entries that cannot be honoured.
    /// Mutates <paramref name="settings"/> and returns the list of corrections made.
    /// </summary>
    public static IReadOnlyList<SettingsIssue> Validate(NexusSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var issues = new List<SettingsIssue>();

        if (settings.Version is < 1 or > NexusSettings.CurrentVersion)
        {
            issues.Add(new SettingsIssue(
                "version",
                $"Unsupported settings version {settings.Version}; reset to {NexusSettings.CurrentVersion}.",
                Corrected: true));
            settings.Version = NexusSettings.CurrentVersion;
        }

        settings.General ??= new GeneralSettings();
        settings.Appearance ??= new AppearanceSettings();
        settings.Search ??= new SearchSettings();
        settings.Index ??= new IndexSettings();
        settings.Providers ??= new ProvidersSettings();
        settings.Privacy ??= new PrivacySettings();
        settings.Updates ??= new UpdateSettings();
        settings.Intelligence ??= new IntelligenceSettings();
        settings.Media ??= new MediaSettings();

        // A release only exposes the modules it actually ships. Turning these off here,
        // rather than merely hiding a switch, means a settings file carried over from a
        // later release cannot quietly enable a module this build does not contain.
        if (!ReleaseFeatures.Intelligence && settings.Intelligence.Enabled)
        {
            settings.Intelligence.Enabled = false;
            issues.Add(new SettingsIssue(
                "intelligence.enabled",
                "Local intelligence is a NEXUS 2.0 feature and was turned off.",
                Corrected: true));
        }

        if (!ReleaseFeatures.Ocr && settings.Index.Ocr.Policy != OcrProcessingPolicy.Disabled)
        {
            settings.Index.Ocr.Policy = OcrProcessingPolicy.Disabled;
            issues.Add(new SettingsIssue(
                "index.ocr.policy",
                "Local OCR is a NEXUS 1.5 feature and was turned off.",
                Corrected: true));
        }

        if (!ReleaseFeatures.QuickSearch && settings.General.EnableGlobalHotkey)
        {
            settings.General.EnableGlobalHotkey = false;
            issues.Add(new SettingsIssue(
                "general.enableGlobalHotkey",
                "Quick search is a NEXUS 1.5 feature and was turned off.",
                Corrected: true));
        }

        if (!ReleaseFeatures.SafeUpdater && settings.Updates.CheckAutomatically)
        {
            settings.Updates.CheckAutomatically = false;
            issues.Add(new SettingsIssue(
                "updates.checkAutomatically",
                "Automatic update checks are a NEXUS 1.5 feature and were turned off.",
                Corrected: true));
        }


        // Appearance
        Clamp(settings.Appearance.InterfaceScale, 0.8, 1.5, "appearance.interfaceScale", issues,
            v => settings.Appearance.InterfaceScale = v);
        Clamp(settings.Appearance.GlowIntensity, 0.0, 1.0, "appearance.glowIntensity", issues,
            v => settings.Appearance.GlowIntensity = v);

        // Search
        Clamp(settings.Search.MaxResults, 20, 2000, "search.maxResults", issues,
            v => settings.Search.MaxResults = v);
        Clamp(settings.Search.MaxResultsPerProvider, 10, 500, "search.maxResultsPerProvider", issues,
            v => settings.Search.MaxResultsPerProvider = v);
        Clamp(settings.Search.DebounceMilliseconds, 0, 2000, "search.debounceMilliseconds", issues,
            v => settings.Search.DebounceMilliseconds = v);
        Clamp(settings.Search.HistoryLimit, 0, 5000, "search.historyLimit", issues,
            v => settings.Search.HistoryLimit = v);
        Clamp(settings.Search.ProviderTimeoutSeconds, 2, 120, "search.providerTimeoutSeconds", issues,
            v => settings.Search.ProviderTimeoutSeconds = v);

        // Index
        Clamp(settings.Index.MaxContentFileSizeMb, 1, 512, "index.maxContentFileSizeMb", issues,
            v => settings.Index.MaxContentFileSizeMb = v);
        Clamp(settings.Index.MaxContentCharacters, 1_000, 2_000_000, "index.maxContentCharacters", issues,
            v => settings.Index.MaxContentCharacters = v);
        Clamp(settings.Index.ReconcileIntervalMinutes, 5, 1440, "index.reconcileIntervalMinutes", issues,
            v => settings.Index.ReconcileIntervalMinutes = v);
        settings.Index.Ocr ??= new OcrSettings();
        settings.Index.Ocr.Language = string.IsNullOrWhiteSpace(settings.Index.Ocr.Language)
            ? "eng"
            : settings.Index.Ocr.Language.Trim().ToLowerInvariant();
        if (!string.Equals(settings.Index.Ocr.Language, "eng", StringComparison.OrdinalIgnoreCase))
        {
            settings.Index.Ocr.Language = "eng";
            issues.Add(new SettingsIssue(
                "index.ocr.language",
                "Only bundled English OCR data is available in NEXUS 1.5; reset to eng.",
                Corrected: true));
        }

        Clamp(settings.Index.Ocr.MaxImageFileSizeMb, 1, 128, "index.ocr.maxImageFileSizeMb", issues,
            v => settings.Index.Ocr.MaxImageFileSizeMb = v);
        Clamp(settings.Index.Ocr.MaxCharacters, 1_000, 200_000, "index.ocr.maxCharacters", issues,
            v => settings.Index.Ocr.MaxCharacters = v);
        settings.Index.Ocr.SelectedFolders = Distinct(
            settings.Index.Ocr.SelectedFolders,
            "index.ocr.selectedFolders",
            issues);

        settings.Index.Locations = Distinct(settings.Index.Locations, "index.locations", issues);
        settings.Index.PausedLocations = Distinct(settings.Index.PausedLocations, "index.pausedLocations", issues);
        settings.Index.Exclusions = settings.Index.Exclusions?
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [.. IndexSettings.DefaultExclusions];

        // Providers
        Clamp(settings.Providers.CacheMinutes, 0, 1440, "providers.cacheMinutes", issues,
            v => settings.Providers.CacheMinutes = v);
        settings.Providers.GitHub ??= new ProviderSettings();
        settings.Providers.YouTube ??= new ProviderSettings();
        settings.Providers.Web ??= new ProviderSettings();
        settings.Providers.Browser ??= new ProviderSettings();

        // Intelligence
        settings.Intelligence.SemanticSearch ??= new IntelligenceModuleSettings();
        settings.Intelligence.VisualSearch ??= new IntelligenceModuleSettings();
        settings.Intelligence.SpeechTranscription ??= new IntelligenceModuleSettings();
        settings.Intelligence.QueryInterpreter ??= new IntelligenceModuleSettings();
        RepairModule(settings.Intelligence.SemanticSearch, "qwen3-embedding-0.6b", "qwen3-embedding:0.6b", string.Empty, "intelligence.semanticSearch", issues);
        RepairModule(settings.Intelligence.VisualSearch, "siglip2-base-patch16-224", string.Empty, "%LOCALAPPDATA%\\NEXUS\\Models\\siglip2-base-patch16-224", "intelligence.visualSearch", issues);
        RepairModule(settings.Intelligence.SpeechTranscription, "whisper-small", string.Empty, "%LOCALAPPDATA%\\NEXUS\\Models\\whisper-small\\ggml-small.bin", "intelligence.speechTranscription", issues);
        RepairModule(settings.Intelligence.QueryInterpreter, "qwen3-4b", "qwen3:4b", string.Empty, "intelligence.queryInterpreter", issues);
        settings.Intelligence.SelectedScopes = Distinct(
            settings.Intelligence.SelectedScopes,
            "intelligence.selectedScopes",
            issues);
        settings.Intelligence.ManifestPath = settings.Intelligence.ManifestPath?.Trim() ?? string.Empty;

        // A web backend can only be active if one was chosen.
        if (settings.Providers.Web.Enabled && settings.Providers.WebBackend == WebSearchBackend.None)
        {
            settings.Providers.Web.Enabled = false;
            issues.Add(new SettingsIssue(
                "providers.web.enabled",
                "Web search was enabled without a backend; disabled until one is selected.",
                Corrected: true));
        }

        // Privacy switches are authoritative over the features they gate.
        if (!settings.Privacy.StoreSearchHistory && settings.Search.KeepHistory)
        {
            settings.Search.KeepHistory = false;
            issues.Add(new SettingsIssue(
                "search.keepHistory",
                "History disabled to honour the privacy setting.",
                Corrected: true));
        }

        if (!settings.Privacy.StoreProviderCache && settings.Providers.EnableCache)
        {
            settings.Providers.EnableCache = false;
            issues.Add(new SettingsIssue(
                "providers.enableCache",
                "Provider cache disabled to honour the privacy setting.",
                Corrected: true));
        }

        if (string.IsNullOrWhiteSpace(settings.General.GlobalHotkey))
        {
            settings.General.GlobalHotkey = "Ctrl+Space";
        }

        settings.Updates.ManifestUrl = settings.Updates.ManifestUrl?.Trim() ?? string.Empty;
        if (settings.Updates.ManifestUrl.Length > 0
            && (!Uri.TryCreate(settings.Updates.ManifestUrl, UriKind.Absolute, out var updateUri)
                || updateUri.Scheme != Uri.UriSchemeHttps))
        {
            settings.Updates.ManifestUrl = string.Empty;
            issues.Add(new SettingsIssue(
                "updates.manifestUrl",
                "Update manifest must be an HTTPS URL; update checks disabled.",
                Corrected: true));
        }

        return issues;
    }

    private static void RepairModule(
        IntelligenceModuleSettings module,
        string defaultModelId,
        string defaultModelName,
        string defaultModelPath,
        string path,
        List<SettingsIssue> issues)
    {
        module.ModelId = module.ModelId?.Trim() ?? string.Empty;
        module.ModelName = string.IsNullOrWhiteSpace(module.ModelName)
            ? defaultModelName
            : module.ModelName.Trim();
        module.ModelPath = string.IsNullOrWhiteSpace(module.ModelPath)
            ? defaultModelPath
            : module.ModelPath.Trim();
        module.SelectedFolders = Distinct(module.SelectedFolders, path + ".selectedFolders", issues);
        Clamp(module.MaxResults, 1, 200, path + ".maxResults", issues, v => module.MaxResults = v);
        Clamp(module.MinimumSimilarity, 0.0, 1.0, path + ".minimumSimilarity", issues, v => module.MinimumSimilarity = v);

        if (module.ModelId.Length > 0)
        {
            return;
        }

        module.ModelId = defaultModelId;
        module.Enabled = false;
        issues.Add(new SettingsIssue(
            path + ".modelId",
            "Missing model id; restored the default model and disabled the module.",
            Corrected: true));
    }

    private static List<string> Distinct(List<string>? values, string path, List<SettingsIssue> issues)
    {
        if (values is null)
        {
            return [];
        }

        var cleaned = values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (cleaned.Count != values.Count)
        {
            issues.Add(new SettingsIssue(path, "Removed blank or duplicate entries.", Corrected: true));
        }

        return cleaned;
    }

    private static void Clamp(int value, int min, int max, string path, List<SettingsIssue> issues, Action<int> assign)
    {
        var clamped = Math.Clamp(value, min, max);
        if (clamped != value)
        {
            issues.Add(new SettingsIssue(path, $"{value} is outside {min}–{max}; using {clamped}.", Corrected: true));
            assign(clamped);
        }
    }

    private static void Clamp(double value, double min, double max, string path, List<SettingsIssue> issues, Action<double> assign)
    {
        var clamped = double.IsFinite(value) ? Math.Clamp(value, min, max) : min;
        if (!double.IsFinite(value) || Math.Abs(clamped - value) > double.Epsilon)
        {
            issues.Add(new SettingsIssue(path, $"{value} is outside {min}–{max}; using {clamped}.", Corrected: true));
            assign(clamped);
        }
    }
}
