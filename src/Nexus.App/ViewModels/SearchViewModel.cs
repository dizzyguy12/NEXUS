namespace Nexus.App.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Nexus.App.Infrastructure;
using Nexus.App.Services;
using Nexus.Core.Activity;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Intelligence.QueryInterpretation;
using Nexus.Providers.Local;
using Nexus.Search;
using Nexus.Storage;

/// <summary>A result row as the list sees it, with the UI-only state a row needs.</summary>
public sealed class ResultItemViewModel : ObservableObject
{
    private bool _isPinned;

    /// <summary>Wraps a domain result.</summary>
    public ResultItemViewModel(SearchResult result, int ordinal)
    {
        Result = result;
        Ordinal = ordinal;
        _isPinned = result.IsPinned;
    }

    /// <summary>The underlying normalized result.</summary>
    public SearchResult Result { get; }

    /// <summary>1-based position, shown in the mono index column.</summary>
    public int Ordinal { get; }

    /// <summary>Primary line.</summary>
    public string Title => Result.Title;

    /// <summary>Secondary line: shortened path, domain or channel.</summary>
    public string Subtitle => Result.Kind is ResultKind.WebPage or ResultKind.BrowserHistory or ResultKind.BrowserBookmark
        ? Result.Subtitle ?? string.Empty
        : Format.ShortenPath(Result.Subtitle);

    /// <summary>Matched excerpt or description.</summary>
    public string? Snippet => Result.Snippet;

    /// <summary>Result category, used for the icon and accent.</summary>
    public ResultKind Kind => Result.Kind;

    /// <summary>Provider badge text.</summary>
    public string SourceBadge => Result.SourceName.Length > 0 ? Result.SourceName : Result.SourceId;

    /// <summary>Formatted size, empty when not applicable.</summary>
    public string SizeText => Format.Bytes(Result.SizeBytes);

    /// <summary>Formatted timestamp.</summary>
    public string TimeText => Format.Relative(Result.ModifiedUtc);

    /// <summary>Extension badge, upper-cased.</summary>
    public string ExtensionText => Result.Extension?.ToUpperInvariant() ?? string.Empty;

    /// <summary>Visible match reason for intelligence-derived hits.</summary>
    public string MatchReasonText => Result.Meta(ResultMetadataKeys.MatchReason) ?? string.Empty;

    /// <summary>Compact resource metadata shown in Resources mode and saved-resource rows.</summary>
    public string ResourceMetadataText
    {
        get
        {
            var parts = new List<string>();
            Add(Result.Meta(ResultMetadataKeys.ResourceType));
            Add(Result.Meta(ResultMetadataKeys.ResourceFormat));
            Add(Result.Meta(ResultMetadataKeys.Collection));
            Add(Result.Meta(ResultMetadataKeys.Tags));
            return string.Join(" · ", parts);

            void Add(string? value)
            {
                if (!string.IsNullOrWhiteSpace(value)
                    && !value.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
                    && !parts.Contains(value, StringComparer.OrdinalIgnoreCase))
                {
                    parts.Add(value);
                }
            }
        }
    }

    /// <summary>True when the underlying resource cannot currently be reached.</summary>
    public bool IsUnavailable =>
        Result.Availability is ResultAvailability.Missing or ResultAvailability.VolumeOffline;

    /// <summary>Explanation shown on an unavailable row.</summary>
    public string AvailabilityText => Result.Availability switch
    {
        ResultAvailability.VolumeOffline => "Drive offline",
        ResultAvailability.Missing => "Missing",
        _ => string.Empty,
    };

    /// <summary>"Also found via N sources" text, empty when the result was unique.</summary>
    public string DuplicateText => Result.AlsoFoundIn.Count switch
    {
        0 => string.Empty,
        1 => $"Also found via {Result.AlsoFoundIn[0]}",
        var n => $"Also found via {n} sources",
    };

    /// <summary>True when the user has pinned this result.</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set => SetProperty(ref _isPinned, value);
    }

    /// <summary>Accessible description read by screen readers for the whole row.</summary>
    public string AccessibleDescription
    {
        get
        {
            var parts = new List<string> { Kind.ToString(), Title };
            if (Subtitle.Length > 0)
            {
                parts.Add("in " + Subtitle);
            }

            if (SizeText.Length > 0)
            {
                parts.Add(SizeText);
            }

            if (TimeText.Length > 0)
            {
                parts.Add("modified " + TimeText);
            }

            parts.Add("from " + SourceBadge);
            if (IsUnavailable)
            {
                parts.Add(AvailabilityText);
            }

            return string.Join(", ", parts);
        }
    }
}

/// <summary>One provider's contribution to the current search, shown in the status strip.</summary>
public sealed class ProviderStatusViewModel : ObservableObject
{
    private ProviderOutcome _outcome = ProviderOutcome.Skipped;
    private int _resultCount;
    private bool _isSearching;
    private string? _message;

    /// <summary>Creates the row.</summary>
    public ProviderStatusViewModel(ProviderDescriptor descriptor) => Descriptor = descriptor;

    /// <summary>The described provider.</summary>
    public ProviderDescriptor Descriptor { get; }

    /// <summary>Provider identifier.</summary>
    public string Id => Descriptor.Id;

    /// <summary>Provider display name.</summary>
    public string Name => Descriptor.DisplayName;

    /// <summary>True while this provider is running.</summary>
    public bool IsSearching
    {
        get => _isSearching;
        set => SetProperty(ref _isSearching, value);
    }

