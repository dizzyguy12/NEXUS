namespace Nexus.App.ViewModels;

using System.Collections.ObjectModel;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Nexus.App.Infrastructure;
using Nexus.App.Services;
using Nexus.Core.Indexing;
using Nexus.Core.Providers;
using Nexus.Core.Release;
using Nexus.Core.Settings;
using Nexus.Search;

/// <summary>The workspaces reachable from the left navigation.</summary>
public enum Workspace
{
    /// <summary>The search workspace.</summary>
    Search,

    /// <summary>Recently changed and frequently opened items.</summary>
    Discover,

    /// <summary>Detected projects.</summary>
    Projects,

    /// <summary>Search providers.</summary>
    Sources,

    /// <summary>Provider, index and log diagnostics.</summary>
    Diagnostics,

    /// <summary>Optional local intelligence models and derived data.</summary>
    Intelligence,

    /// <summary>Exact duplicate-file finder.</summary>
    Duplicates,

    /// <summary>Index management.</summary>
    Index,

    /// <summary>Recorded application events.</summary>
    Activity,

    /// <summary>Pinned results and saved searches.</summary>
    Saved,

    /// <summary>User-created URL/resource collections.</summary>
    Resources,

    /// <summary>Settings.</summary>
    Settings,
}

/// <summary>One entry in the left navigation.</summary>
public sealed class NavigationItem : ObservableObject
{
    private bool _isSelected;

    /// <summary>Creates a navigation entry.</summary>
    public NavigationItem(Workspace workspace, string label, string iconKey, string shortcut)
    {
        Workspace = workspace;
        Label = label;
        IconKey = iconKey;
        Shortcut = shortcut;
    }

    /// <summary>The workspace this entry activates.</summary>
    public Workspace Workspace { get; }

    /// <summary>Label shown beside the icon.</summary>
    public string Label { get; }

    /// <summary>Resource key of the icon geometry.</summary>
    public string IconKey { get; }

    /// <summary>Keyboard shortcut hint.</summary>
    public string Shortcut { get; }

    /// <summary>True when this is the active workspace.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>A node in the source telemetry graph. Every value shown comes from a real provider.</summary>
public sealed class SourceNodeViewModel : ObservableObject
{
    private ProviderHealth _health;
    private bool _isActive;
    private string _statusText = string.Empty;

    /// <summary>Creates the node.</summary>
    public SourceNodeViewModel(string id, string label, double angleDegrees)
    {
        Id = id;
        Label = label;
        AngleDegrees = angleDegrees;
    }

    /// <summary>Provider identifier.</summary>
    public string Id { get; }

    /// <summary>Short label drawn beside the node.</summary>
    public string Label { get; }

    /// <summary>Position around the central node, in degrees.</summary>
    public double AngleDegrees { get; }

    /// <summary>Current provider health, driving the node colour.</summary>
    public ProviderHealth Health
    {
        get => _health;
        set => SetProperty(ref _health, value);
    }

    /// <summary>True while this source is actively being searched, driving the pulse.</summary>
    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    /// <summary>Short status line shown in the tooltip.</summary>
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }
}

/// <summary>
/// The application shell: navigation, the index activity readout and workspace routing.
/// Everything it displays is measured, never simulated.
/// </summary>
public sealed class ShellViewModel : ObservableObject, IDisposable
{
    private readonly IIndexingService _indexing;
    private readonly ISearchOrchestrator _orchestrator;
    private readonly ISettingsService _settings;
    private readonly Nexus.Platform.Windows.INetworkStatus _network;
    private readonly ILogger<ShellViewModel> _logger;
    private readonly DispatcherTimer _clock;

    private Workspace _current = Workspace.Search;
    private IndexProgress _progress = new();
    private bool _isOnline = true;
    private bool _disposed;

