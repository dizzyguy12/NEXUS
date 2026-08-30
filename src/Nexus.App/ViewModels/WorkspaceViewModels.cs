namespace Nexus.App.ViewModels;

using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nexus.App.Infrastructure;
using Nexus.App.Services;
using Nexus.Core;
using Nexus.Core.Activity;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Core.Projects;
using Nexus.Core.Providers;
using Nexus.Core.Release;
using Nexus.Core.Settings;
using Nexus.Indexing;
using Nexus.Intelligence.Indexing;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Runtime;
using Nexus.Intelligence.VectorSearch;
using Nexus.Providers.Local;
using Nexus.Search;
using Nexus.Storage;

/// <summary>
/// Discover: recently indexed items, frequently opened items and recent searches.
///
/// Everything here is derived from the local index and the user's own history. There are
/// no invented statistics and no trend graphs that measure nothing.
/// </summary>
public sealed class DiscoverViewModel : ObservableObject
{
    private readonly IIndexStore _index;
    private readonly ILibraryStore _library;
    private readonly ResultActionService _actions;
    private readonly ILogger<DiscoverViewModel> _logger;
    private bool _isLoading;

    /// <summary>Creates the view model.</summary>
    public DiscoverViewModel(
        IIndexStore index,
        ILibraryStore library,
        ResultActionService actions,
        ILogger<DiscoverViewModel> logger)
    {
        _index = index;
        _library = library;
        _actions = actions;
        _logger = logger;

        OpenCommand = new AsyncRelayCommand(
            async parameter => await _actions.OpenAsync((parameter as ResultItemViewModel)?.Result));
    }

    /// <summary>Most recently indexed files.</summary>
    public ObservableCollection<ResultItemViewModel> RecentlyIndexed { get; } = [];

    /// <summary>Projects touched most recently.</summary>
    public ObservableCollection<DetectedProject> RecentProjects { get; } = [];

    /// <summary>Files the user opens most often.</summary>
    public ObservableCollection<ResultItemViewModel> FrequentlyOpened { get; } = [];

    /// <summary>Recent queries.</summary>
    public ObservableCollection<SearchHistoryEntry> RecentSearches { get; } = [];

    /// <summary>Opens an item.</summary>
    public AsyncRelayCommand OpenCommand { get; }

    /// <summary>True while the workspace is loading.</summary>
    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    /// <summary>True when the index has nothing to show yet.</summary>
    public bool IsEmpty => !IsLoading
        && RecentlyIndexed.Count == 0
        && RecentProjects.Count == 0
        && FrequentlyOpened.Count == 0;

    /// <summary>Reloads every panel.</summary>
    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var recent = await _index.GetRecentlyIndexedAsync(24);
            Fill(RecentlyIndexed, recent);

            var frequent = await _index.GetFrequentlyOpenedAsync(12);
            Fill(FrequentlyOpened, frequent);

            var projects = await _index.GetProjectsAsync();
            RecentProjects.Clear();
            foreach (var project in projects.OrderByDescending(p => p.ModifiedUtc).Take(8))
            {
                RecentProjects.Add(project);
            }

            var history = await _library.GetHistoryAsync(10);
            RecentSearches.Clear();
            foreach (var entry in history)
            {
                RecentSearches.Add(entry);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Discover could not be loaded.");
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private static void Fill(ObservableCollection<ResultItemViewModel> target, IReadOnlyList<IndexedFile> files)
    {
        target.Clear();
        var ordinal = 1;
        foreach (var file in files)
        {
            target.Add(new ResultItemViewModel(LocalSearchProvider.ToResult(new IndexMatch(file, 0)), ordinal++));
        }
    }
}

/// <summary>Projects workspace: a genuine browser over detected project roots.</summary>
public sealed class ProjectsViewModel : ObservableObject
{
    private readonly IIndexStore _index;
    private readonly Nexus.Platform.Windows.IShellService _shell;
    private readonly IToastService _toasts;
    private readonly ILogger<ProjectsViewModel> _logger;
    private ProjectKind? _kindFilter;
    private string _filterText = string.Empty;
    private DetectedProject? _selected;
    private bool _isLoading;

    /// <summary>Creates the view model.</summary>
    public ProjectsViewModel(
        IIndexStore index,
        Nexus.Platform.Windows.IShellService shell,
        IToastService toasts,
        ILogger<ProjectsViewModel> logger)
    {
        _index = index;
        _shell = shell;
        _toasts = toasts;
        _logger = logger;

        OpenCommand = new RelayCommand(parameter => Open(Resolve(parameter)));
        RevealCommand = new RelayCommand(parameter => Reveal(Resolve(parameter)));
        OpenInEditorCommand = new RelayCommand(parameter => OpenInEditor(Resolve(parameter)));
        ToggleFavoriteCommand = new AsyncRelayCommand(
            async parameter => await ToggleFavoriteAsync(Resolve(parameter)));
        SetKindFilterCommand = new RelayCommand(parameter =>
        {
            _kindFilter = parameter as ProjectKind?;
            ApplyFilter();
        });
    }

    /// <summary>Projects after filtering.</summary>
    public ObservableCollection<DetectedProject> Projects { get; } = [];

    /// <summary>Distinct kinds present in the index, for the filter chips.</summary>
    public ObservableCollection<ProjectKind> AvailableKinds { get; } = [];

    private List<DetectedProject> All { get; set; } = [];

    /// <summary>Opens a project with its default handler.</summary>
    public RelayCommand OpenCommand { get; }

    /// <summary>Reveals a project folder.</summary>
    public RelayCommand RevealCommand { get; }

    /// <summary>Opens a project in the detected editor.</summary>
    public RelayCommand OpenInEditorCommand { get; }

    /// <summary>Pins or unpins a project.</summary>
    public AsyncRelayCommand ToggleFavoriteCommand { get; }

    /// <summary>Filters by project kind.</summary>
    public RelayCommand SetKindFilterCommand { get; }

    /// <summary>Free-text filter over project names and paths.</summary>
    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value))
            {
                ApplyFilter();
            }
        }
    }

    /// <summary>The focused project.</summary>
    public DetectedProject? Selected
    {
        get => _selected;
        set => SetProperty(ref _selected, value);
    }

    /// <summary>True while loading.</summary>
    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    /// <summary>True when no projects were detected at all.</summary>
    public bool IsEmpty => !IsLoading && All.Count == 0;

    /// <summary>True when a filter hid everything.</summary>
    public bool IsFilteredEmpty => !IsLoading && All.Count > 0 && Projects.Count == 0;

    /// <summary>Reloads projects from the index.</summary>
    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            All = [.. await _index.GetProjectsAsync()];

            AvailableKinds.Clear();
            foreach (var kind in All.Select(p => p.Kind).Distinct().OrderBy(ProjectKinds.Label, StringComparer.Ordinal))
            {
                AvailableKinds.Add(kind);
            }

            ApplyFilter();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Projects could not be loaded.");
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(IsFilteredEmpty));
        }
    }

    private void ApplyFilter()
    {
        var text = FilterText.Trim();

        var filtered = All.Where(p =>
            (_kindFilter is null || p.Kind == _kindFilter)
            && (text.Length == 0
                || p.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                || p.Path.Contains(text, StringComparison.OrdinalIgnoreCase)));

        Projects.Clear();
        foreach (var project in filtered)
        {
            Projects.Add(project);
        }

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsFilteredEmpty));
    }

    private DetectedProject? Resolve(object? parameter) => parameter as DetectedProject ?? Selected;

    private void Open(DetectedProject? project)
    {
        if (project is null)
        {
            return;
        }

        // Launch the marker file when there is one — a .uproject or .sln opens the right
        // application — and fall back to the folder otherwise.
        var target = project.MarkerPath is { Length: > 0 } marker && File.Exists(marker)
            ? marker
            : project.Path;

        if (!_shell.OpenPath(target))
        {
            _toasts.Show(ToastKind.Warning, project.Name, "That project folder is no longer available.");
        }
    }

    private void Reveal(DetectedProject? project)
    {
        if (project is not null && !_shell.RevealInExplorer(project.Path))
        {
            _toasts.Show(ToastKind.Warning, project.Name, "That project folder is no longer available.");
        }
    }

    private void OpenInEditor(DetectedProject? project)
    {
        if (project is not null && !_shell.OpenInEditor(project.Path))
        {
            _toasts.Show(ToastKind.Warning, project.Name, "That project folder could not be opened.");
        }
    }

    private async Task ToggleFavoriteAsync(DetectedProject? project)
    {
        if (project is null)
        {
            return;
        }

        project.IsFavorite = !project.IsFavorite;
        await _index.SetProjectFavoriteAsync(project.Id, project.IsFavorite);
        await RefreshAsync();
    }
}

/// <summary>A provider row on the Sources workspace.</summary>
public sealed class SourceRowViewModel : ObservableObject
{
    private ProviderStatus _status;
    private bool _isEnabled;

    /// <summary>Creates the row.</summary>
    public SourceRowViewModel(ProviderDescriptor descriptor, ProviderStatus status, bool isEnabled)
    {
        Descriptor = descriptor;
        _status = status;
        _isEnabled = isEnabled;
    }

    /// <summary>The described provider.</summary>
    public ProviderDescriptor Descriptor { get; }

    /// <summary>Provider identifier.</summary>
    public string Id => Descriptor.Id;

    /// <summary>Provider name.</summary>
    public string Name => Descriptor.DisplayName;

    /// <summary>What this source covers.</summary>
    public string Description => Descriptor.Description;

    /// <summary>True when the provider requires network access.</summary>
    public bool IsRemote => Descriptor.IsRemote;

    /// <summary>Current provider status.</summary>
    public ProviderStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(Health));
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(StatusDetail));
                OnPropertyChanged(nameof(LastSuccessText));
            }
        }
    }

    /// <summary>Whether the user has this provider switched on.</summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    /// <summary>Health used for the status dot.</summary>
    public ProviderHealth Health => Status.Health;

    /// <summary>Upper-case status word shown beside the name.</summary>
    public string StatusLabel => Status.Health switch
    {
        ProviderHealth.Ready => "CONNECTED",
        ProviderHealth.Disabled => "DISABLED",
        ProviderHealth.NotConfigured => "NOT CONFIGURED",
        ProviderHealth.Offline => "OFFLINE",
        ProviderHealth.RateLimited => "RATE LIMITED",
        ProviderHealth.Unauthorized => "AUTH FAILED",
        _ => "ERROR",
    };

    /// <summary>Plain-language detail line.</summary>
    public string StatusDetail => Status.Message;

    /// <summary>When this provider last returned results.</summary>
    public string LastSuccessText =>
        Status.LastSuccessUtc is { } value ? $"Last result {Format.Relative(value)}" : "No results yet";

    /// <summary>True when the provider needs credentials it does not have.</summary>
    public bool NeedsSetup => Status.Health == ProviderHealth.NotConfigured;
}

/// <summary>Sources workspace: what NEXUS can search, and whether each source is working.</summary>
public sealed class SourcesViewModel : ObservableObject
{
    private readonly ISearchOrchestrator _orchestrator;
    private readonly ISettingsService _settings;
    private readonly IToastService _toasts;
    private readonly ILogger<SourcesViewModel> _logger;
    private bool _isRefreshing;

    /// <summary>Creates the view model.</summary>
    public SourcesViewModel(
        ISearchOrchestrator orchestrator,
        ISettingsService settings,
        IToastService toasts,
        ILogger<SourcesViewModel> logger)
    {
        _orchestrator = orchestrator;
        _settings = settings;
        _toasts = toasts;
        _logger = logger;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        ToggleCommand = new AsyncRelayCommand(async parameter =>
        {
            if (parameter is SourceRowViewModel row)
            {
                await SetEnabledAsync(row, !row.IsEnabled);
            }
        });
    }

    /// <summary>All registered providers.</summary>
    public ObservableCollection<SourceRowViewModel> Sources { get; } = [];

    /// <summary>Re-checks every provider's status.</summary>
    public AsyncRelayCommand RefreshCommand { get; }