    /// <summary>How the provider finished.</summary>
    public ProviderOutcome Outcome
    {
        get => _outcome;
        set
        {
            if (SetProperty(ref _outcome, value))
            {
                OnPropertyChanged(nameof(Health));
            }
        }
    }

    /// <summary>Number of results contributed.</summary>
    public int ResultCount
    {
        get => _resultCount;
        set => SetProperty(ref _resultCount, value);
    }

    /// <summary>Plain-language status, when there is something to say.</summary>
    public string? Message
    {
        get => _message;
        set => SetProperty(ref _message, value);
    }

    /// <summary>Mapped health used for the status dot colour.</summary>
    public ProviderHealth Health => Outcome switch
    {
        ProviderOutcome.Succeeded => ProviderHealth.Ready,
        ProviderOutcome.NoResults => ProviderHealth.Ready,
        ProviderOutcome.RateLimited => ProviderHealth.RateLimited,
        ProviderOutcome.Unauthorized => ProviderHealth.Unauthorized,
        ProviderOutcome.Failed or ProviderOutcome.TimedOut => ProviderHealth.Error,
        ProviderOutcome.Offline => ProviderHealth.Offline,
        _ => ProviderHealth.Disabled,
    };
}

/// <summary>A suggested query shown in the empty search workspace.</summary>
/// <param name="Query">The query text to insert.</param>
/// <param name="Description">Plain-language description of what it demonstrates.</param>
public sealed record ExampleQuery(string Query, string Description);

/// <summary>
/// The search workspace.
///
/// Typing runs a debounced local pass; pressing Enter commits the query and additionally
/// consults remote providers. Every pass supersedes the previous one through a
/// cancellation token, so an in-flight slow provider can never overwrite newer results.
/// </summary>
public sealed class SearchViewModel : ObservableObject, IDisposable
{
    private readonly ISearchOrchestrator _orchestrator;
    private readonly SearchOrchestrator _concrete;
    private readonly QueryParser _parser;
    private readonly ISettingsService _settings;
    private readonly ILibraryStore _library;
    private readonly IIndexStore _index;
    private readonly IResourceStore _resources;
    private readonly ResultActionService _actions;
    private readonly IDialogService _dialogs;
    private readonly IToastService _toasts;
    private readonly IPreviewService _previewService;
    private readonly IImageSimilarityService _imageSimilarity;
    private readonly IQueryInterpreter _queryInterpreter;
    private readonly IActivityLog _activity;
    private readonly Nexus.Platform.Windows.INetworkStatus _network;
    private readonly ILogger<SearchViewModel> _logger;
    private readonly DispatcherTimer _debounce;

    private CancellationTokenSource? _inFlight;
    private CancellationTokenSource? _previewInFlight;
    private string _queryText = string.Empty;
    private SearchMode _mode = SearchMode.All;
    private ResultItemViewModel? _selected;
    private bool _isSearching;
    private bool _hasSearched;
    private string _statusText = string.Empty;
    private string _timingText = string.Empty;
    private string _interpretedQueryText = string.Empty;
    private string _interpretedQueryMessage = string.Empty;
    private bool _isFilterPanelOpen;
    private bool _isPreviewOpen = true;
    private ResultGrouping _grouping = ResultGrouping.Relevance;
    private SearchSort _sort = SearchSort.Relevance;
    private int _duplicatesCollapsed;
    private PreviewDocument? _preview;
    private string? _previewText;
    private bool _isPreviewLoading;
    private bool _disposed;