    /// <summary>Creates the shell view model.</summary>
    public ShellViewModel(
        IIndexingService indexing,
        ISearchOrchestrator orchestrator,
        ISettingsService settings,
        SearchViewModel search,
        DiscoverViewModel discover,
        ProjectsViewModel projects,
        SourcesViewModel sources,
        DiagnosticsViewModel diagnostics,
        IntelligenceViewModel intelligence,
        DuplicatesViewModel duplicates,
        IndexViewModel index,
        ActivityViewModel activity,
        SavedViewModel saved,
        ResourcesViewModel resources,
        SettingsViewModel settingsWorkspace,
        IToastService toasts,
        Nexus.Platform.Windows.INetworkStatus network,
        ILogger<ShellViewModel> logger)
    {
        _indexing = indexing;
        _orchestrator = orchestrator;
        _settings = settings;
        _network = network;
        _logger = logger;

        Search = search;
        Discover = discover;
        Projects = projects;
        Sources = sources;
        Diagnostics = diagnostics;
        Intelligence = intelligence;
        Duplicates = duplicates;
        Index = index;
        Activity = activity;
        Saved = saved;
        Resources = resources;
        SettingsWorkspace = settingsWorkspace;
        Toasts = toasts;

        Navigation = [.. BuildNavigation()];

        SourceNodes = [];
        RebuildSourceNodes();

        NavigateCommand = new RelayCommand(parameter =>
        {
            switch (parameter)
            {
                case Workspace workspace:
                    Navigate(workspace);
                    break;
                case NavigationItem item:
                    Navigate(item.Workspace);
                    break;

                // Ctrl+1..Ctrl+0 address navigation positions rather than fixed
                // workspaces, so the shortcuts always match the list this release shows.
                case string ordinal when int.TryParse(
                    ordinal, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var position)
                    && position >= 1 && position <= Navigation.Count:
                    Navigate(Navigation[position - 1].Workspace);
                    break;
            }
        });

        _indexing.ProgressChanged += OnIndexProgressChanged;
        _network.ConnectivityChanged += OnConnectivityChanged;
        _isOnline = _network.IsOnline;

        // The status strip shows relative times ("8s ago"), which have to be re-rendered
        // even when nothing else changes.
        _clock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
        _clock.Tick += (_, _) => OnPropertyChanged(nameof(LastSyncText));
        _clock.Start();

        Navigate(Workspace.Search);
    }

    /// <summary>
    /// Builds the left navigation for the release this build belongs to. Workspaces that
    /// belong to a later release are never created, so a 1.0 build has no unreachable
    /// screen and no shortcut that leads nowhere.
    /// </summary>
    private static IEnumerable<NavigationItem> BuildNavigation()
    {
        var position = 1;
        string Next()
        {
            var index = position++;
            return index switch
            {
                <= 9 => "Ctrl+" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                10 => "Ctrl+0",
                _ => string.Empty,
            };
        }

        yield return new NavigationItem(Workspace.Search, "Search", "Icon.Search", Next());
        yield return new NavigationItem(Workspace.Discover, "Discover", "Icon.Discover", Next());
        yield return new NavigationItem(Workspace.Projects, "Projects", "Icon.Projects", Next());
        yield return new NavigationItem(Workspace.Sources, "Sources", "Icon.Sources", Next());

        if (ReleaseFeatures.DiagnosticsCentre)
        {
            yield return new NavigationItem(Workspace.Diagnostics, "Diagnostics", "Icon.Sources", Next());
        }

        if (ReleaseFeatures.Intelligence)
        {
            yield return new NavigationItem(Workspace.Intelligence, "Intelligence", "Icon.Sources", Next());
        }

        if (ReleaseFeatures.DuplicateFinder)
        {
            yield return new NavigationItem(Workspace.Duplicates, "Duplicates", "Icon.Resources", Next());
        }

        yield return new NavigationItem(Workspace.Index, "Index", "Icon.Index", Next());
        yield return new NavigationItem(Workspace.Activity, "Activity", "Icon.Activity", Next());
        yield return new NavigationItem(Workspace.Saved, "Saved", "Icon.Saved", Next());
        yield return new NavigationItem(Workspace.Resources, "Resources", "Icon.Resources", string.Empty);
        yield return new NavigationItem(Workspace.Settings, "Settings", "Icon.Settings", "Ctrl+,");
    }

    /// <summary>Left navigation entries.</summary>
    public ObservableCollection<NavigationItem> Navigation { get; }

    /// <summary>Nodes for diagnostic source telemetry views.</summary>
    public ObservableCollection<SourceNodeViewModel> SourceNodes { get; }

    /// <summary>The search workspace.</summary>
    public SearchViewModel Search { get; }