    /// <summary>Enables or disables a provider.</summary>
    public AsyncRelayCommand ToggleCommand { get; }

    /// <summary>True while a refresh is running.</summary>
    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set => SetProperty(ref _isRefreshing, value);
    }

    /// <summary>Re-reads provider status.</summary>
    public async Task RefreshAsync()
    {
        IsRefreshing = true;
        try
        {
            await _orchestrator.RefreshProvidersAsync(CancellationToken.None);

            Sources.Clear();
            foreach (var provider in _orchestrator.Providers)
            {
                Sources.Add(new SourceRowViewModel(
                    provider.Descriptor,
                    provider.Status,
                    IsProviderEnabled(provider.Descriptor.Id)));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Provider status could not be refreshed.");
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    private bool IsProviderEnabled(string id)
    {
        var providers = _settings.Current.Providers;
        return id switch
        {
            "github" => providers.GitHub.Enabled,
            "youtube" => providers.YouTube.Enabled,
            "web" => providers.Web.Enabled,
            "browser" => providers.Browser.Enabled,
            // Local sources are the product's reason to exist and are always on.
            _ => true,
        };
    }

    private async Task SetEnabledAsync(SourceRowViewModel row, bool enabled)
    {
        if (!row.IsRemote && row.Id != "browser")
        {
            _toasts.Show(ToastKind.Info, "Local sources are always available",
                "Change what gets indexed on the Index screen instead.");
            return;
        }

        await _settings.UpdateAsync(s =>
        {
            switch (row.Id)
            {
                case "github":
                    s.Providers.GitHub.Enabled = enabled;
                    break;
                case "youtube":
                    s.Providers.YouTube.Enabled = enabled;
                    break;
                case "web":
                    s.Providers.Web.Enabled = enabled;
                    break;
                case "browser":
                    s.Providers.Browser.Enabled = enabled;
                    break;
            }
        });

        row.IsEnabled = enabled;
        await RefreshAsync();

        _toasts.Show(ToastKind.Info, enabled ? $"{row.Name} enabled" : $"{row.Name} disabled");
    }
}

/// <summary>One row in the optional local intelligence model manager.</summary>
public sealed class IntelligenceModelRow
{
    /// <summary>Creates the row.</summary>
    public IntelligenceModelRow(IntelligenceModelCard card) => Card = card;

    /// <summary>Live model card.</summary>
    public IntelligenceModelCard Card { get; }

    /// <summary>Catalog id.</summary>
    public string Id => Card.Id;

    /// <summary>Model display name.</summary>
    public string Name => Card.Name;

    /// <summary>Owning module.</summary>
    public string Module => Card.Manifest.Module switch
    {
        IntelligenceModule.Semantic => "Semantic",
        IntelligenceModule.Visual => "Visual",
        IntelligenceModule.Speech => "Speech",
        IntelligenceModule.QueryInterpreter => "Query",
        _ => Card.Manifest.Module.ToString(),
    };

    /// <summary>
    /// The single word shown on the card.
    ///
    /// "Installed" and "Ready" are deliberately different words. Files on disk only prove a
    /// download finished; Ready appears only after NEXUS has actually run the model.
    /// </summary>
    public string Status => Card.StatusLabel;

    /// <summary>What the last readiness check established, in plain language.</summary>
    public string Readiness => Card.Readiness.Message;

    /// <summary>Technical detail from the last readiness check, for diagnostics only.</summary>
    public string ReadinessDetail => Card.Readiness.Detail ?? string.Empty;

    /// <summary>When the model was last actually exercised.</summary>
    public string LastChecked => Card.Readiness.CheckedUtc is { } checkedUtc
        ? Format.Relative(checkedUtc)
        : "Never";

    /// <summary>True only when real local inference has succeeded.</summary>
    public bool IsReady => Card.Readiness.State == ModelRuntimeState.Ready;

    /// <summary>License shown in the model catalog.</summary>
    public string License => Card.Manifest.License;

    /// <summary>Approximate model size from the catalog.</summary>
    public string CatalogSize => Format.Bytes(Card.Manifest.ApproxDiskBytes);

    /// <summary>Installed bytes on disk.</summary>
    public string InstalledSize => Card.InstalledBytes > 0 ? Format.Bytes(Card.InstalledBytes) : string.Empty;

    /// <summary>RAM estimate from the catalog.</summary>
    public string RequiredRam => Format.Bytes(Card.Manifest.RequiredRamBytes);

    /// <summary>Local storage path.</summary>
    public string StoragePath => Card.StoragePath;

    /// <summary>Source model card URL.</summary>
    public string SourceUrl => Card.Manifest.SourceUrl;

    /// <summary>Runtime adapter status.</summary>
    public string Runtime => Card.Manifest.Runtime;

    /// <summary>Catalog purpose.</summary>
    public string Purpose => Card.Manifest.Purpose;

    /// <summary>Detailed install or verification state.</summary>
    public string Detail => Card.Detail;

    /// <summary>True when this catalog entry has files that can be installed.</summary>
    public bool CanInstall => Card.CanInstall;

    /// <summary>True when verified model files are installed.</summary>
    public bool IsInstalled => Card.IsInstalled && Card.Status != ModelInstallStatus.Corrupted;

    /// <summary>True when the owning module is enabled.</summary>
    public bool IsEnabled => Card.IsEnabled;
}

/// <summary>One measured intelligence runtime/index row.</summary>
public sealed record IntelligenceStatusRow(
    string Module,
    string Runtime,
    string Model,
    string Status,
    string Detail,
    string Storage);

/// <summary>Optional local intelligence model manager workspace.</summary>
public sealed class IntelligenceViewModel : ObservableObject
{
    private readonly IIntelligenceModelManager _models;
    private readonly ISemanticIndexingService _semanticIndexing;
    private readonly IVisualIndexingService _visualIndexing;
    private readonly ISpeechIndexingService _speechIndexing;
    private readonly IOllamaRuntime _ollama;
    private readonly IIntelligenceVectorStore _vectors;
    private readonly ISettingsService _settings;
    private readonly Nexus.Platform.Windows.IShellService _shell;
    private readonly IToastService _toasts;
    private readonly ILogger<IntelligenceViewModel> _logger;
    private IntelligenceModelRow? _selectedModel;
    private string _storageSummary = "Loading";
    private string _runtimeSummary = "Loading";
    private string _privacySummary = "Local only";
    private string _operationSummary = string.Empty;
    private bool _isBusy;

    /// <summary>Creates the model manager workspace.</summary>
    public IntelligenceViewModel(
        IIntelligenceModelManager models,
        ISemanticIndexingService semanticIndexing,
        IVisualIndexingService visualIndexing,
        ISpeechIndexingService speechIndexing,
        IOllamaRuntime ollama,
        IIntelligenceVectorStore vectors,
        ISettingsService settings,
        Nexus.Platform.Windows.IShellService shell,
        IToastService toasts,
        ILogger<IntelligenceViewModel> logger)
    {
        _models = models;
        _semanticIndexing = semanticIndexing;
        _visualIndexing = visualIndexing;
        _speechIndexing = speechIndexing;
        _ollama = ollama;
        _vectors = vectors;
        _settings = settings;
        _shell = shell;
        _toasts = toasts;
        _logger = logger;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        InstallCommand = new AsyncRelayCommand(InstallAsync);
        UninstallCommand = new AsyncRelayCommand(UninstallAsync);
        EnableCommand = new AsyncRelayCommand(EnableAsync);
        DisableCommand = new AsyncRelayCommand(DisableAsync);
        VerifyCommand = new AsyncRelayCommand(VerifyAsync);
        IndexSemanticBatchCommand = new AsyncRelayCommand(IndexSemanticBatchAsync);
        IndexVisualImagesCommand = new AsyncRelayCommand(IndexVisualImagesAsync);
        IndexVideoFramesCommand = new AsyncRelayCommand(IndexVideoFramesAsync);
        IndexSpeechBatchCommand = new AsyncRelayCommand(IndexSpeechBatchAsync);
        OpenModelFolderCommand = new RelayCommand(OpenModelFolder);
        ClearDerivedDataCommand = new AsyncRelayCommand(ClearDerivedDataAsync);
    }

    /// <summary>Models listed in the active catalog.</summary>
    public ObservableCollection<IntelligenceModelRow> Models { get; } = [];

    /// <summary>Measured runtime and index state for each local module.</summary>
    public ObservableCollection<IntelligenceStatusRow> Modules { get; } = [];

    /// <summary>Selected model.</summary>
    public IntelligenceModelRow? SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (SetProperty(ref _selectedModel, value))
            {
                OnPropertyChanged(nameof(SelectedDetails));
                OnPropertyChanged(nameof(SelectedTechnicalDetail));
                OnPropertyChanged(nameof(SelectedSource));
            }
        }
    }

    /// <summary>Model storage rollup.</summary>
    public string StorageSummary
    {
        get => _storageSummary;
        private set => SetProperty(ref _storageSummary, value);
    }

    /// <summary>Runtime rollup.</summary>
    public string RuntimeSummary
    {
        get => _runtimeSummary;
        private set => SetProperty(ref _runtimeSummary, value);
    }

    /// <summary>Privacy rollup.</summary>
    public string PrivacySummary
    {
        get => _privacySummary;
        private set => SetProperty(ref _privacySummary, value);
    }

    /// <summary>Current operation progress.</summary>
    public string OperationSummary
    {
        get => _operationSummary;
        private set => SetProperty(ref _operationSummary, value);
    }

    /// <summary>True while a model operation is running.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    /// <summary>Details for the selected model.</summary>
    public string SelectedDetails =>
        SelectedModel is null
            ? string.Empty
            : string.Join(Environment.NewLine, new[]
            {
                SelectedModel.Purpose,
                "Status: " + SelectedModel.Status,
                // Readiness is stated separately from install status because they answer
                // different questions: one is "are the files here", the other is
                // "did this model actually run".
                "Readiness: " + SelectedModel.Readiness,
                "Last checked: " + SelectedModel.LastChecked,
                "Runtime: " + SelectedModel.Runtime,
                "RAM: " + SelectedModel.RequiredRam,
                "Storage: " + (string.IsNullOrWhiteSpace(SelectedModel.InstalledSize) ? SelectedModel.CatalogSize : SelectedModel.InstalledSize),
                "License: " + SelectedModel.License,
                SelectedModel.Detail,
            }.Where(line => !string.IsNullOrWhiteSpace(line)));

    /// <summary>Technical detail behind the selected model's readiness, shown on request.</summary>
    public string SelectedTechnicalDetail => SelectedModel?.ReadinessDetail ?? string.Empty;

    /// <summary>Source URL for the selected model.</summary>
    public string SelectedSource => SelectedModel?.SourceUrl ?? string.Empty;

    /// <summary>Refreshes the catalog and local state.</summary>
    public AsyncRelayCommand RefreshCommand { get; }

    /// <summary>Installs the selected model.</summary>
    public AsyncRelayCommand InstallCommand { get; }

    /// <summary>Uninstalls the selected model.</summary>
    public AsyncRelayCommand UninstallCommand { get; }

    /// <summary>Enables the selected model's module.</summary>
    public AsyncRelayCommand EnableCommand { get; }

    /// <summary>Disables the selected model's module.</summary>
    public AsyncRelayCommand DisableCommand { get; }

    /// <summary>Verifies the selected model.</summary>
    public AsyncRelayCommand VerifyCommand { get; }

    /// <summary>Runs a bounded semantic indexing batch.</summary>
    public AsyncRelayCommand IndexSemanticBatchCommand { get; }

    /// <summary>Runs a bounded visual image indexing batch.</summary>
    public AsyncRelayCommand IndexVisualImagesCommand { get; }

    /// <summary>Runs a bounded representative video-frame indexing batch.</summary>
    public AsyncRelayCommand IndexVideoFramesCommand { get; }

    /// <summary>Runs a bounded speech transcription batch.</summary>
    public AsyncRelayCommand IndexSpeechBatchCommand { get; }

    /// <summary>Opens the local model folder.</summary>
    public RelayCommand OpenModelFolderCommand { get; }

    /// <summary>Clears derived local intelligence data.</summary>
    public AsyncRelayCommand ClearDerivedDataCommand { get; }

    /// <summary>Reloads models and rollups.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            var previous = SelectedModel?.Id;
            var cards = await _models.GetModelsAsync();
            Models.Clear();
            foreach (var card in cards)
            {
                Models.Add(new IntelligenceModelRow(card));
            }

            SelectedModel = previous is null
                ? Models.FirstOrDefault()
                : Models.FirstOrDefault(m => string.Equals(m.Id, previous, StringComparison.OrdinalIgnoreCase))
                    ?? Models.FirstOrDefault();

            var storage = await _models.GetStorageBytesAsync();
            var stats = await _vectors.GetStatisticsAsync();
            await LoadModuleStatusAsync(stats);
            var installed = Models.Count(m => m.IsInstalled);
            var enabled = Models.Count(m => m.IsEnabled);
            StorageSummary = $"{Format.Bytes(storage)} models · {Format.Bytes(stats.StorageBytes)} index DB";
            RuntimeSummary = enabled == 0
                ? $"{installed} installed / {Models.Count} listed"
                : $"{enabled} enabled / {installed} installed · {stats.SemanticChunks:N0} semantic chunks";
            PrivacySummary = _settings.Current.Intelligence.Enabled
                ? "Local intelligence enabled"
                : "Local intelligence off";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intelligence models could not be refreshed.");
            _toasts.Show(ToastKind.Error, "Intelligence could not refresh", ex.Message);
        }
    }

    private async Task LoadModuleStatusAsync(IntelligenceIndexStatistics stats)
    {
        Modules.Clear();

        var semantic = await _semanticIndexing.GetStatusAsync();
        Modules.Add(new IntelligenceStatusRow(
            "Semantic Search",
            semantic.Runtime,
            semantic.Model,
            StatusLabel(semantic.State),
            semantic.Message,
            $"{stats.SemanticChunks:N0} chunks"));

        var health = await _ollama.CheckHealthAsync();
        Modules.Add(new IntelligenceStatusRow(
            "Query Interpreter",
            "Ollama",
            IntelligenceDefaults.QueryInterpreterModel,
            health.ServiceReachable && health.Models.ContainsKey(IntelligenceDefaults.QueryInterpreterModel)
                ? "Ready"
                : StatusLabel(health.State),
            health.ServiceReachable
                ? (health.Models.ContainsKey(IntelligenceDefaults.QueryInterpreterModel)
                    ? "Qwen3-4B is present."
                    : $"Missing {IntelligenceDefaults.QueryInterpreterModel}.")
                : health.Message,
            "0 derived"));

        var visual = await _visualIndexing.GetStatusAsync();
        Modules.Add(new IntelligenceStatusRow(
            "Visual Search",
            visual.Runtime,
            visual.Model,
            StatusLabel(visual.State),
            visual.Message,
            $"{stats.VisualImages:N0} images · {stats.VideoFrames:N0} frames"));

        var speech = await _speechIndexing.GetStatusAsync();
        Modules.Add(new IntelligenceStatusRow(
            "Speech Search",
            speech.Runtime,
            speech.Model,
            StatusLabel(speech.State),
            speech.Message,
            $"{stats.TranscriptSegments:N0} transcript segments"));
    }

    private static string StatusLabel(IntelligenceRuntimeState state) => state switch
    {
        IntelligenceRuntimeState.NotInstalled => "Not Installed",
        IntelligenceRuntimeState.RuntimeMissing => "Runtime Missing",
        IntelligenceRuntimeState.ModelMissing => "Model Missing",
        IntelligenceRuntimeState.Available => "Available",
        IntelligenceRuntimeState.Loading => "Loading",
        IntelligenceRuntimeState.Ready => "Ready",
        IntelligenceRuntimeState.Indexing => "Indexing",
        IntelligenceRuntimeState.Paused => "Paused",
        IntelligenceRuntimeState.Degraded => "Degraded",
        IntelligenceRuntimeState.Error => "Error",
        IntelligenceRuntimeState.Disabled => "Disabled",
        _ => state.ToString(),
    };

    private async Task InstallAsync()
    {
        if (SelectedModel is not { } model)
        {
            return;
        }

        if (!model.CanInstall)
        {
            _toasts.Show(ToastKind.Warning, "Model install unavailable", model.Detail);
            return;
        }

        IsBusy = true;
        try
        {
            var progress = new Progress<ModelInstallProgress>(p =>
            {
                OperationSummary = p.BytesTotal is { } total && total > 0
                    ? $"{p.Message} · {Format.Bytes(p.BytesReceived)} / {Format.Bytes(total)}"
                    : p.Message;
            });
            await _models.InstallAsync(model.Id, progress);
            OperationSummary = "Installed " + model.Name;
            await RefreshAsync();
            _toasts.Show(ToastKind.Success, "Model installed", model.Name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Model install failed.");
            _toasts.Show(ToastKind.Warning, "Model install failed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task UninstallAsync()
    {
        if (SelectedModel is not { } model)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _models.UninstallAsync(model.Id);
            OperationSummary = "Removed " + model.Name;
            await RefreshAsync();
            _toasts.Show(ToastKind.Info, "Model removed", model.Name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Model uninstall failed.");
            _toasts.Show(ToastKind.Warning, "Model uninstall failed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task EnableAsync()
    {
        if (SelectedModel is not { } model)
        {
            return;
        }

        if (!model.IsInstalled)
        {
            if (!await TryEnableRuntimeModelAsync(model))
            {
                _toasts.Show(ToastKind.Warning, "Install the model first", model.Name);
                return;
            }

            await RefreshAsync();
            _toasts.Show(ToastKind.Success, "Model enabled", model.Name);
            return;
        }

        try
        {
            await _models.SetEnabledAsync(model.Id, true);
            await RefreshAsync();
            _toasts.Show(ToastKind.Success, "Model enabled", model.Name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Model enable failed.");
            _toasts.Show(ToastKind.Warning, "Model enable failed", ex.Message);
        }
    }

    private async Task<bool> TryEnableRuntimeModelAsync(IntelligenceModelRow model)
    {
        var health = await _ollama.CheckHealthAsync();
        if (model.Id.Equals(IntelligenceDefaults.SemanticModelId, StringComparison.OrdinalIgnoreCase)
            && health.ServiceReachable
            && health.Models.ContainsKey(IntelligenceDefaults.SemanticEmbeddingModel))
        {
            await _settings.UpdateAsync(s =>
            {
                s.Intelligence.Enabled = true;
                s.Intelligence.SemanticSearch.Enabled = true;
                s.Intelligence.SemanticSearch.ModelId = IntelligenceDefaults.SemanticModelId;
                s.Intelligence.SemanticSearch.ModelName = IntelligenceDefaults.SemanticEmbeddingModel;
            });
            return true;
        }

        if (model.Id.Equals(IntelligenceDefaults.QueryInterpreterModelId, StringComparison.OrdinalIgnoreCase)
            && health.ServiceReachable
            && health.Models.ContainsKey(IntelligenceDefaults.QueryInterpreterModel))
        {
            await _settings.UpdateAsync(s =>
            {
                s.Intelligence.Enabled = true;
                s.Intelligence.QueryInterpreter.Enabled = true;
                s.Intelligence.QueryInterpreter.ModelId = IntelligenceDefaults.QueryInterpreterModelId;
                s.Intelligence.QueryInterpreter.ModelName = IntelligenceDefaults.QueryInterpreterModel;
            });
            return true;
        }

        if (model.Id.Equals(IntelligenceDefaults.SigLipModelId, StringComparison.OrdinalIgnoreCase))
        {
            await _settings.UpdateAsync(s =>
            {
                s.Intelligence.Enabled = true;
                s.Intelligence.VisualSearch.Enabled = true;
                s.Intelligence.VisualSearch.ModelId = IntelligenceDefaults.SigLipModelId;
                s.Intelligence.VisualSearch.ModelPath = IntelligenceDefaults.DefaultSigLipDirectory;
            });

            var visual = await _visualIndexing.GetStatusAsync();
            if (visual.State == IntelligenceRuntimeState.Ready)
            {
                return true;
            }

            await _settings.UpdateAsync(s => s.Intelligence.VisualSearch.Enabled = false);
            _toasts.Show(ToastKind.Warning, "SigLIP runtime is not ready", visual.Detail ?? visual.Message);
            return false;
        }

        if (model.Id.Equals(IntelligenceDefaults.WhisperModelId, StringComparison.OrdinalIgnoreCase))
        {
            await _settings.UpdateAsync(s =>
            {
                s.Intelligence.Enabled = true;
                s.Intelligence.SpeechTranscription.Enabled = true;
                s.Intelligence.SpeechTranscription.ModelId = IntelligenceDefaults.WhisperModelId;
                s.Intelligence.SpeechTranscription.ModelPath = IntelligenceDefaults.DefaultWhisperModelFile;
            });

            var speech = await _speechIndexing.GetStatusAsync();
            if (speech.State == IntelligenceRuntimeState.Ready)
            {
                return true;
            }

            await _settings.UpdateAsync(s => s.Intelligence.SpeechTranscription.Enabled = false);
            _toasts.Show(ToastKind.Warning, "Whisper runtime is not ready", speech.Detail ?? speech.Message);
            return false;
        }

        return false;
    }

    private async Task DisableAsync()
    {
        if (SelectedModel is not { } model)
        {
            return;
        }

        try
        {
            await _models.SetEnabledAsync(model.Id, false);
            await RefreshAsync();
            _toasts.Show(ToastKind.Info, "Model disabled", model.Name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Model disable failed.");
            _toasts.Show(ToastKind.Warning, "Model disable failed", ex.Message);
        }
    }

    private async Task VerifyAsync()
    {
        if (SelectedModel is not { } model)
        {
            return;
        }

        try
        {
            await _models.VerifyAsync(model.Id);
            OperationSummary = "Verified " + model.Name;
            await RefreshAsync();
            _toasts.Show(ToastKind.Success, "Model verified", model.Name);
        }
        catch (Exception ex)
        {
            await RefreshAsync();
            _toasts.Show(ToastKind.Warning, "Model verification failed", ex.Message);
        }
    }

    private async Task IndexSemanticBatchAsync()
    {
        IsBusy = true;
        try
        {
            OperationSummary = "Semantic indexing started";
            var result = await _semanticIndexing.IndexBatchAsync(200);
            OperationSummary = result.Message + $" · {Format.Duration(result.Elapsed)}";
            await RefreshAsync();
            _toasts.Show(
                result.ChunksIndexed > 0 ? ToastKind.Success : ToastKind.Info,
                "Semantic indexing",
                result.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Semantic indexing failed.");
            _toasts.Show(ToastKind.Warning, "Semantic indexing failed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task IndexVisualImagesAsync()
    {
        IsBusy = true;
        try
        {
            OperationSummary = "Visual image indexing started";
            var result = await _visualIndexing.IndexImageBatchAsync(120);
            OperationSummary = result.Message + $" · {Format.Duration(result.Elapsed)}";
            await RefreshAsync();
            _toasts.Show(
                result.VectorsIndexed > 0 ? ToastKind.Success : ToastKind.Info,
                "Visual image indexing",
                result.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Visual image indexing failed.");
            _toasts.Show(ToastKind.Warning, "Visual image indexing failed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task IndexVideoFramesAsync()
    {
        IsBusy = true;
        try
        {
            OperationSummary = "Video-frame indexing started";
            var result = await _visualIndexing.IndexVideoFrameBatchAsync(40);
            OperationSummary = result.Message + $" · {Format.Duration(result.Elapsed)}";
            await RefreshAsync();
            _toasts.Show(
                result.VectorsIndexed > 0 ? ToastKind.Success : ToastKind.Info,
                "Video-frame indexing",
                result.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Video-frame indexing failed.");
            _toasts.Show(ToastKind.Warning, "Video-frame indexing failed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task IndexSpeechBatchAsync()
    {
        IsBusy = true;
        try
        {
            OperationSummary = "Speech transcription started";
            var result = await _speechIndexing.IndexBatchAsync(20);
            OperationSummary = result.Message + $" · {Format.Duration(result.Elapsed)}";
            await RefreshAsync();
            _toasts.Show(
                result.SegmentsIndexed > 0 ? ToastKind.Success : ToastKind.Info,
                "Speech transcription",
                result.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Speech transcription failed.");
            _toasts.Show(ToastKind.Warning, "Speech transcription failed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenModelFolder()
    {
        Directory.CreateDirectory(NexusPaths.ModelDirectory);
        _shell.OpenPath(NexusPaths.ModelDirectory);
    }

    private async Task ClearDerivedDataAsync()
    {
        await _vectors.ClearAsync();
        await _models.ClearDerivedDataAsync();
        OperationSummary = "Derived intelligence data cleared";
        await RefreshAsync();
        _toasts.Show(ToastKind.Success, "Derived data cleared");
    }
}

/// <summary>One provider row in the diagnostics center.</summary>
public sealed record DiagnosticProviderRow(
    string Name,
    string Status,
    string Reason,
    string Configuration,
    string LastSuccess,
    string LastAttempt,
    string Detail);

/// <summary>One bounded log line shown in diagnostics.</summary>
public sealed record DiagnosticLogLine(string Severity, string Component, string Message, string Raw);

/// <summary>Diagnostics center: provider health, local index state, logs and sanitized reports.</summary>
public sealed class DiagnosticsViewModel : ObservableObject
{
    private readonly ISearchOrchestrator _orchestrator;
    private readonly IIndexStore _index;
    private readonly IIndexingService _indexing;
    private readonly ISettingsService _settings;
    private readonly IOcrEngine _ocr;
    private readonly IClipboardService _clipboard;
    private readonly Nexus.Platform.Windows.IShellService _shell;
    private readonly IProviderCache _cache;
    private readonly INexusComponentManager _components;
    private readonly IWebSearchSetupService _webSetup;
    private readonly IIntelligenceModelManager _models;
    private readonly IToastService _toasts;
    private readonly ILogger<DiagnosticsViewModel> _logger;
    private string _logSearch = string.Empty;
    private string _severityFilter = "All";
    private string _indexSummary = "Loading";
    private string _providerSummary = string.Empty;
    private string _changeTrackingSummary = "Loading";
    private string _ocrSummary = "Loading";
    private string _componentSummary = "Loading";
    private string _webSummary = "Loading";
    private string _intelligenceSummary = "Loading";
    private bool _isBusy;
    private List<DiagnosticLogLine> _allLogs = [];

    /// <summary>Creates the diagnostics view model.</summary>
    public DiagnosticsViewModel(
        ISearchOrchestrator orchestrator,
        IIndexStore index,
        IIndexingService indexing,
        ISettingsService settings,
        IOcrEngine ocr,
        IClipboardService clipboard,
        Nexus.Platform.Windows.IShellService shell,
        IProviderCache cache,
        INexusComponentManager components,
        IWebSearchSetupService webSetup,
        IIntelligenceModelManager models,
        IToastService toasts,
        ILogger<DiagnosticsViewModel> logger)
    {
        _orchestrator = orchestrator;
        _index = index;
        _indexing = indexing;
        _settings = settings;
        _ocr = ocr;
        _clipboard = clipboard;
        _shell = shell;
        _cache = cache;
        _components = components;
        _webSetup = webSetup;
        _models = models;
        _toasts = toasts;
        _logger = logger;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        CopyReportCommand = new RelayCommand(CopyReport);
        OpenLogsCommand = new RelayCommand(() => _shell.OpenPath(NexusPaths.LogDirectory));
        ClearCacheCommand = new AsyncRelayCommand(ClearCacheAsync);
        InstallComponentCommand = new AsyncRelayCommand(
            parameter => InstallComponentAsync(parameter as string), _ => !IsBusy);
        RepairWebSearchCommand = new AsyncRelayCommand(RepairWebSearchAsync, () => !IsBusy);
    }

    /// <summary>Provider health details.</summary>
    public ObservableCollection<DiagnosticProviderRow> Providers { get; } = [];

    /// <summary>Per-location indexing backend details.</summary>
    public ObservableCollection<DiagnosticProviderRow> IndexingBackends { get; } = [];

    /// <summary>Filtered log lines.</summary>
    public ObservableCollection<DiagnosticLogLine> Logs { get; } = [];

    /// <summary>Severity filter options.</summary>
    public IReadOnlyList<string> SeverityOptions { get; } = ["All", "Info", "Warning", "Error"];

    /// <summary>Search text for log lines.</summary>
    public string LogSearch
    {
        get => _logSearch;
        set
        {
            if (SetProperty(ref _logSearch, value))
            {
                ApplyLogFilter();
            }
        }
    }

    /// <summary>Selected severity filter.</summary>
    public string SeverityFilter
    {
        get => _severityFilter;
        set
        {
            if (SetProperty(ref _severityFilter, value))
            {
                ApplyLogFilter();
            }
        }
    }

    /// <summary>Measured index health summary.</summary>
    public string IndexSummary
    {
        get => _indexSummary;
        private set => SetProperty(ref _indexSummary, value);
    }

    /// <summary>Provider rollup summary.</summary>
    public string ProviderSummary
    {
        get => _providerSummary;
        private set => SetProperty(ref _providerSummary, value);
    }

    /// <summary>Measured change-tracking backend summary.</summary>
    public string ChangeTrackingSummary
    {
        get => _changeTrackingSummary;
        private set => SetProperty(ref _changeTrackingSummary, value);
    }

    /// <summary>Measured local OCR runtime and index summary.</summary>
    public string OcrSummary
    {
        get => _ocrSummary;
        private set => SetProperty(ref _ocrSummary, value);
    }

    /// <summary>Optional third-party tool summary.</summary>
    public string ComponentSummary
    {
        get => _componentSummary;
        private set => SetProperty(ref _componentSummary, value);
    }

    /// <summary>Measured web search setup summary.</summary>
    public string WebSummary
    {
        get => _webSummary;
        private set => SetProperty(ref _webSummary, value);
    }

    /// <summary>Measured local intelligence summary. Empty in releases without it.</summary>
    public string IntelligenceSummary
    {
        get => _intelligenceSummary;
        private set => SetProperty(ref _intelligenceSummary, value);
    }

    /// <summary>True while a repair or install is running.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                // These commands report CanExecute through CommandManager, so one
                // invalidation re-evaluates all of them.
                System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>True when this release ships local intelligence.</summary>
    public static bool ShowsIntelligence => ReleaseFeatures.Intelligence;

    /// <summary>Optional tools such as FFmpeg, and the local model runtimes.</summary>
    public ObservableCollection<DiagnosticProviderRow> SystemComponents { get; } = [];

    /// <summary>Downloads and installs an optional component by id.</summary>
    public AsyncRelayCommand InstallComponentCommand { get; }

    /// <summary>Recreates the local web search service.</summary>
    public AsyncRelayCommand RepairWebSearchCommand { get; }

    /// <summary>Refreshes diagnostics.</summary>
    public AsyncRelayCommand RefreshCommand { get; }

    /// <summary>Copies a sanitized text report.</summary>
    public RelayCommand CopyReportCommand { get; }

    /// <summary>Opens the log folder.</summary>
    public RelayCommand OpenLogsCommand { get; }

    /// <summary>Clears provider cache when enabled.</summary>
    public AsyncRelayCommand ClearCacheCommand { get; }

    /// <summary>Reloads provider status, index statistics and bounded logs.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            await _orchestrator.RefreshProvidersAsync(CancellationToken.None);
            await LoadProvidersAsync();
            await LoadIndexAsync();
            await LoadChangeTrackingAsync();
            await LoadOcrAsync();
            await LoadSystemComponentsAsync();
            LoadLogs();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Diagnostics refresh failed.");
            _toasts.Show(ToastKind.Error, "Diagnostics could not refresh");
        }
    }

    private Task LoadProvidersAsync()
    {
        Providers.Clear();
        foreach (var provider in _orchestrator.Providers)
        {
            var descriptor = provider.Descriptor;
            var status = provider.Status;
            Providers.Add(new DiagnosticProviderRow(
                descriptor.DisplayName,
                StatusLabel(status.Health),
                Explain(provider.Descriptor.Id, status),
                DescribeConfiguration(descriptor.Id),
                status.LastSuccessUtc is { } success ? Format.Relative(success) : "Never",
                status.LastAttemptUtc is { } attempt ? Format.Relative(attempt) : "Never",
                status.LastErrorDetail ?? string.Empty));
        }

        var unhealthy = Providers.Count(p => p.Status is not "Ready");
        ProviderSummary = unhealthy == 0
            ? $"{Providers.Count} providers ready"
            : $"{unhealthy} provider issue{(unhealthy == 1 ? string.Empty : "s")}";
        return Task.CompletedTask;
    }

    private async Task LoadIndexAsync()
    {
        var stats = await _index.GetStatisticsAsync();
        IndexSummary = $"Healthy · {Format.Count(stats.TotalItems)} items · {Format.Count(stats.Files)} files · "
            + $"{Format.Count(stats.ArchiveEntries)} archive entries · {Format.Bytes(stats.DatabaseBytes)} database";
    }

    private async Task LoadChangeTrackingAsync()
    {
        var statuses = await _indexing.GetChangeTrackingStatusAsync();
        IndexingBackends.Clear();

        foreach (var status in statuses)
        {
            IndexingBackends.Add(new DiagnosticProviderRow(
                status.LocationPath,
                status.Backend == ChangeTrackingBackend.UsnJournal ? "USN Journal" : "Watcher + reconciliation",
                status.JournalStatus,
                status.FileSystem,
                status.UpdatedUtc is { } updated ? Format.Relative(updated) : "Never",
                status.LastProcessedUsn is { } lastUsn ? "USN " + lastUsn.ToString("N0") : "None",
                status.JournalId is { } journal ? "Journal " + journal.ToString("X") : string.Empty));
        }

        if (statuses.Count == 0)
        {
            ChangeTrackingSummary = "No indexed locations";
            return;
        }

        var usn = statuses.Count(s => s.Backend == ChangeTrackingBackend.UsnJournal);
        var fallback = statuses.Count - usn;
        var pending = _indexing.Progress.Pending;
        ChangeTrackingSummary = $"{usn} USN · {fallback} fallback · {Format.Count(pending)} pending";
    }

    private async Task LoadOcrAsync()
    {
        var settings = _settings.Current.Index.Ocr;
        var runtime = _ocr.GetStatus(settings.Language);
        var summary = await _index.GetOcrSummaryAsync();

        if (settings.Policy == OcrProcessingPolicy.Disabled)
        {
            OcrSummary = $"Disabled · {Format.Count(summary.Indexed)} indexed";
            return;
        }

        var health = runtime.Health == OcrRuntimeHealth.Ready ? "Ready" : runtime.Message;
        OcrSummary = $"{settings.Policy} · {health} · {Format.Count(summary.Indexed)} indexed · "
            + $"{Format.Count(summary.Failed)} failed";
    }

    /// <summary>
    /// Loads the optional tools and, in 2.0, the local model runtimes.
    ///
    /// Nothing here is inferred from a file existing: FFmpeg is reported by running it,
    /// web search by a real request, and every model by the readiness probe that actually
    /// runs inference.
    /// </summary>
    private async Task LoadSystemComponentsAsync()
    {
        SystemComponents.Clear();

        var components = await _components.GetComponentsAsync();
        foreach (var component in components)
        {
            SystemComponents.Add(new DiagnosticProviderRow(
                component.Manifest.DisplayName,
                DescribeComponent(component.State),
                component.Message,
                component.DetectedVersion ?? component.Manifest.Version,
                component.InstalledPath ?? "Not installed",
                component.InstalledBytes > 0 ? NexusComponentManager.FormatBytes(component.InstalledBytes) : string.Empty,
                string.Empty));
        }

        var usable = components.Count(c => c.IsUsable);
        ComponentSummary = components.Count == 0
            ? "None required"
            : usable == components.Count
                ? $"{usable} of {components.Count} available"
                : $"{components.Count - usable} missing";

        var web = await _webSetup.GetStatusAsync();
        SystemComponents.Add(new DiagnosticProviderRow(
            "Web search (SearXNG)",
            web.IsConnected ? "Connected" : "Not connected",
            web.Headline,
            web.Endpoint,
            web.Engine == ContainerEngine.None ? "No container engine" : web.Engine.DisplayName(),
            Format.Relative(web.CheckedUtc),
            web.Detail ?? string.Empty));
        WebSummary = web.IsConnected ? "Connected" : web.Headline;

        if (!ReleaseFeatures.Intelligence)
        {
            IntelligenceSummary = string.Empty;
            return;
        }

        try
        {
            var models = await _models.GetModelsAsync();
            foreach (var model in models)
            {
                SystemComponents.Add(new DiagnosticProviderRow(
                    model.Name,
                    model.StatusLabel,
                    model.Readiness.Message,
                    model.Manifest.Runtime,
                    model.StoragePath,
                    model.Readiness.CheckedUtc is { } checkedUtc ? Format.Relative(checkedUtc) : "Never",
                    model.Readiness.Detail ?? string.Empty));
            }

            var ready = models.Count(m => m.Readiness.State == ModelRuntimeState.Ready);
            IntelligenceSummary = _settings.Current.Intelligence.Enabled
                ? $"{ready} of {models.Count} models ready"
                : "Turned off";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Model diagnostics could not be loaded.");
            IntelligenceSummary = "Model status unavailable";
        }
    }

    private static string DescribeComponent(ComponentState state) => state switch
    {
        ComponentState.Installed => "Installed",
        ComponentState.FoundOnSystem => "Found",
        ComponentState.Installing => "Installing",
        ComponentState.Error => "Error",
        _ => "Missing",
    };

    private async Task InstallComponentAsync(string? componentId)
    {
        if (string.IsNullOrWhiteSpace(componentId))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _components.InstallAsync(componentId, new Progress<ComponentInstallProgress>(update =>
                ComponentSummary = update.Message));
            _toasts.Show(ToastKind.Success, "Component installed", componentId);
            await LoadSystemComponentsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Component {Component} could not be installed.", componentId);
            _toasts.Show(ToastKind.Error, "Component could not be installed", ex.Message);
            ComponentSummary = "Install failed";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RepairWebSearchAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _webSetup.RepairAsync(new Progress<string>(message => WebSummary = message));
            _toasts.Show(
                result.Succeeded ? ToastKind.Success : ToastKind.Warning,
                result.Succeeded ? "Web search repaired" : "Web search could not be repaired",
                result.Message);
            await LoadSystemComponentsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Web search repair failed.");
            _toasts.Show(ToastKind.Error, "Web search could not be repaired", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void LoadLogs()
    {
        var files = Directory.Exists(NexusPaths.LogDirectory)
            ? Directory.GetFiles(NexusPaths.LogDirectory, "nexus-*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(4)
                .ToList()
            : [];

        var lines = new List<DiagnosticLogLine>();
        foreach (var file in files)
        {
            foreach (var line in ReadTail(file, 600))
            {
                lines.Add(ParseLogLine(line));
            }
        }

        _allLogs = [.. lines.TakeLast(1_000).Reverse()];
        ApplyLogFilter();
    }

    private void ApplyLogFilter()
    {
        Logs.Clear();
        var query = LogSearch.Trim();
        foreach (var line in _allLogs)
        {
            if (SeverityFilter != "All" && !line.Severity.Equals(SeverityFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (query.Length > 0 && !line.Raw.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Logs.Add(line);
        }
    }

    private void CopyReport()
    {
        var builder = new StringBuilder();
        builder.AppendLine($"{AppInfo.Name} {AppInfo.Version}");
        builder.AppendLine($"Windows: {Environment.OSVersion.VersionString}");
        builder.AppendLine($"Architecture: {RuntimeInformation.OSArchitecture}");
        builder.AppendLine($"Local Index: {IndexSummary}");
        builder.AppendLine($"Change Tracking: {ChangeTrackingSummary}");
        builder.AppendLine($"OCR: {OcrSummary}");
        builder.AppendLine();
        foreach (var backend in IndexingBackends)
        {
            builder.AppendLine($"Indexing Backend: {backend.Name}");
            builder.AppendLine($"  Change Tracking: {backend.Status}");
            builder.AppendLine($"  Filesystem: {backend.Configuration}");
            builder.AppendLine($"  Journal: {backend.Reason}");
            builder.AppendLine($"  Last Processed: {backend.LastAttempt}");
        }

        builder.AppendLine();
        foreach (var provider in Providers)
        {
            builder.AppendLine($"{provider.Name}: {provider.Status}");
            if (!string.IsNullOrWhiteSpace(provider.Reason))
            {
                builder.AppendLine($"  Reason: {provider.Reason}");
            }

            if (!string.IsNullOrWhiteSpace(provider.Configuration))
            {
                builder.AppendLine($"  Configuration: {provider.Configuration}");
            }
        }

        builder.AppendLine();
        builder.AppendLine($"Logs: {NexusPaths.LogDirectory}");

        if (_clipboard.CopyText(builder.ToString()))
        {
            _toasts.Show(ToastKind.Success, "Diagnostic report copied");
        }
        else
        {
            _toasts.Show(ToastKind.Warning, "Clipboard unavailable");
        }
    }

    private async Task ClearCacheAsync()
    {
        if (!_settings.Current.Providers.EnableCache)
        {
            _toasts.Show(ToastKind.Info, "Provider cache is disabled");
            return;
        }

        var count = await _cache.CountAsync();
        await _cache.ClearAsync();
        _toasts.Show(ToastKind.Success, "Provider cache cleared",
            count > 0 ? $"{Format.Count(count)} cached responses removed." : null);
    }

    private string DescribeConfiguration(string id)
    {
        var providers = _settings.Current.Providers;
        return id switch
        {
            "github" => providers.GitHub.Enabled ? "Enabled; token stored separately when configured" : "Disabled",
            "youtube" => providers.YouTube.Enabled ? "Enabled; API key stored separately when configured" : "Disabled",
            "web" => providers.Web.Enabled
                ? $"Enabled; backend {providers.WebBackend}; endpoint {providers.Web.Options.GetValueOrDefault("searxngEndpoint", "http://localhost:8888")}"
                : "Disabled",
            "browser" => providers.Browser.Enabled ? "Enabled; local browser databases only" : "Disabled",
            "saved" => "Local database",
            "local" => "Local SQLite/FTS index",
            _ => string.Empty,
        };
    }

    private static string StatusLabel(ProviderHealth health) => health switch
    {
        ProviderHealth.Ready => "Ready",
        ProviderHealth.Disabled => "Disabled",
        ProviderHealth.NotConfigured => "Not configured",
        ProviderHealth.Offline => "Offline",
        ProviderHealth.RateLimited => "Rate limited",
        ProviderHealth.Unauthorized => "Unauthorized",
        _ => "Error",
    };

    private static string Explain(string providerId, ProviderStatus status)
    {
        if (status.Health == ProviderHealth.Ready)
        {
            return status.Message;
        }

        if (providerId == "web" && status.Message.Contains("SearXNG", StringComparison.OrdinalIgnoreCase))
        {
            return "NEXUS could not reach the configured SearXNG server.";
        }

        return status.Message;
    }

    private static IEnumerable<string> ReadTail(string path, int maxLines)
    {
        try
        {
            return File.ReadLines(path).TakeLast(maxLines).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static DiagnosticLogLine ParseLogLine(string raw)
    {
        var severity = raw.Contains(" [ERR] ", StringComparison.Ordinal) || raw.Contains(" [CRT] ", StringComparison.Ordinal)
            ? "Error"
            : raw.Contains(" [WRN] ", StringComparison.Ordinal)
                ? "Warning"
                : "Info";
        var component = "NEXUS";
        var marker = raw.IndexOf("] ", StringComparison.Ordinal);
        var colon = raw.IndexOf(": ", marker >= 0 ? marker : 0, StringComparison.Ordinal);
        if (marker >= 0 && colon > marker)
        {
            component = raw[(marker + 2)..colon];
        }

        return new DiagnosticLogLine(severity, component, raw, raw);
    }
}

/// <summary>One duplicate file row shown inside a confirmed hash group.</summary>
public sealed record DuplicateFileRow(string Path, string Name, string Size, string Modified);

/// <summary>One confirmed duplicate group shown in the duplicate finder.</summary>
public sealed class DuplicateGroupRow
{
    /// <summary>Creates the row.</summary>
    public DuplicateGroupRow(DuplicateFileGroup group)
    {
        Hash = group.Hash;
        SizeBytes = group.SizeBytes;
        WastedBytes = group.WastedBytes;
        Files = [.. group.Files.Select(file => new DuplicateFileRow(
            file.Path,
            file.Name,
            Format.Bytes(file.SizeBytes),
            Format.Relative(file.ModifiedUtc)))];
    }

    /// <summary>SHA-256 hash shared by the files.</summary>
    public string Hash { get; }

    /// <summary>File size shared by the group.</summary>
    public long SizeBytes { get; }

    /// <summary>Duplicate bytes beyond the first retained copy.</summary>
    public long WastedBytes { get; }

    /// <summary>Files with identical content.</summary>
    public ObservableCollection<DuplicateFileRow> Files { get; }

    /// <summary>Primary label.</summary>
    public string Title => $"{Files.Count} identical files";

    /// <summary>Secondary label.</summary>
    public string Summary => $"{Format.Bytes(SizeBytes)} each · {Format.Bytes(WastedBytes)} duplicate";
}

/// <summary>Tools > Duplicates: explicit SHA-256 duplicate detection with safe actions only.</summary>
public sealed class DuplicatesViewModel : ObservableObject
{
    private readonly IDuplicateFileFinder _finder;
    private readonly Nexus.Platform.Windows.IShellService _shell;
    private readonly IClipboardService _clipboard;
    private readonly IToastService _toasts;
    private readonly ILogger<DuplicatesViewModel> _logger;
    private DuplicateGroupRow? _selectedGroup;
    private DuplicateFileRow? _selectedFile;
    private bool _isScanning;
    private int _minSizeMb = 1;
    private int _maxCandidates = 20_000;
    private string _summaryText = "Scan duplicate candidates when you need it; NEXUS never deletes files automatically.";

    /// <summary>Creates the duplicate finder workspace.</summary>
    public DuplicatesViewModel(
        IDuplicateFileFinder finder,
        Nexus.Platform.Windows.IShellService shell,
        IClipboardService clipboard,
        IToastService toasts,
        ILogger<DuplicatesViewModel> logger)
    {
        _finder = finder;
        _shell = shell;
        _clipboard = clipboard;
        _toasts = toasts;
        _logger = logger;

        ScanCommand = new AsyncRelayCommand(ScanAsync);
        OpenCommand = new RelayCommand(parameter => Open(Resolve(parameter)));
        RevealCommand = new RelayCommand(parameter => Reveal(Resolve(parameter)));
        CopyPathCommand = new RelayCommand(parameter => CopyPath(Resolve(parameter)));
    }

    /// <summary>Confirmed duplicate groups.</summary>
    public ObservableCollection<DuplicateGroupRow> Groups { get; } = [];

    /// <summary>The focused group.</summary>
    public DuplicateGroupRow? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (SetProperty(ref _selectedGroup, value))
            {
                SelectedFile = value?.Files.FirstOrDefault();
            }
        }
    }

    /// <summary>The focused file.</summary>
    public DuplicateFileRow? SelectedFile
    {
        get => _selectedFile;
        set => SetProperty(ref _selectedFile, value);
    }

    /// <summary>True while hashing candidate files.</summary>
    public bool IsScanning
    {
        get => _isScanning;
        private set => SetProperty(ref _isScanning, value);
    }

    /// <summary>Smallest files to consider, in megabytes.</summary>
    public int MinSizeMb
    {
        get => _minSizeMb;
        set => SetProperty(ref _minSizeMb, Math.Clamp(value, 0, 1024));
    }

    /// <summary>Maximum candidate files to hash.</summary>
    public int MaxCandidates
    {
        get => _maxCandidates;
        set => SetProperty(ref _maxCandidates, Math.Clamp(value, 2, 200_000));
    }

    /// <summary>Measured result of the most recent scan.</summary>
    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    /// <summary>Starts an explicit duplicate scan.</summary>
    public AsyncRelayCommand ScanCommand { get; }

    /// <summary>Opens the selected file.</summary>
    public RelayCommand OpenCommand { get; }

    /// <summary>Reveals the selected file in Explorer.</summary>
    public RelayCommand RevealCommand { get; }

    /// <summary>Copies the selected file path.</summary>
    public RelayCommand CopyPathCommand { get; }

    /// <summary>Refresh hook used by navigation. It does not hash until Scan is clicked.</summary>
    public Task RefreshAsync() => Task.CompletedTask;

    private async Task ScanAsync()
    {
        IsScanning = true;
        try
        {
            var result = await _finder.ScanAsync(new DuplicateScanOptions(
                MinSizeBytes: MinSizeMb * 1024L * 1024L,
                MaxCandidates: MaxCandidates));

            Groups.Clear();
            foreach (var group in result.Groups)
            {
                Groups.Add(new DuplicateGroupRow(group));
            }

            SelectedGroup = Groups.FirstOrDefault();
            SummaryText = result.Groups.Count == 0
                ? $"No exact duplicates found · {Format.Count(result.FilesHashed)} files hashed · "
                  + $"{Format.Count(result.FilesSkipped)} skipped · {Format.Duration(result.Elapsed)}"
                : $"{Format.Count(result.Groups.Count)} groups · {Format.Bytes(result.WastedBytes)} duplicate · "
                  + $"{Format.Count(result.FilesHashed)} files hashed · {Format.Count(result.FilesSkipped)} skipped · "
                  + $"{Format.Duration(result.Elapsed)}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Duplicate scan failed.");
            _toasts.Show(ToastKind.Error, "Duplicate scan failed", "Details were written to diagnostics.");
        }
        finally
        {
            IsScanning = false;
        }
    }

    private DuplicateFileRow? Resolve(object? parameter) => parameter as DuplicateFileRow ?? SelectedFile;

    private void Open(DuplicateFileRow? row)
    {
        if (row is not null && !_shell.OpenPath(row.Path))
        {
            _toasts.Show(ToastKind.Warning, "File unavailable", row.Name);
        }
    }

    private void Reveal(DuplicateFileRow? row)
    {
        if (row is not null && !_shell.RevealInExplorer(row.Path))
        {
            _toasts.Show(ToastKind.Warning, "File unavailable", row.Name);
        }
    }

    private void CopyPath(DuplicateFileRow? row)
    {
        if (row is null)
        {
            return;
        }

        if (_clipboard.CopyText(row.Path))
        {
            _toasts.Show(ToastKind.Success, "Path copied", Format.ShortenPath(row.Path));
        }
        else
        {
            _toasts.Show(ToastKind.Warning, "Clipboard unavailable");
        }
    }
}

/// <summary>Index workspace: measured statistics plus real control over what is indexed.</summary>
public sealed class IndexViewModel : ObservableObject
{
    private readonly IIndexStore _store;
    private readonly IIndexingService _indexing;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogs;
    private readonly IToastService _toasts;
    private readonly ILogger<IndexViewModel> _logger;

    private IndexStatistics _statistics = new();
    private IndexProgress _progress = new();
    private bool _isBusy;

    /// <summary>Creates the view model.</summary>
    public IndexViewModel(
        IIndexStore store,
        IIndexingService indexing,
        ISettingsService settings,
        IDialogService dialogs,
        IToastService toasts,
        ILogger<IndexViewModel> logger)
    {
        _store = store;
        _indexing = indexing;
        _settings = settings;
        _dialogs = dialogs;
        _toasts = toasts;
        _logger = logger;

        _indexing.ProgressChanged += (_, progress) =>
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Progress = progress);

        AddLocationCommand = new AsyncRelayCommand(AddLocationAsync);
        RemoveLocationCommand = new AsyncRelayCommand(async p => await RemoveLocationAsync(p as IndexedLocation));
        ToggleLocationCommand = new AsyncRelayCommand(async p => await ToggleLocationAsync(p as IndexedLocation));
        RescanLocationCommand = new AsyncRelayCommand(async p => await RescanLocationAsync(p as IndexedLocation));
        PauseCommand = new RelayCommand(() => { _indexing.Pause(); OnPropertyChanged(nameof(IsPaused)); });
        ResumeCommand = new RelayCommand(() => { _indexing.Resume(); OnPropertyChanged(nameof(IsPaused)); });
        RescanAllCommand = new AsyncRelayCommand(async () =>
        {
            await _indexing.ScanAllAsync(IndexTrigger.Manual);
            _toasts.Show(ToastKind.Info, "Scanning for changes");
        });
        RebuildCommand = new AsyncRelayCommand(RebuildAsync);
        OptimizeCommand = new AsyncRelayCommand(OptimizeAsync);
    }

    /// <summary>Configured index locations.</summary>
    public ObservableCollection<IndexedLocation> Locations { get; } = [];

    /// <summary>Per-kind counts for the breakdown panel.</summary>
    public ObservableCollection<KindCount> Breakdown { get; } = [];

    /// <summary>Adds a folder to the index.</summary>
    public AsyncRelayCommand AddLocationCommand { get; }

    /// <summary>Removes a folder and everything indexed beneath it.</summary>
    public AsyncRelayCommand RemoveLocationCommand { get; }

    /// <summary>Pauses or resumes one location.</summary>
    public AsyncRelayCommand ToggleLocationCommand { get; }

    /// <summary>Re-scans one location.</summary>
    public AsyncRelayCommand RescanLocationCommand { get; }

    /// <summary>Suspends indexing.</summary>
    public RelayCommand PauseCommand { get; }

    /// <summary>Resumes indexing.</summary>
    public RelayCommand ResumeCommand { get; }

    /// <summary>Re-scans everything.</summary>
    public AsyncRelayCommand RescanAllCommand { get; }

    /// <summary>Discards and rebuilds the index.</summary>
    public AsyncRelayCommand RebuildCommand { get; }

    /// <summary>Compacts the database.</summary>
    public AsyncRelayCommand OptimizeCommand { get; }

    /// <summary>Measured index statistics.</summary>
    public IndexStatistics Statistics
    {
        get => _statistics;
        private set
        {
            if (SetProperty(ref _statistics, value))
            {
                OnPropertyChanged(nameof(TotalText));
                OnPropertyChanged(nameof(FilesText));
                OnPropertyChanged(nameof(FoldersText));
                OnPropertyChanged(nameof(CodeText));
                OnPropertyChanged(nameof(ContentText));
                OnPropertyChanged(nameof(ProjectsText));
                OnPropertyChanged(nameof(ArchiveText));
                OnPropertyChanged(nameof(DatabaseSizeText));
                OnPropertyChanged(nameof(IndexedBytesText));
                OnPropertyChanged(nameof(LastScanText));
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    /// <summary>Live indexing progress.</summary>
    public IndexProgress Progress
    {
        get => _progress;
        private set
        {
            if (SetProperty(ref _progress, value))
            {
                OnPropertyChanged(nameof(IsPaused));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(ProgressText));
            }
        }
    }

    /// <summary>True while a long operation is in flight.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    /// <summary>True when indexing is suspended.</summary>
    public bool IsPaused => _indexing.IsPaused;

    /// <summary>True while a scan is running.</summary>
    public bool IsRunning => Progress.IsRunning;

    /// <summary>Detailed progress line.</summary>
    public string ProgressText => Progress.IsRunning
        ? $"{Progress.StatusText} · {Format.Count(Progress.Processed)} processed"
        : Progress.StatusText;

    /// <summary>Total indexed items.</summary>
    public string TotalText => Format.Count(Statistics.TotalItems);

    /// <summary>Indexed files.</summary>
    public string FilesText => Format.Count(Statistics.Files);

    /// <summary>Indexed folders.</summary>
    public string FoldersText => Format.Count(Statistics.Folders);

    /// <summary>Indexed code files.</summary>
    public string CodeText => Format.Count(Statistics.CodeFiles);

    /// <summary>Files whose contents are searchable.</summary>
    public string ContentText => Format.Count(Statistics.ContentIndexed);

    /// <summary>Detected projects.</summary>
    public string ProjectsText => Format.Count(Statistics.Projects);

    /// <summary>Archive members indexed.</summary>
    public string ArchiveText => Format.Count(Statistics.ArchiveEntries);

    /// <summary>Database size on disk.</summary>
    public string DatabaseSizeText => Format.Bytes(Statistics.DatabaseBytes);

    /// <summary>Combined size of everything indexed.</summary>
    public string IndexedBytesText => Format.Bytes(Statistics.IndexedContentBytes);

    /// <summary>When the last scan completed.</summary>
    public string LastScanText =>
        Statistics.LastScanUtc is { } value ? Format.Relative(value) : "Never";

    /// <summary>True when nothing has been indexed.</summary>
    public bool IsEmpty => Statistics.TotalItems == 0;

    /// <summary>Reloads statistics and locations.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            Statistics = await _store.GetStatisticsAsync();
            Progress = _indexing.Progress;

            Locations.Clear();
            foreach (var location in await _store.GetLocationsAsync())
            {
                Locations.Add(location);
            }

            Breakdown.Clear();
            foreach (var pair in Statistics.ByKind
                         .Where(p => p.Value > 0 && p.Key != ResultKind.Folder)
                         .OrderByDescending(p => p.Value)
                         .Take(10))
            {
                Breakdown.Add(new KindCount(pair.Key, pair.Value, Statistics.Files));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Index statistics could not be loaded.");
        }
    }

    private async Task AddLocationAsync()
    {
        var folder = _dialogs.PickFolder("Choose a folder for NEXUS to index");
        if (folder is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _indexing.AddLocationAsync(folder);
            await RefreshAsync();
            _toasts.Show(ToastKind.Success, "Location added", $"Indexing {Path.GetFileName(folder)} now.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RemoveLocationAsync(IndexedLocation? location)
    {
        if (location is null)
        {
            return;
        }

        var confirmed = _dialogs.Confirm(
            "Remove this location?",
            $"{location.Path}\n\n{Format.Count(location.ItemCount)} indexed entries will be discarded. " +
            "Your files are not affected.",
            "Remove",
            isDestructive: true);

        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _indexing.RemoveLocationAsync(location.Path);
            await RefreshAsync();
            _toasts.Show(ToastKind.Info, "Location removed", location.DisplayName);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ToggleLocationAsync(IndexedLocation? location)
    {
        if (location is null)
        {
            return;
        }

        var pause = location.IsEnabled;
        await _settings.UpdateAsync(s =>
        {
            s.Index.PausedLocations.RemoveAll(p => string.Equals(p, location.Path, StringComparison.OrdinalIgnoreCase));
            if (pause)
            {
                s.Index.PausedLocations.Add(location.Path);
            }
        });

        await RefreshAsync();
        _toasts.Show(ToastKind.Info, pause ? "Location paused" : "Location resumed", location.DisplayName);
    }

    private async Task RescanLocationAsync(IndexedLocation? location)
    {
        if (location is null)
        {
            return;
        }

        await _indexing.ScanLocationAsync(location.Path, IndexTrigger.Manual);
        _toasts.Show(ToastKind.Info, "Re-scanning", location.DisplayName);
    }

    private async Task RebuildAsync()
    {
        // Rebuilding throws away real work, so it always asks first.
        var confirmed = _dialogs.Confirm(
            "Rebuild the entire index?",
            "Every indexed entry will be discarded and rebuilt from your folders. " +
            "This can take several minutes on a large index.\n\n" +
            "Your files, settings, saved items and history are not affected.",
            "Rebuild",
            isDestructive: true);

        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _indexing.RebuildAsync();
            await RefreshAsync();
            _toasts.Show(ToastKind.Info, "Rebuilding index", "Results will fill in as the scan progresses.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task OptimizeAsync()
    {
        IsBusy = true;
        try
        {
            await _indexing.OptimizeAsync();
            await RefreshAsync();
            _toasts.Show(ToastKind.Success, "Database optimized", DatabaseSizeText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>One row of the per-kind breakdown.</summary>
    /// <param name="Kind">The result kind.</param>
    /// <param name="Count">How many entries of that kind exist.</param>
    /// <param name="Total">Total file count, used for the proportional bar.</param>
    public sealed record KindCount(ResultKind Kind, long Count, long Total)
    {
        /// <summary>Display label.</summary>
        public string Label => Kind.ToString();

        /// <summary>Formatted count.</summary>
        public string CountText => Format.Count(Count);

        /// <summary>Share of the index, 0–1, for the bar width.</summary>
        public double Fraction => Total <= 0 ? 0 : Math.Clamp((double)Count / Total, 0, 1);
    }
}

/// <summary>Activity workspace: what NEXUS actually did, persisted across restarts.</summary>
public sealed class ActivityViewModel : ObservableObject
{
    private readonly IActivityLog _activity;
    private readonly IDialogService _dialogs;
    private readonly ILogger<ActivityViewModel> _logger;
    private bool _isLoading;

    /// <summary>Creates the view model.</summary>
    public ActivityViewModel(IActivityLog activity, IDialogService dialogs, ILogger<ActivityViewModel> logger)
    {
        _activity = activity;
        _dialogs = dialogs;
        _logger = logger;

        _activity.EventRecorded += (_, entry) =>
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                Events.Insert(0, entry);
                while (Events.Count > 300)
                {
                    Events.RemoveAt(Events.Count - 1);
                }

                OnPropertyChanged(nameof(IsEmpty));
            });

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        ClearCommand = new AsyncRelayCommand(ClearAsync);
    }

    /// <summary>Recorded events, newest first.</summary>
    public ObservableCollection<ActivityEvent> Events { get; } = [];

    /// <summary>Reloads events.</summary>
    public AsyncRelayCommand RefreshCommand { get; }

    /// <summary>Clears the recorded history.</summary>
    public AsyncRelayCommand ClearCommand { get; }

    /// <summary>True while loading.</summary>
    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    /// <summary>True when nothing has been recorded.</summary>
    public bool IsEmpty => !IsLoading && Events.Count == 0;

    /// <summary>Reloads events from storage.</summary>
    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var entries = await _activity.GetRecentAsync(300);
            Events.Clear();
            foreach (var entry in entries)
            {
                Events.Add(entry);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Activity could not be loaded.");
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private async Task ClearAsync()
    {
        if (!_dialogs.Confirm("Clear activity history?",
                "Every recorded event will be removed. This does not affect your index or settings.",
                "Clear", isDestructive: true))
        {
            return;
        }

        await _activity.ClearAsync();
        await RefreshAsync();
    }
}

/// <summary>Resources workspace: local URL/resource collections.</summary>
public sealed class ResourcesViewModel : ObservableObject
{
    private readonly IResourceStore _resources;
    private readonly ResultActionService _actions;
    private readonly IDialogService _dialogs;
    private readonly IToastService _toasts;
    private readonly IActivityLog _activity;
    private readonly ILogger<ResourcesViewModel> _logger;
    private ResourceCollection? _selectedCollection;
    private SavedResource? _selectedResource;
    private ResourceSort _sort = ResourceSort.Manual;
    private string _filterText = string.Empty;
    private bool _isLoading;

    /// <summary>Creates the workspace.</summary>
    public ResourcesViewModel(
        IResourceStore resources,
        ResultActionService actions,
        IDialogService dialogs,
        IToastService toasts,
        IActivityLog activity,
        ILogger<ResourcesViewModel> logger)
    {
        _resources = resources;
        _actions = actions;
        _dialogs = dialogs;
        _toasts = toasts;
        _activity = activity;
        _logger = logger;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        CreateCollectionCommand = new AsyncRelayCommand(CreateCollectionAsync);
        RenameCollectionCommand = new AsyncRelayCommand(RenameCollectionAsync, () => SelectedCollection is not null);
        DeleteCollectionCommand = new AsyncRelayCommand(DeleteCollectionAsync, () => SelectedCollection is not null);
        PinCollectionCommand = new AsyncRelayCommand(PinCollectionAsync, () => SelectedCollection is not null);
        MoveCollectionUpCommand = new AsyncRelayCommand(async () => await MoveCollectionAsync(-1), () => SelectedCollection is not null);
        MoveCollectionDownCommand = new AsyncRelayCommand(async () => await MoveCollectionAsync(1), () => SelectedCollection is not null);
        AddResourceCommand = new AsyncRelayCommand(AddResourceAsync, () => SelectedCollection is not null);
        OpenResourceCommand = new AsyncRelayCommand(OpenResourceAsync, () => SelectedResource is not null);
        CopyUrlCommand = new RelayCommand(() => _actions.CopyLocation(ToResult(SelectedResource)), () => SelectedResource is not null);
        CopyResourceCommand = new AsyncRelayCommand(CopyResourceAsync, () => SelectedResource is not null);
        MoveResourceCommand = new AsyncRelayCommand(MoveResourceAsync, () => SelectedResource is not null);
        EditResourceCommand = new AsyncRelayCommand(EditResourceAsync, () => SelectedResource is not null);
        DeleteResourceCommand = new AsyncRelayCommand(DeleteResourceAsync, () => SelectedResource is not null);
        ExportCollectionCommand = new AsyncRelayCommand(ExportCollectionAsync, () => SelectedCollection is not null);
    }

    /// <summary>User collections.</summary>
    public ObservableCollection<ResourceCollection> Collections { get; } = [];

    /// <summary>Resources in the selected collection.</summary>
    public ObservableCollection<SavedResource> Resources { get; } = [];

    /// <summary>Available sort orders.</summary>
    public IReadOnlyList<ResourceSort> SortOptions { get; } =
        [ResourceSort.Manual, ResourceSort.Name, ResourceSort.RecentlyAdded, ResourceSort.RecentlyOpened, ResourceSort.Type, ResourceSort.Domain];

    /// <summary>Selected collection.</summary>
    public ResourceCollection? SelectedCollection
    {
        get => _selectedCollection;
        set
        {
            if (SetProperty(ref _selectedCollection, value))
            {
                OnPropertyChanged(nameof(HasCollection));
                _ = RefreshResourcesAsync();
            }
        }
    }

    /// <summary>Selected saved resource.</summary>
    public SavedResource? SelectedResource
    {
        get => _selectedResource;
        set
        {
            if (SetProperty(ref _selectedResource, value))
            {
                OnPropertyChanged(nameof(SelectedDetails));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Search text scoped to the selected collection.</summary>
    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value))
            {
                _ = RefreshResourcesAsync();
            }
        }
    }

    /// <summary>Selected sort order.</summary>
    public ResourceSort Sort
    {
        get => _sort;
        set
        {
            if (SetProperty(ref _sort, value))
            {
                _ = RefreshResourcesAsync();
            }
        }
    }

    /// <summary>True while loading.</summary>
    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    /// <summary>True when a collection is selected.</summary>
    public bool HasCollection => SelectedCollection is not null;

    /// <summary>Text shown in the details pane.</summary>
    public string SelectedDetails
    {
        get
        {
            if (SelectedResource is not { } resource)
            {
                return "No resource selected.";
            }

            var parts = new[]
            {
                resource.Title,
                resource.Url,
                resource.Domain,
                "Type: " + ResourceClassifier.TypeLabel(resource.ResourceType),
                "Format: " + ResourceClassifier.FormatLabel(resource.Format),
                "Access: " + ResourceClassifier.AccessLabel(resource.Access),
                resource.Tags.Count == 0 ? null : "Tags: " + string.Join(", ", resource.Tags),
                string.IsNullOrWhiteSpace(resource.Description) ? null : resource.Description,
            };

            return string.Join(Environment.NewLine, parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        }
    }

    /// <summary>Reloads collections and selected resources.</summary>
    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var previous = SelectedCollection?.Id;
            Collections.Clear();
            foreach (var collection in await _resources.GetCollectionsAsync())
            {
                Collections.Add(collection);
            }

            SelectedCollection = previous is { } id
                ? Collections.FirstOrDefault(c => c.Id == id) ?? Collections.FirstOrDefault()
                : Collections.FirstOrDefault();

            await RefreshResourcesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Resources workspace could not be refreshed.");
            _toasts.Show(ToastKind.Error, "Resources could not be loaded");
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Reloads resources for the selected collection.</summary>
    public async Task RefreshResourcesAsync()
    {
        if (SelectedCollection is not { } collection)
        {
            Resources.Clear();
            SelectedResource = null;
            return;
        }

        try
        {
            var previous = SelectedResource?.Id;
            var resources = await _resources.GetResourcesAsync(collection.Id, FilterText, Sort);
            Resources.Clear();
            foreach (var resource in resources)
            {
                Resources.Add(resource);
            }

            SelectedResource = previous is { } id
                ? Resources.FirstOrDefault(r => r.Id == id) ?? Resources.FirstOrDefault()
                : Resources.FirstOrDefault();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Collection resources could not be refreshed.");
        }
    }

    /// <summary>Commands exposed to the view.</summary>
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand CreateCollectionCommand { get; }
    public AsyncRelayCommand RenameCollectionCommand { get; }
    public AsyncRelayCommand DeleteCollectionCommand { get; }
    public AsyncRelayCommand PinCollectionCommand { get; }
    public AsyncRelayCommand MoveCollectionUpCommand { get; }
    public AsyncRelayCommand MoveCollectionDownCommand { get; }
    public AsyncRelayCommand AddResourceCommand { get; }
    public AsyncRelayCommand OpenResourceCommand { get; }
    public RelayCommand CopyUrlCommand { get; }
    public AsyncRelayCommand CopyResourceCommand { get; }
    public AsyncRelayCommand MoveResourceCommand { get; }
    public AsyncRelayCommand EditResourceCommand { get; }
    public AsyncRelayCommand DeleteResourceCommand { get; }
    public AsyncRelayCommand ExportCollectionCommand { get; }

    private async Task CreateCollectionAsync()
    {
        var name = _dialogs.PromptForText("Create Collection", "Collection name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var collection = await _resources.CreateCollectionAsync(name.Trim());
        _activity.Record(ActivityCategory.Search, ActivitySeverity.Success, "Collection created", collection.Name);
        await RefreshAsync();
        SelectedCollection = Collections.FirstOrDefault(c => c.Id == collection.Id);
    }

    private async Task RenameCollectionAsync()
    {
        if (SelectedCollection is not { } collection)
        {
            return;
        }

        var name = _dialogs.PromptForText("Rename Collection", "New collection name", collection.Name);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        collection.Name = name.Trim();
        await _resources.UpdateCollectionAsync(collection);
        _activity.Record(ActivityCategory.Search, ActivitySeverity.Info, "Collection renamed", collection.Name);
        await RefreshAsync();
    }

    private async Task DeleteCollectionAsync()
    {
        if (SelectedCollection is not { } collection)
        {
            return;
        }

        if (!_dialogs.Confirm(
                "Delete Collection?",
                $"Delete '{collection.Name}' from the Resources workspace? Saved resources can be kept unassigned.",
                "Delete", isDestructive: true))
        {
            return;
        }

        var deleteResources = _dialogs.Confirm(
            "Delete Saved Resources Too?",
            "Choose Delete Resources only if the saved URLs should be removed from NEXUS entirely.",
            "Delete Resources",
            isDestructive: true);

        await _resources.DeleteCollectionAsync(collection.Id, deleteResources);
        _activity.Record(ActivityCategory.Search, ActivitySeverity.Warning, "Collection deleted", collection.Name);
        await RefreshAsync();
    }

    private async Task PinCollectionAsync()
    {
        if (SelectedCollection is not { } collection)
        {
            return;
        }

        collection.IsPinned = !collection.IsPinned;
        await _resources.UpdateCollectionAsync(collection);
        await RefreshAsync();
    }

    private async Task MoveCollectionAsync(int delta)
    {
        if (SelectedCollection is not { } selected)
        {
            return;
        }

        var ordered = Collections.OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var index = ordered.FindIndex(c => c.Id == selected.Id);
        var targetIndex = index + delta;
        if (index < 0 || targetIndex < 0 || targetIndex >= ordered.Count)
        {
            return;
        }

        var target = ordered[targetIndex];
        (selected.SortOrder, target.SortOrder) = (target.SortOrder, selected.SortOrder);
        await _resources.UpdateCollectionAsync(selected);
        await _resources.UpdateCollectionAsync(target);
        await RefreshAsync();
        SelectedCollection = Collections.FirstOrDefault(c => c.Id == selected.Id);
    }

    private async Task AddResourceAsync()
    {
        if (SelectedCollection is not { } collection)
        {
            return;
        }

        var url = _dialogs.PromptForText("Add Resource", "URL or local path");
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var title = _dialogs.PromptForText("Add Resource", "Name", ResourceUrlNormalizer.DeriveTitle(url.Trim()));
        var tags = _dialogs.PromptForText("Add Resource", "Tags, comma separated", string.Empty);
        var notes = _dialogs.PromptForText("Add Resource", "Notes", string.Empty);
        var typeText = _dialogs.PromptForText("Add Resource", "Resource type, optional", string.Empty);
        var formatText = _dialogs.PromptForText("Add Resource", "Format, optional", string.Empty);

        ResourceClassifier.TryParseResourceType(typeText, out var type);
        ResourceClassifier.TryParseResourceFormat(formatText, out var format);

        var resource = new SavedResource
        {
            Title = string.IsNullOrWhiteSpace(title) ? ResourceUrlNormalizer.DeriveTitle(url.Trim()) : title.Trim(),
            Url = url.Trim(),
            Description = notes?.Trim() ?? string.Empty,
            Tags = SplitTags(tags),
            ResourceType = type,
            Format = format,
            OriginalSource = "manual",
        };

        var result = await _resources.SaveResourceAsync(collection.Id, resource);
        _activity.Record(ActivityCategory.Search, ActivitySeverity.Success, "Resource saved", resource.Title);
        _toasts.Show(ToastKind.Success,
            result.Outcome == ResourceSaveOutcome.Created ? "Resource added" : "Existing resource linked",
            resource.Title);
        await RefreshResourcesAsync();
    }

    private async Task OpenResourceAsync()
    {
        if (SelectedResource is not { } resource)
        {
            return;
        }

        await _actions.OpenAsync(ToResult(resource));
        await _resources.RecordOpenAsync(resource.Id);
        _activity.Record(ActivityCategory.Search, ActivitySeverity.Info, "Resource opened", resource.Title);
        await RefreshResourcesAsync();
    }

    private async Task CopyResourceAsync()
    {
        if (SelectedResource is not { } resource)
        {
            return;
        }

        var target = await PromptForCollectionAsync("Copy Resource", "Copy to collection");
        if (target is null)
        {
            return;
        }

        await _resources.CopyResourceAsync(resource.Id, target.Id);
        _toasts.Show(ToastKind.Success, "Resource copied", target.Name);
    }

    private async Task MoveResourceAsync()
    {
        if (SelectedResource is not { } resource || SelectedCollection is not { } source)
        {
            return;
        }

        var target = await PromptForCollectionAsync("Move Resource", "Move to collection");
        if (target is null || target.Id == source.Id)
        {
            return;
        }

        await _resources.MoveResourceAsync(resource.Id, source.Id, target.Id);
        _activity.Record(ActivityCategory.Search, ActivitySeverity.Info, "Resource moved", $"{resource.Title} -> {target.Name}");
        await RefreshResourcesAsync();
    }

    private async Task EditResourceAsync()
    {
        if (SelectedResource is not { } resource)
        {
            return;
        }

        var title = _dialogs.PromptForText("Edit Resource", "Name", resource.Title);
        if (title is null)
        {
            return;
        }

        var tags = _dialogs.PromptForText("Edit Resource", "Tags", string.Join(", ", resource.Tags));
        var notes = _dialogs.PromptForText("Edit Resource", "Notes", resource.Description);
        var typeText = _dialogs.PromptForText("Edit Resource", "Resource type", ResourceClassifier.TypeLabel(resource.ResourceType));
        var formatText = _dialogs.PromptForText("Edit Resource", "Format", ResourceClassifier.FormatLabel(resource.Format));

        ResourceClassifier.TryParseResourceType(typeText, out var type);
        ResourceClassifier.TryParseResourceFormat(formatText, out var format);

        resource.Title = title.Trim();
        resource.Tags = SplitTags(tags);
        resource.Description = notes?.Trim() ?? string.Empty;
        resource.ResourceType = type;
        resource.Format = format;

        await _resources.UpdateResourceAsync(resource);
        _activity.Record(ActivityCategory.Search, ActivitySeverity.Info, "Resource edited", resource.Title);
        await RefreshResourcesAsync();
    }

    private async Task DeleteResourceAsync()
    {
        if (SelectedResource is not { } resource || SelectedCollection is not { } collection)
        {
            return;
        }

        if (!_dialogs.Confirm("Delete Resource?",
                $"Remove '{resource.Title}' from '{collection.Name}'? This deletes the saved resource from NEXUS.",
                "Delete", isDestructive: true))
        {
            return;
        }

        await _resources.DeleteResourceAsync(resource.Id);
        _activity.Record(ActivityCategory.Search, ActivitySeverity.Warning, "Resource removed", resource.Title);
        await RefreshResourcesAsync();
    }

    private async Task ExportCollectionAsync()
    {
        if (SelectedCollection is not { } collection)
        {
            return;
        }

        var resources = await _resources.GetResourcesAsync(collection.Id, null, ResourceSort.Manual);
        var export = new
        {
            collection = new
            {
                collection.Id,
                collection.Name,
                collection.Description,
                collection.CreatedAt,
                collection.UpdatedAt,
            },
            resources = resources.Select(r => new
            {
                r.Title,
                url = r.Url,
                r.NormalizedUrl,
                r.Domain,
                notes = r.Description,
                tags = r.Tags,
                type = ResourceClassifier.TypeLabel(r.ResourceType),
                format = ResourceClassifier.FormatLabel(r.Format),
                access = ResourceClassifier.AccessLabel(r.Access),
                r.OriginalSource,
            }),
        };

        var directory = Path.Combine(NexusPaths.Root, "exports");
        Directory.CreateDirectory(directory);
        var fileName = string.Concat(collection.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        var path = Path.Combine(directory, fileName + ".resources.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(export, new JsonSerializerOptions { WriteIndented = true }));
        _toasts.Show(ToastKind.Success, "Collection exported", path);
    }

    private async Task<ResourceCollection?> PromptForCollectionAsync(string title, string prompt)
    {
        var collections = await _resources.GetCollectionsAsync();
        var name = _dialogs.PromptForText(title, prompt, collections.FirstOrDefault()?.Name);
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return collections.FirstOrDefault(c => string.Equals(c.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? await _resources.CreateCollectionAsync(name.Trim());
    }

    private static SearchResult ToResult(SavedResource? resource) =>
        resource is null ? EmptyResult : SavedResourceSearchProvider.ToResult(resource);

    private static readonly SearchResult EmptyResult = new()
    {
        Id = "empty",
        SourceId = "saved",
        SourceName = "Saved",
        Title = string.Empty,
    };

    private static IReadOnlyList<string> SplitTags(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(tag => tag.Length > 0)];
}

/// <summary>Saved workspace: pinned results and saved searches.</summary>
public sealed class SavedViewModel : ObservableObject
{
    private readonly ILibraryStore _library;
    private readonly ResultActionService _actions;
    private readonly IToastService _toasts;
    private readonly ILogger<SavedViewModel> _logger;
    private bool _isLoading;

    /// <summary>Raised when the user asks to re-run a saved search.</summary>
    public event Action<SavedSearch>? RunSearchRequested;

    /// <summary>Creates the view model.</summary>
    public SavedViewModel(
        ILibraryStore library,
        ResultActionService actions,
        IToastService toasts,
        ILogger<SavedViewModel> logger)
    {
        _library = library;
        _actions = actions;
        _toasts = toasts;
        _logger = logger;

        OpenCommand = new AsyncRelayCommand(async p => await OpenAsync(p as SavedResult));
        RevealCommand = new RelayCommand(p => Reveal(p as SavedResult));
        RemoveCommand = new AsyncRelayCommand(async p => await RemoveAsync(p as SavedResult));
        RunSearchCommand = new AsyncRelayCommand(async p => await RunSearchAsync(p as SavedSearch));
        RemoveSearchCommand = new AsyncRelayCommand(async p => await RemoveSearchAsync(p as SavedSearch));
    }

    /// <summary>Pinned results.</summary>
    public ObservableCollection<SavedResult> Results { get; } = [];

    /// <summary>Saved searches.</summary>
    public ObservableCollection<SavedSearch> Searches { get; } = [];

    /// <summary>Opens a pinned result.</summary>
    public AsyncRelayCommand OpenCommand { get; }

    /// <summary>Reveals a pinned result.</summary>
    public RelayCommand RevealCommand { get; }

    /// <summary>Unpins a result.</summary>
    public AsyncRelayCommand RemoveCommand { get; }

    /// <summary>Re-runs a saved search.</summary>
    public AsyncRelayCommand RunSearchCommand { get; }

    /// <summary>Deletes a saved search.</summary>
    public AsyncRelayCommand RemoveSearchCommand { get; }

    /// <summary>True while loading.</summary>
    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    /// <summary>True when nothing has been saved.</summary>
    public bool IsEmpty => !IsLoading && Results.Count == 0 && Searches.Count == 0;

    /// <summary>Reloads the library.</summary>
    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            Results.Clear();
            foreach (var result in await _library.GetSavedResultsAsync())
            {
                Results.Add(result);
            }

            Searches.Clear();
            foreach (var search in await _library.GetSavedSearchesAsync())
            {
                Searches.Add(search);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saved items could not be loaded.");
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private async Task OpenAsync(SavedResult? saved)
    {
        if (saved is null)
        {
            return;
        }

        await _actions.OpenAsync(ToResult(saved));
    }

    private void Reveal(SavedResult? saved)
    {
        if (saved is not null)
        {
            _actions.Reveal(ToResult(saved));
        }
    }

    private async Task RemoveAsync(SavedResult? saved)
    {
        if (saved is null)
        {
            return;
        }

        await _library.RemoveSavedResultAsync(saved.Location);
        Results.Remove(saved);
        OnPropertyChanged(nameof(IsEmpty));
        _toasts.Show(ToastKind.Info, "Removed from Saved", saved.Title);
    }

    private async Task RunSearchAsync(SavedSearch? search)
    {
        if (search is null)
        {
            return;
        }

        await _library.TouchSavedSearchAsync(search.Id);
        RunSearchRequested?.Invoke(search);
    }

    private async Task RemoveSearchAsync(SavedSearch? search)
    {
        if (search is null)
        {
            return;
        }

        await _library.RemoveSavedSearchAsync(search.Id);
        Searches.Remove(search);
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>Rebuilds a normalized result from a saved row so actions work identically.</summary>
    private static SearchResult ToResult(SavedResult saved) => new()
    {
        Id = "saved:" + saved.Id,
        SourceId = saved.SourceId,
        SourceName = saved.SourceId,
        Title = saved.Title,
        Subtitle = saved.Subtitle,
        Kind = saved.Kind,
        Location = saved.Location,
        Capabilities = ResultCapabilities.Open | ResultCapabilities.RevealInExplorer | ResultCapabilities.CopyPath,
        IsPinned = true,
    };
}