    /// <summary>Creates the view model.</summary>
    public SearchViewModel(
        ISearchOrchestrator orchestrator,
        QueryParser parser,
        ISettingsService settings,
        ILibraryStore library,
        IIndexStore index,
        IResourceStore resources,
        ResultActionService actions,
        IDialogService dialogs,
        IToastService toasts,
        IPreviewService previewService,
        IImageSimilarityService imageSimilarity,
        IQueryInterpreter queryInterpreter,
        IActivityLog activity,
        Nexus.Platform.Windows.INetworkStatus network,
        ILogger<SearchViewModel> logger)
    {
        _orchestrator = orchestrator;
        _concrete = (SearchOrchestrator)orchestrator;
        _parser = parser;
        _settings = settings;
        _library = library;
        _index = index;
        _resources = resources;
        _actions = actions;
        _dialogs = dialogs;
        _toasts = toasts;
        _previewService = previewService;
        _imageSimilarity = imageSimilarity;
        _queryInterpreter = queryInterpreter;
        _activity = activity;
        _network = network;
        _logger = logger;

        _mode = settings.Current.General.DefaultSearchMode;
        _grouping = settings.Current.Search.Grouping;

        _debounce = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(40, settings.Current.Search.DebounceMilliseconds)),
        };
        _debounce.Tick += OnDebounceElapsed;

        Providers = [];
        foreach (var provider in _orchestrator.Providers)
        {
            Providers.Add(new ProviderStatusViewModel(provider.Descriptor));
        }

        ResultsView = CollectionViewSource.GetDefaultView(Results);
        ApplyGrouping();
        Filters = new FilterPanelViewModel(() => _ = CommitSearchAsync(), _orchestrator.Providers);
        RefreshProviderFilters();

        OpenCommand = new AsyncRelayCommand(
            async () => await _actions.OpenAsync(Selected?.Result), () => Selected is not null, OnActionFailed);
        RevealCommand = new RelayCommand(() => _actions.Reveal(Selected?.Result), () => Selected is not null);
        OpenFolderCommand = new RelayCommand(
            () => _actions.OpenContainingFolder(Selected?.Result), () => Selected is not null);
        OpenInEditorCommand = new RelayCommand(
            () => _actions.OpenInEditor(Selected?.Result), () => Selected is not null);
        OpenWithCommand = new RelayCommand(() => _actions.OpenWith(Selected?.Result), () => Selected is not null);
        CopyPathCommand = new RelayCommand(() => _actions.CopyLocation(Selected?.Result), () => Selected is not null);
        CopyNameCommand = new RelayCommand(() => _actions.CopyName(Selected?.Result), () => Selected is not null);
        TogglePinCommand = new AsyncRelayCommand(TogglePinAsync, () => Selected is not null, OnActionFailed);
        SaveToCollectionCommand = new AsyncRelayCommand(SaveSelectedToCollectionAsync, () => Selected is not null, OnActionFailed);
        FindSimilarImagesCommand = new AsyncRelayCommand(FindSimilarImagesAsync, () => Selected is not null, OnActionFailed);
        ClearCommand = new RelayCommand(Clear, () => QueryText.Length > 0);
        SearchCommand = new AsyncRelayCommand(() => CommitSearchAsync(), null, OnActionFailed);
        ApplyInterpretedQueryCommand = new AsyncRelayCommand(ApplyInterpretedQueryAsync, () => HasInterpretedQuery, OnActionFailed);
        EditInterpretedQueryCommand = new RelayCommand(EditInterpretedQuery, () => HasInterpretedQuery);
        IgnoreInterpretedQueryCommand = new RelayCommand(ClearInterpretedQuery, () => HasInterpretedQuery);
        ToggleFilterPanelCommand = new RelayCommand(() => IsFilterPanelOpen = !IsFilterPanelOpen);
        TogglePreviewCommand = new RelayCommand(() => IsPreviewOpen = !IsPreviewOpen);
        SaveSearchCommand = new AsyncRelayCommand(SaveCurrentSearchAsync, () => !string.IsNullOrWhiteSpace(QueryText), OnActionFailed);
        ClearFiltersCommand = new RelayCommand(ClearFilters, () => Filters.HasAny);
        ApplyFiltersCommand = new AsyncRelayCommand(() => CommitSearchAsync(), null, OnActionFailed);
    }

    // ---- Bound state ----------------------------------------------------

    /// <summary>Ranked results for the current query.</summary>
    public ObservableCollection<ResultItemViewModel> Results { get; } = [];

    /// <summary>Grouped/sorted view over <see cref="Results"/>.</summary>
    public ICollectionView ResultsView { get; }

    /// <summary>Per-provider status shown in the search status strip.</summary>
    public ObservableCollection<ProviderStatusViewModel> Providers { get; }

    /// <summary>Recent queries, offered as suggestions when the field is empty.</summary>
    public ObservableCollection<SearchHistoryEntry> History { get; } = [];

    /// <summary>Deterministic local neighbours for the focused result.</summary>
    public ObservableCollection<ResultItemViewModel> RelatedItems { get; } = [];

    /// <summary>The filter panel state.</summary>
    public FilterPanelViewModel Filters { get; }

    /// <summary>The current query text.</summary>
    public string QueryText
    {
        get => _queryText;
        set
        {
            if (SetProperty(ref _queryText, value))
            {
                OnPropertyChanged(nameof(HasQuery));
                ScheduleInteractiveSearch();
            }
        }
    }

    /// <summary>True when the field has content.</summary>
    public bool HasQuery => !string.IsNullOrWhiteSpace(QueryText);

    /// <summary>The active search mode.</summary>
    public SearchMode Mode
    {
        get => _mode;
        set
        {
            if (SetProperty(ref _mode, value))
            {
                OnPropertyChanged(nameof(ModeLabel));
                // A mode change re-ranks and re-filters, so it re-runs immediately rather
                // than waiting for the next keystroke.
                if (HasQuery)
                {
                    _ = CommitSearchAsync();
                }
            }
        }
    }

    /// <summary>Display label of the active mode.</summary>
    public string ModeLabel => SearchModes.Label(Mode);

    /// <summary>Every selectable mode, for the chip strip.</summary>
    public ObservableCollection<SearchMode> AvailableModes { get; } = [];

    /// <summary>Refreshes source and mode choices from live provider health.</summary>
    public void RefreshProviderFilters()
    {
        Filters.RefreshSources(_orchestrator.Providers);
        RefreshAvailableModes();
    }

    /// <summary>Operator examples shown before the first search.</summary>
    public IReadOnlyList<ExampleQuery> ExampleQueries { get; } =
    [
        new("spider man animation", "natural language"),
        new("*.blend", "extension search"),
        new("type:video swing", "media filter"),
        new("modified:this-week blender", "date filter"),
        new("\"wall running\" -tutorial", "phrase and exclusion"),
    ];

    /// <summary>Every grouping option.</summary>
    public IReadOnlyList<ResultGrouping> GroupingOptions { get; } =
        [ResultGrouping.Relevance, ResultGrouping.Source, ResultGrouping.Type];

    /// <summary>Every sort option.</summary>
    public IReadOnlyList<SearchSort> SortOptions { get; } =
    [
        SearchSort.Relevance,
        SearchSort.DateDescending,
        SearchSort.DateAscending,
        SearchSort.SizeDescending,
        SearchSort.SizeAscending,
        SearchSort.NameAscending,
    ];

    /// <summary>The focused result.</summary>
    public ResultItemViewModel? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                RelayCommand.RaiseCanExecuteChanged();
                _ = LoadPreviewAsync(value);
            }
        }
    }

    /// <summary>True when a result is focused.</summary>
    public bool HasSelection => Selected is not null;

    /// <summary>True when the focused result has deterministic local neighbours.</summary>
    public bool HasRelatedItems => RelatedItems.Count > 0;

    /// <summary>True while any provider is still running.</summary>
    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (SetProperty(ref _isSearching, value))
            {
                OnPropertyChanged(nameof(ShowEmptyState));
                OnPropertyChanged(nameof(ShowNoResults));
            }
        }
    }

    /// <summary>True once at least one search has run in this session.</summary>
    public bool HasSearched
    {
        get => _hasSearched;
        private set
        {
            if (SetProperty(ref _hasSearched, value))
            {
                OnPropertyChanged(nameof(ShowEmptyState));
                OnPropertyChanged(nameof(ShowNoResults));
            }
        }
    }

    /// <summary>True when the pre-search guidance panel should be shown.</summary>
    public bool ShowEmptyState => !HasSearched && Results.Count == 0 && !IsSearching;

    /// <summary>True when a search completed with nothing to show.</summary>
    public bool ShowNoResults => HasSearched && Results.Count == 0 && !IsSearching;

    /// <summary>Result-count line under the search field.</summary>
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>Timing readout.</summary>
    public string TimingText
    {
        get => _timingText;
        private set => SetProperty(ref _timingText, value);
    }

    /// <summary>Structured query suggested by the local Qwen interpreter.</summary>
    public string InterpretedQueryText
    {
        get => _interpretedQueryText;
        private set
        {
            if (SetProperty(ref _interpretedQueryText, value))
            {
                OnPropertyChanged(nameof(HasInterpretedQuery));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Status label for the interpreted query suggestion.</summary>
    public string InterpretedQueryMessage
    {
        get => _interpretedQueryMessage;
        private set => SetProperty(ref _interpretedQueryMessage, value);
    }

    /// <summary>True when a structured query suggestion is visible.</summary>
    public bool HasInterpretedQuery => !string.IsNullOrWhiteSpace(InterpretedQueryText);

    /// <summary>True while the filter drawer is open.</summary>
    public bool IsFilterPanelOpen
    {
        get => _isFilterPanelOpen;
        set => SetProperty(ref _isFilterPanelOpen, value);
    }

    /// <summary>True while the preview panel is shown.</summary>
    public bool IsPreviewOpen
    {
        get => _isPreviewOpen;
        set => SetProperty(ref _isPreviewOpen, value);
    }

    /// <summary>Extracted text shown in the preview panel.</summary>
    public PreviewDocument? Preview
    {
        get => _preview;
        private set
        {
            if (SetProperty(ref _preview, value))
            {
                OnPropertyChanged(nameof(PreviewKindText));
                OnPropertyChanged(nameof(PreviewSummary));
                OnPropertyChanged(nameof(PreviewImage));
            }
        }
    }

    /// <summary>Preview type label.</summary>
    public string PreviewKindText => Preview?.Kind ?? "Preview";

    /// <summary>Preview summary line.</summary>
    public string PreviewSummary => Preview?.Summary ?? string.Empty;

    /// <summary>Scaled image preview, when available.</summary>
    public System.Windows.Media.ImageSource? PreviewImage => Preview?.Image;

    /// <summary>Extracted text shown in the preview panel.</summary>
    public string? PreviewText
    {
        get => _previewText;
        private set => SetProperty(ref _previewText, value);
    }

    /// <summary>True while the preview is being fetched.</summary>
    public bool IsPreviewLoading
    {
        get => _isPreviewLoading;
        private set => SetProperty(ref _isPreviewLoading, value);
    }

    /// <summary>How results are grouped.</summary>
    public ResultGrouping Grouping
    {
        get => _grouping;
        set
        {
            if (SetProperty(ref _grouping, value))
            {
                ApplyGrouping();
            }
        }
    }

    /// <summary>How results are ordered.</summary>
    public SearchSort Sort
    {
        get => _sort;
        set
        {
            if (SetProperty(ref _sort, value) && HasQuery)
            {
                _ = CommitSearchAsync();
            }
        }
    }

    /// <summary>Number of duplicate results collapsed in the last search.</summary>
    public int DuplicatesCollapsed
    {
        get => _duplicatesCollapsed;
        private set
        {
            if (SetProperty(ref _duplicatesCollapsed, value))
            {
                OnPropertyChanged(nameof(DuplicatesText));
            }
        }
    }

    /// <summary>Text describing collapsed duplicates, empty when there were none.</summary>
    public string DuplicatesText =>
        DuplicatesCollapsed == 0 ? string.Empty : $"{DuplicatesCollapsed} duplicate collapsed";

    /// <summary>Message shown when remote sources are unavailable, empty otherwise.</summary>
    public string OfflineText
    {
        get
        {
            if (_network.IsOnline)
            {
                return string.Empty;
            }

            var remote = _orchestrator.Providers.Count(p => p.Descriptor.IsRemote);
            return remote == 0 ? string.Empty : $"{remote} online sources unavailable — offline";
        }
    }

    // ---- Commands -------------------------------------------------------

    /// <summary>Opens the focused result.</summary>
    public AsyncRelayCommand OpenCommand { get; }

    /// <summary>Reveals the focused result in Explorer.</summary>
    public RelayCommand RevealCommand { get; }

    /// <summary>Opens the containing folder.</summary>
    public RelayCommand OpenFolderCommand { get; }

    /// <summary>Opens the focused result in the detected editor.</summary>
    public RelayCommand OpenInEditorCommand { get; }

    /// <summary>Shows the Open-with dialog.</summary>
    public RelayCommand OpenWithCommand { get; }

    /// <summary>Copies the path or URL.</summary>
    public RelayCommand CopyPathCommand { get; }

    /// <summary>Copies the name.</summary>
    public RelayCommand CopyNameCommand { get; }

    /// <summary>Pins or unpins the focused result.</summary>
    public AsyncRelayCommand TogglePinCommand { get; }

    /// <summary>Saves the focused result into a resource collection.</summary>
    public AsyncRelayCommand SaveToCollectionCommand { get; }

    /// <summary>Finds visually similar indexed images.</summary>
    public AsyncRelayCommand FindSimilarImagesCommand { get; }

    /// <summary>Clears the query.</summary>
    public RelayCommand ClearCommand { get; }

    /// <summary>Commits the current query, including remote providers.</summary>
    public AsyncRelayCommand SearchCommand { get; }

    /// <summary>Applies the visible interpreted query.</summary>
    public AsyncRelayCommand ApplyInterpretedQueryCommand { get; }

    /// <summary>Moves the interpreted query into the search field for manual editing.</summary>
    public RelayCommand EditInterpretedQueryCommand { get; }

    /// <summary>Hides the interpreted query suggestion.</summary>
    public RelayCommand IgnoreInterpretedQueryCommand { get; }

    /// <summary>Shows or hides the filter drawer.</summary>
    public RelayCommand ToggleFilterPanelCommand { get; }

    /// <summary>Shows or hides the preview panel.</summary>
    public RelayCommand TogglePreviewCommand { get; }

    /// <summary>Saves the current query and filters under a name.</summary>
    public AsyncRelayCommand SaveSearchCommand { get; }

    /// <summary>Resets every filter.</summary>
    public RelayCommand ClearFiltersCommand { get; }

    /// <summary>Re-runs the search with the current filters.</summary>
    public AsyncRelayCommand ApplyFiltersCommand { get; }

    // ---- Behaviour ------------------------------------------------------

    /// <summary>Loads history and pinned state. Called once at startup.</summary>
    public async Task InitializeAsync()
    {
        await RefreshHistoryAsync();
        await RefreshPinnedAsync();
    }

    /// <summary>Re-reads the pinned set so ranking and row state stay accurate.</summary>
    public async Task RefreshPinnedAsync()
    {
        try
        {
            _concrete.PinnedLocations = await _library.GetPinnedLocationsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not refresh pinned locations.");
        }
    }

    /// <summary>Reloads recent searches.</summary>
    public async Task RefreshHistoryAsync()
    {
        if (!_settings.Current.Search.KeepHistory)
        {
            History.Clear();
            return;
        }

        try
        {
            var entries = await _library.GetHistoryAsync(12);
            History.Clear();
            foreach (var entry in entries)
            {
                History.Add(entry);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load search history.");
        }
    }

    /// <summary>Sets the query and immediately commits it, used by history and saved searches.</summary>
    public async Task RunQueryAsync(string text, SearchMode mode)
    {
        _debounce.Stop();
        _queryText = text;
        OnPropertyChanged(nameof(QueryText));
        OnPropertyChanged(nameof(HasQuery));
        _mode = mode;
        OnPropertyChanged(nameof(Mode));
        OnPropertyChanged(nameof(ModeLabel));
        await CommitSearchAsync();
    }

    /// <summary>Clears the query and every result.</summary>
    public void Clear()
    {
        _debounce.Stop();
        CancelInFlight();

        QueryText = string.Empty;
        Results.Clear();
        Selected = null;
        HasSearched = false;
        IsSearching = false;
        StatusText = string.Empty;
        TimingText = string.Empty;
        ClearInterpretedQuery();
        DuplicatesCollapsed = 0;
        CancelPreview();
        Preview = null;
        PreviewText = null;
        RelatedItems.Clear();
        OnPropertyChanged(nameof(HasRelatedItems));

        foreach (var provider in Providers)
        {
            provider.Outcome = ProviderOutcome.Skipped;
            provider.ResultCount = 0;
            provider.IsSearching = false;
            provider.Message = null;
        }
    }

    /// <summary>Moves the selection by <paramref name="delta"/> rows, clamped to the list.</summary>
    public void MoveSelection(int delta)
    {
        if (Results.Count == 0)
        {
            return;
        }

        var current = Selected is null ? -1 : Results.IndexOf(Selected);
        var next = Math.Clamp(current + delta, 0, Results.Count - 1);
        Selected = Results[next];
    }

    private void ScheduleInteractiveSearch()
    {
        _debounce.Stop();

        if (string.IsNullOrWhiteSpace(QueryText))
        {
            CancelInFlight();
            Results.Clear();
            Selected = null;
            HasSearched = false;
            IsSearching = false;
            StatusText = string.Empty;
            ClearInterpretedQuery();
            return;
        }

        _debounce.Interval = TimeSpan.FromMilliseconds(Math.Max(40, _settings.Current.Search.DebounceMilliseconds));
        _debounce.Start();
    }

    private void OnDebounceElapsed(object? sender, EventArgs e)
    {
        _debounce.Stop();
        _ = ExecuteSearchAsync(interactive: true);
    }

    /// <summary>Runs a committed search, which may consult remote providers.</summary>
    public Task CommitSearchAsync()
    {
        _debounce.Stop();
        return ExecuteSearchAsync(interactive: false);
    }

    private async Task ExecuteSearchAsync(bool interactive)
    {
        var text = QueryText;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        RefreshProviderFilters();

        // Supersede any pass still running. This is what prevents an older, slower search
        // from overwriting the results of a newer one.
        CancelInFlight();
        var cts = new CancellationTokenSource();
        _inFlight = cts;
        var token = cts.Token;

        var query = Filters.Apply(_parser.Parse(text)) with { Sort = Sort };
        var effectiveMode = query.ModeOverride ?? Mode;
        var settings = _settings.Current;

        var request = new SearchRequest
        {
            Query = query,
            Mode = effectiveMode,
            IsInteractive = interactive,
            IsOffline = !_network.IsOnline,
            MaxResultsPerProvider = settings.Search.MaxResultsPerProvider,
            MaxTotalResults = settings.Search.MaxResults,
            ProviderTimeout = TimeSpan.FromSeconds(settings.Search.ProviderTimeoutSeconds),
            ExcludedSources = Filters.ExcludedSources,
        };

        _concrete.CollapseDuplicates = settings.Search.CollapseDuplicates;
        foreach (var provider in _orchestrator.Providers.OfType<Nexus.Providers.Remote.RemoteSearchProvider>())
        {
            provider.SearchRemoteWhileTyping = settings.Search.SearchRemoteWhileTyping;
            provider.CacheLifetime = TimeSpan.FromMinutes(Math.Max(1, settings.Providers.CacheMinutes));
        }

        IsSearching = true;
        OnPropertyChanged(nameof(OfflineText));

        foreach (var provider in Providers)
        {
            provider.IsSearching = true;
            provider.Message = null;
            provider.ResultCount = 0;
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var previousSelectionId = Selected?.Result.Id;
        var lastCount = 0;

        try
        {
            if (!interactive)
            {
                await SuggestInterpretedQueryAsync(text, token);
            }

            await foreach (var progress in _orchestrator.SearchAsync(request, token))
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                UpdateProviderRow(progress.Provider);
                ReplaceResults(progress.Merged, previousSelectionId);
                lastCount = progress.Merged.Count;

                StatusText = BuildStatusText(lastCount, complete: progress.IsComplete);
                TimingText = Format.Duration(stopwatch.Elapsed);
            }

            stopwatch.Stop();

            if (token.IsCancellationRequested)
            {
                return;
            }

            HasSearched = true;
            StatusText = BuildStatusText(lastCount, complete: true);
            TimingText = Format.Duration(stopwatch.Elapsed);

            foreach (var provider in Providers)
            {
                provider.IsSearching = false;
            }

            // Only committed searches enter history; recording every keystroke would fill
            // it with fragments of words.
            if (!interactive && settings.Search.KeepHistory && settings.Privacy.StoreSearchHistory)
            {
                await _library.RecordHistoryAsync(text, effectiveMode, lastCount, settings.Search.HistoryLimit);
                await RefreshHistoryAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded. The newer pass owns the UI now.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Search failed for {Query}.", text);
            _toasts.Show(ToastKind.Error, "Search could not be completed",
                "Details were written to the diagnostics log.");
        }
        finally
        {
            if (ReferenceEquals(_inFlight, cts))
            {
                IsSearching = false;
                _inFlight = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// Replaces the visible rows, preserving the user's selection when the same result is
    /// still present. Without this, a late remote batch would yank the selection away
    /// mid-keyboard-navigation.
    /// </summary>
    private void ReplaceResults(IReadOnlyList<SearchResult> incoming, string? previousSelectionId)
    {
        var pinned = _concrete.PinnedLocations;

        Results.Clear();
        for (var i = 0; i < incoming.Count; i++)
        {
            var result = incoming[i];
            Results.Add(new ResultItemViewModel(result, i + 1)
            {
                IsPinned = result.Location is { } loc && pinned.Contains(loc),
            });
        }

        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowNoResults));

        if (Results.Count == 0)
        {
            _selected = null;
            OnPropertyChanged(nameof(Selected));
            OnPropertyChanged(nameof(HasSelection));
            RelatedItems.Clear();
            OnPropertyChanged(nameof(HasRelatedItems));
            return;
        }

        var restored = previousSelectionId is null
            ? null
            : Results.FirstOrDefault(r => r.Result.Id == previousSelectionId);

        // Assign through the field to avoid re-triggering a preview load for an unchanged
        // selection on every streamed batch.
        var target = restored ?? (Selected is null ? Results[0] : null);
        if (target is not null && !ReferenceEquals(target, _selected))
        {
            Selected = target;
        }
        else if (restored is not null)
        {
            _selected = restored;
            OnPropertyChanged(nameof(Selected));
        }
    }

    private void UpdateProviderRow(ProviderResponse response)
    {
        var row = Providers.FirstOrDefault(p => p.Id == response.SourceId);
        if (row is null)
        {
            return;
        }

        row.IsSearching = false;
        row.Outcome = response.Outcome;
        row.ResultCount = response.Results.Count;
        row.Message = response.UserMessage;

        // A provider failure is surfaced once, plainly, and never as a stack trace.
        if (response.Outcome is ProviderOutcome.Failed or ProviderOutcome.Unauthorized or ProviderOutcome.RateLimited
            && response.UserMessage is { Length: > 0 } message)
        {
            _toasts.Show(
                response.Outcome == ProviderOutcome.Failed ? ToastKind.Error : ToastKind.Warning,
                message);
        }
    }

    private async Task SuggestInterpretedQueryAsync(string text, CancellationToken cancellationToken)
    {
        ClearInterpretedQuery();
        if (!ShouldInterpret(text))
        {
            return;
        }

        var result = await _queryInterpreter.InterpretAsync(text, cancellationToken);
        if (!result.Succeeded
            || string.IsNullOrWhiteSpace(result.VisibleQuery)
            || string.Equals(result.VisibleQuery.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        InterpretedQueryText = result.VisibleQuery.Trim();
        InterpretedQueryMessage = result.Message;
    }

    private static bool ShouldInterpret(string text)
    {
        if (text.Contains(':', StringComparison.Ordinal)
            || text.Contains('*', StringComparison.Ordinal)
            || text.Contains('?', StringComparison.Ordinal))
        {
            return false;
        }

        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 5;
    }

    private async Task ApplyInterpretedQueryAsync()
    {
        var interpreted = InterpretedQueryText;
        if (string.IsNullOrWhiteSpace(interpreted))
        {
            return;
        }

        QueryText = interpreted;
        ClearInterpretedQuery();
        await CommitSearchAsync();
    }

    private void EditInterpretedQuery()
    {
        var interpreted = InterpretedQueryText;
        if (string.IsNullOrWhiteSpace(interpreted))
        {
            return;
        }

        QueryText = interpreted;
        ClearInterpretedQuery();
    }

    private void ClearInterpretedQuery()
    {
        InterpretedQueryText = string.Empty;
        InterpretedQueryMessage = string.Empty;
    }

    private string BuildStatusText(int count, bool complete)
    {
        if (count == 0)
        {
            return complete ? "No matches" : "Searching…";
        }

        var noun = count == 1 ? "result" : "results";
        var sources = Providers.Count(p => p.ResultCount > 0);
        var sourceText = sources <= 1 ? string.Empty : $" across {sources} sources";
        return complete
            ? $"{Format.Count(count)} {noun}{sourceText}"
            : $"{Format.Count(count)} {noun}{sourceText} · searching…";
    }

    private void RefreshAvailableModes()
    {
        var modes = SearchModes.DisplayOrder.Where(ShouldShowMode).ToList();
        if (AvailableModes.SequenceEqual(modes))
        {
            return;
        }

        AvailableModes.Clear();
        foreach (var mode in modes)
        {
            AvailableModes.Add(mode);
        }

        if (!modes.Contains(Mode))
        {
            _mode = SearchMode.All;
            OnPropertyChanged(nameof(Mode));
            OnPropertyChanged(nameof(ModeLabel));
        }
    }

    private bool ShouldShowMode(SearchMode mode)
    {
        if (mode is not SearchMode.Web)
        {
            return true;
        }

        var web = _orchestrator.Providers.FirstOrDefault(
            provider => string.Equals(provider.Descriptor.Id, "web", StringComparison.OrdinalIgnoreCase));

        return web?.Status.Health is not null
            and not ProviderHealth.Disabled
            and not ProviderHealth.NotConfigured;
    }

    private async Task LoadPreviewAsync(ResultItemViewModel? item)
    {
        CancelPreview();
        var cts = new CancellationTokenSource();
        _previewInFlight = cts;
        var token = cts.Token;

        Preview = null;
        PreviewText = null;
        RelatedItems.Clear();
        OnPropertyChanged(nameof(HasRelatedItems));

        if (item is null)
        {
            return;
        }

        IsPreviewLoading = true;
        try
        {
            var preview = await _previewService.LoadAsync(item.Result, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_previewInFlight, cts))
            {
                return;
            }

            Preview = preview;
            PreviewText = preview.Text;

            await LoadRelatedItemsAsync(item.Result, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Superseded by a newer selection.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Preview could not be loaded for {Location}.", item.Result.Location);
            Preview = new PreviewDocument
            {
                Kind = "Preview",
                Summary = "Preview failed",
                Text = "NEXUS could not load a preview for this result.",
            };
            PreviewText = Preview.Text;
        }
        finally
        {
            if (ReferenceEquals(_previewInFlight, cts))
            {
                IsPreviewLoading = false;
            }
        }
    }

    private void CancelPreview()
    {
        var cts = _previewInFlight;
        _previewInFlight = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task LoadRelatedItemsAsync(SearchResult result, CancellationToken cancellationToken)
    {
        if (!string.Equals(result.SourceId, LocalSearchProvider.ProviderId, StringComparison.OrdinalIgnoreCase)
            || result.Location is not { Length: > 0 } path)
        {
            return;
        }

        try
        {
            var related = await _index.GetRelatedFilesAsync(path, 8, cancellationToken);
            RelatedItems.Clear();
            var ordinal = 1;
            foreach (var file in related)
            {
                RelatedItems.Add(new ResultItemViewModel(
                    LocalSearchProvider.ToResult(new IndexMatch(file, 0)),
                    ordinal++));
            }

            OnPropertyChanged(nameof(HasRelatedItems));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Related items could not be loaded for {Location}.", path);
        }
    }

    private async Task FindSimilarImagesAsync()
    {
        if (Selected?.Result is not { Kind: ResultKind.Image, Location.Length: > 0 } result)
        {
            _toasts.Show(ToastKind.Info, "Select an image first");
            return;
        }

        IsSearching = true;
        try
        {
            var matches = await _imageSimilarity.FindSimilarAsync(
                result.Location,
                new ImageSimilarityOptions(MinimumSimilarity: 0.82, MaxCandidates: 5_000, MaxResults: 50));

            Results.Clear();
            var ordinal = 1;
            foreach (var match in matches)
            {
                var percent = Math.Round(match.Similarity * 100);
                var label = percent >= 92 ? "Very similar" : "Similar";
                var item = LocalSearchProvider.ToResult(new IndexMatch(
                    match.File,
                    match.Similarity,
                    $"{label} · {percent:0}% visual match"));
                Results.Add(new ResultItemViewModel(item, ordinal++));
            }

            HasSearched = true;
            StatusText = matches.Count == 0
                ? "No similar images"
                : $"{Format.Count(matches.Count)} similar image{(matches.Count == 1 ? string.Empty : "s")}";
            TimingText = string.Empty;
            DuplicatesCollapsed = 0;
            Selected = Results.FirstOrDefault();
            _toasts.Show(matches.Count == 0 ? ToastKind.Info : ToastKind.Success, StatusText);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Image similarity scan failed.");
            _toasts.Show(ToastKind.Error, "Image similarity scan failed", "Details were written to diagnostics.");
        }
        finally
        {
            IsSearching = false;
        }
    }

    private async Task TogglePinAsync()
    {
        if (Selected is not { } item)
        {
            return;
        }

        item.IsPinned = await _actions.TogglePinAsync(item.Result);
        await RefreshPinnedAsync();
    }

    private async Task SaveCurrentSearchAsync()
    {
        var name = await Task.FromResult(QueryText.Trim());
        if (name.Length == 0)
        {
            return;
        }

        await _library.SaveSearchAsync(new SavedSearch
        {
            Name = name.Length > 60 ? name[..60] : name,
            QueryText = QueryText,
            Mode = Mode,
            Sort = Sort,
            SavedUtc = DateTimeOffset.UtcNow,
        });

        _toasts.Show(ToastKind.Success, "Search saved", "Find it in the Saved workspace.");
    }

    private async Task SaveSelectedToCollectionAsync()
    {
        if (Selected?.Result is not { Location.Length: > 0 } result)
        {
            return;
        }

        var collections = await _resources.GetCollectionsAsync();
        var initial = collections.FirstOrDefault()?.Name ?? "Resources";
        var name = _dialogs.PromptForText(
            "Save to Collection",
            "Collection name. Type an existing name or create a new one.",
            initial);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var collection = collections.FirstOrDefault(c =>
            string.Equals(c.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? await _resources.CreateCollectionAsync(name.Trim());

        var saved = ToSavedResource(result);
        var outcome = await _resources.SaveResourceAsync(collection.Id, saved);
        _activity.Record(
            ActivityCategory.Search,
            ActivitySeverity.Success,
            outcome.Outcome == ResourceSaveOutcome.Created ? "Resource saved" : "Resource linked to collection",
            $"{saved.Title} -> {collection.Name}");

        var message = outcome.Outcome switch
        {
            ResourceSaveOutcome.Created => "Saved to collection",
            ResourceSaveOutcome.ExistingAddedToCollection => "Added existing resource",
            ResourceSaveOutcome.AlreadyInCollection => "Already in collection",
            _ => "Saved",
        };
        _toasts.Show(ToastKind.Success, message, $"{saved.Title} -> {collection.Name}");
    }

    private static SavedResource ToSavedResource(SearchResult result)
    {
        var classification = ResourceClassifier.Classify(result);
        var metadata = new Dictionary<string, string>(result.Metadata, StringComparer.OrdinalIgnoreCase);
        if (result.Subtitle is { Length: > 0 } subtitle)
        {
            metadata.TryAdd("subtitle", subtitle);
        }

        return new SavedResource
        {
            Title = result.Title,
            Url = result.Location ?? string.Empty,
            NormalizedUrl = result.Location is { Length: > 0 } location
                ? ResourceUrlNormalizer.Normalize(location)
                : string.Empty,
            Domain = result.Location is { Length: > 0 } url ? ResourceUrlNormalizer.Domain(url) : string.Empty,
            Description = result.Snippet ?? string.Empty,
            Tags = SplitTags(result.Meta(ResultMetadataKeys.Tags)),
            ResourceType = classification.Type,
            Format = classification.Format,
            Access = classification.Access,
            OriginalSource = result.SourceId,
            OriginalProviderId = result.SourceId,
            OriginalResultId = result.Id,
            ThumbnailRef = result.ThumbnailUri,
            IsFavorite = result.IsPinned,
            Metadata = metadata,
        };
    }

    private static IReadOnlyList<string> SplitTags(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(tag => tag.Length > 0)];

    private void ClearFilters()
    {
        Filters.Reset();
        if (HasQuery)
        {
            _ = CommitSearchAsync();
        }
    }

    private void ApplyGrouping()
    {
        ResultsView.GroupDescriptions.Clear();

        switch (Grouping)
        {
            case ResultGrouping.Source:
                ResultsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ResultItemViewModel.SourceBadge)));
                break;
            case ResultGrouping.Type:
                ResultsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ResultItemViewModel.Kind)));
                break;
        }
    }

    private void CancelInFlight()
    {
        var previous = _inFlight;
        _inFlight = null;

        if (previous is null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already completed.
        }
    }

    private void OnActionFailed(Exception ex)
    {
        _logger.LogError(ex, "A search workspace action failed.");
        _toasts.Show(ToastKind.Error, "That action could not be completed",
            "Details were written to the diagnostics log.");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _debounce.Stop();
        _debounce.Tick -= OnDebounceElapsed;
        CancelInFlight();
        CancelPreview();
    }
}