    /// <summary>The discover workspace.</summary>
    public DiscoverViewModel Discover { get; }

    /// <summary>The projects workspace.</summary>
    public ProjectsViewModel Projects { get; }

    /// <summary>The sources workspace.</summary>
    public SourcesViewModel Sources { get; }

    /// <summary>The diagnostics workspace.</summary>
    public DiagnosticsViewModel Diagnostics { get; }

    /// <summary>The optional local intelligence workspace.</summary>
    public IntelligenceViewModel Intelligence { get; }

    /// <summary>The duplicate finder workspace.</summary>
    public DuplicatesViewModel Duplicates { get; }

    /// <summary>The index workspace.</summary>
    public IndexViewModel Index { get; }

    /// <summary>The activity workspace.</summary>
    public ActivityViewModel Activity { get; }

    /// <summary>The saved workspace.</summary>
    public SavedViewModel Saved { get; }

    /// <summary>The resource collections workspace.</summary>
    public ResourcesViewModel Resources { get; }

    /// <summary>The settings workspace.</summary>
    public SettingsViewModel SettingsWorkspace { get; }

    /// <summary>Transient notifications.</summary>
    public IToastService Toasts { get; }

    /// <summary>Switches workspace.</summary>
    public RelayCommand NavigateCommand { get; }

    /// <summary>
    /// Moves focus to the search field, switching to the Search workspace first. Bound to
    /// Ctrl+L, Ctrl+K and Ctrl+F so the field is always one keystroke away.
    /// </summary>
    public RelayCommand FocusSearchCommand { get; private set; } = new(() => { });

    /// <summary>Wired by the window, which owns the focusable element.</summary>
    public void AttachSearchFocus(Action focus) =>
        FocusSearchCommand = new RelayCommand(() =>
        {
            Navigate(Workspace.Search);
            focus();
        });

    /// <summary>Product name for the title bar.</summary>
    public static string ProductName => AppInfo.Name;

    /// <summary>Product version for the About panel.</summary>
    public static string ProductVersion => AppInfo.Version;

    /// <summary>The active workspace.</summary>
    public Workspace Current
    {
        get => _current;
        private set
        {
            if (SetProperty(ref _current, value))
            {
                OnPropertyChanged(nameof(CurrentTitle));
            }
        }
    }

    /// <summary>Title of the active workspace, shown in the header.</summary>
    public string CurrentTitle =>
        Navigation.FirstOrDefault(n => n.Workspace == Current)?.Label ?? "Search";

    /// <summary>Live indexing progress.</summary>
    public IndexProgress Progress
    {
        get => _progress;
        private set
        {
            if (SetProperty(ref _progress, value))
            {
                OnPropertyChanged(nameof(IndexStatusText));
                OnPropertyChanged(nameof(IndexCountText));
                OnPropertyChanged(nameof(LastSyncText));
                OnPropertyChanged(nameof(IsIndexing));
            }
        }
    }

    /// <summary>True while an index pass is running.</summary>
    public bool IsIndexing => Progress.IsRunning;

    /// <summary>Short status word shown beside the index indicator.</summary>
    public string IndexStatusText => Progress switch
    {
        { IsPaused: true } => "INDEX PAUSED",
        { IsRunning: true } => "INDEXING",
        { TotalIndexed: 0 } => "INDEX EMPTY",
        _ => "INDEX ONLINE",
    };

    /// <summary>Item count for the status strip.</summary>
    public string IndexCountText =>
        Progress.TotalIndexed == 0 ? string.Empty : $"{Format.Count(Progress.TotalIndexed)} ITEMS";

    /// <summary>Time since the last completed pass.</summary>
    public string LastSyncText =>
        Progress.LastSyncUtc is { } sync ? $"LAST SYNC {Format.Relative(sync).ToUpperInvariant()}" : string.Empty;

    /// <summary>True when the machine has a usable network connection.</summary>
    public bool IsOnline
    {
        get => _isOnline;
        private set
        {
            if (SetProperty(ref _isOnline, value))
            {
                OnPropertyChanged(nameof(ConnectivityText));
            }
        }
    }

    /// <summary>Connectivity label for the status strip.</summary>
    public string ConnectivityText => IsOnline ? "ONLINE" : "OFFLINE";

    /// <summary>Loads the state every workspace needs before the window is shown.</summary>
    public async Task InitializeAsync()
    {
        await Search.InitializeAsync();
        Progress = _indexing.Progress;
    }

    /// <summary>Re-reads provider status and updates source-dependent UI.</summary>
    public async Task RefreshSourcesAsync()
    {
        await Sources.RefreshAsync();
        UpdateSourceNodes();
        Search.RefreshProviderFilters();
    }

    /// <summary>Activates a workspace and loads its data.</summary>
    public void Navigate(Workspace workspace)
    {
        // A workspace that this release does not ship has no view and no view model
        // wired up, so a stale shortcut or deep link is ignored rather than obeyed.
        if (!Navigation.Any(item => item.Workspace == workspace))
        {
            return;
        }

        Current = workspace;

        foreach (var item in Navigation)
        {
            item.IsSelected = item.Workspace == workspace;
        }

        // Each workspace refreshes on entry rather than polling in the background, so a
        // screen the user never opens costs nothing.
        _ = workspace switch
        {
            Workspace.Discover => RunSafely(Discover.RefreshAsync),
            Workspace.Projects => RunSafely(Projects.RefreshAsync),
            Workspace.Sources => RunSafely(RefreshSourcesAsync),
            Workspace.Diagnostics => RunSafely(Diagnostics.RefreshAsync),
            Workspace.Intelligence => RunSafely(Intelligence.RefreshAsync),
            Workspace.Duplicates => RunSafely(Duplicates.RefreshAsync),
            Workspace.Index => RunSafely(Index.RefreshAsync),
            Workspace.Activity => RunSafely(Activity.RefreshAsync),
            Workspace.Saved => RunSafely(Saved.RefreshAsync),
            Workspace.Resources => RunSafely(Resources.RefreshAsync),
            Workspace.Settings => RunSafely(SettingsWorkspace.RefreshAsync),
            Workspace.Search => RunSafely(() =>
            {
                Search.RefreshProviderFilters();
                return Task.CompletedTask;
            }),
            _ => Task.CompletedTask,
        };
    }

    private async Task RunSafely(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A workspace failed to load.");
            Toasts.Show(ToastKind.Error, "That view could not be loaded",
                "Details were written to the diagnostics log.");
        }
    }

    private void RebuildSourceNodes()
    {
        SourceNodes.Clear();

        var providers = _orchestrator.Providers.ToList();
        if (providers.Count == 0)
        {
            return;
        }

        // Distribute the nodes evenly around the central NEXUS node.
        var step = 360.0 / providers.Count;
        for (var i = 0; i < providers.Count; i++)
        {
            var descriptor = providers[i].Descriptor;
            SourceNodes.Add(new SourceNodeViewModel(
                descriptor.Id,
                descriptor.DisplayName.ToUpperInvariant(),
                (-90 + (step * i)) % 360));
        }

        UpdateSourceNodes();
    }

    /// <summary>Pushes real provider health into diagnostic source telemetry.</summary>
    public void UpdateSourceNodes()
    {
        foreach (var node in SourceNodes)
        {
            var provider = _orchestrator.Providers.FirstOrDefault(p => p.Descriptor.Id == node.Id);
            if (provider is null)
            {
                continue;
            }

            node.Health = provider.Status.Health;
            node.StatusText = provider.Status.Message;
        }
    }

    /// <summary>Marks which sources are currently being queried in diagnostic telemetry.</summary>
    public void SetActiveSources(IReadOnlyCollection<string> activeIds)
    {
        foreach (var node in SourceNodes)
        {
            node.IsActive = activeIds.Contains(node.Id);
        }
    }

    private void OnIndexProgressChanged(object? sender, IndexProgress progress) =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Progress = progress);

    private void OnConnectivityChanged(object? sender, bool online) =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            IsOnline = online;
            UpdateSourceNodes();

            Toasts.Show(
                online ? ToastKind.Success : ToastKind.Warning,
                online ? "Back online" : "Working offline",
                online ? "Online sources are available again." : "Local search continues to work normally.");
        });

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _clock.Stop();
        _indexing.ProgressChanged -= OnIndexProgressChanged;
        _network.ConnectivityChanged -= OnConnectivityChanged;
        Search.Dispose();
    }
}
