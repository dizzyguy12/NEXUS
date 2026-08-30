namespace Nexus.App.ViewModels;

using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Extensions.Logging;
using Nexus.App.Infrastructure;
using Nexus.App.Services;
using Nexus.Core.Indexing;
using Nexus.Core.Security;
using Nexus.Core.Settings;
using Nexus.Storage;

/// <summary>A folder offered during onboarding, with a real item count once scanning starts.</summary>
public sealed class CandidateLocation : ObservableObject
{
    private bool _isSelected;

    /// <summary>Creates a candidate.</summary>
    public CandidateLocation(string path, string label, string description, bool isSelected)
    {
        Path = path;
        Label = label;
        Description = description;
        _isSelected = isSelected;
    }

    /// <summary>Absolute path.</summary>
    public string Path { get; }

    /// <summary>Folder name shown to the user.</summary>
    public string Label { get; }

    /// <summary>One line explaining what lives there.</summary>
    public string Description { get; }

    /// <summary>Whether NEXUS will index it.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>True when the folder actually exists on this machine.</summary>
    public bool Exists => Directory.Exists(Path);
}

/// <summary>
/// First-run flow: explain the product, choose what to index, optionally connect online
/// sources, then build the first index while showing real progress.
/// </summary>
public sealed class OnboardingViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly IIndexingService _indexing;
    private readonly IIndexStore _store;
    private readonly ISecretStore _secrets;
    private readonly IDialogService _dialogs;
    private readonly ILogger<OnboardingViewModel> _logger;

    private int _pageIndex;
    private bool _isIndexing;
    private bool _isComplete;
    private string _progressText = "Preparing…";
    private long _indexedCount;

    /// <summary>Raised when the flow finishes and the window should close.</summary>
    public event Action? Finished;

    /// <summary>Creates the view model.</summary>
    public OnboardingViewModel(
        ISettingsService settings,
        IIndexingService indexing,
        IIndexStore store,
        ISecretStore secrets,
        IDialogService dialogs,
        ILogger<OnboardingViewModel> logger)
    {
        _settings = settings;
        _indexing = indexing;
        _store = store;
        _secrets = secrets;
        _dialogs = dialogs;
        _logger = logger;

        Candidates = BuildCandidates();

        NextCommand = new AsyncRelayCommand(NextAsync, () => CanAdvance);
        BackCommand = new RelayCommand(() => PageIndex--, () => PageIndex > 0 && !IsIndexing);
        AddFolderCommand = new RelayCommand(AddFolder);
        ConnectGitHubCommand = new RelayCommand(() => PromptForSecret(SecretKeys.GitHubToken, "GitHub access token"));
        ConnectYouTubeCommand = new RelayCommand(() => PromptForSecret(SecretKeys.YouTubeApiKey, "YouTube Data API key"));
        SkipToAppCommand = new AsyncRelayCommand(FinishAsync);

        _indexing.ProgressChanged += OnProgressChanged;
    }

    /// <summary>Folders offered on the location page.</summary>
    public ObservableCollection<CandidateLocation> Candidates { get; }

    /// <summary>Advances to the next page, or finishes.</summary>
    public AsyncRelayCommand NextCommand { get; }

    /// <summary>Returns to the previous page.</summary>
    public RelayCommand BackCommand { get; }

    /// <summary>Adds a custom folder.</summary>
    public RelayCommand AddFolderCommand { get; }

    /// <summary>Stores a GitHub token.</summary>
    public RelayCommand ConnectGitHubCommand { get; }

    /// <summary>Stores a YouTube API key.</summary>
    public RelayCommand ConnectYouTubeCommand { get; }

    /// <summary>Enters the application without waiting for the first index to complete.</summary>
    public AsyncRelayCommand SkipToAppCommand { get; }

    /// <summary>Total number of pages.</summary>
    public int PageCount => 4;

    /// <summary>Zero-based index of the visible page.</summary>
    public int PageIndex
    {
        get => _pageIndex;
        private set
        {
            if (SetProperty(ref _pageIndex, value))
            {
                OnPropertyChanged(nameof(IsWelcomePage));
                OnPropertyChanged(nameof(IsLocationsPage));
                OnPropertyChanged(nameof(IsSourcesPage));
                OnPropertyChanged(nameof(IsIndexPage));
                OnPropertyChanged(nameof(CanAdvance));
                OnPropertyChanged(nameof(NextLabel));
                OnPropertyChanged(nameof(StepLabel));
            }
        }
    }

    /// <summary>True on the welcome page.</summary>
    public bool IsWelcomePage => PageIndex == 0;

    /// <summary>True on the location-selection page.</summary>
    public bool IsLocationsPage => PageIndex == 1;

    /// <summary>True on the online-sources page.</summary>
    public bool IsSourcesPage => PageIndex == 2;

    /// <summary>True on the initial-index page.</summary>
    public bool IsIndexPage => PageIndex == 3;

    /// <summary>Step counter shown in the header.</summary>
    public string StepLabel => $"STEP {PageIndex + 1} OF {PageCount}";

    /// <summary>Label of the primary button.</summary>
    public string NextLabel => PageIndex switch
    {
        0 => "Get started",
        1 => "Continue",
        2 => "Build my index",
        _ => "Open NEXUS",
    };

    /// <summary>True when the primary button should be enabled.</summary>
    public bool CanAdvance => PageIndex != 1 || Candidates.Any(c => c.IsSelected);

    /// <summary>True while the first index is building.</summary>
    public bool IsIndexing
    {
        get => _isIndexing;
        private set => SetProperty(ref _isIndexing, value);
    }

    /// <summary>True once the first pass has completed.</summary>
    public bool IsComplete
    {
        get => _isComplete;
        private set => SetProperty(ref _isComplete, value);
    }

    /// <summary>Live progress line on the index page.</summary>
    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    /// <summary>Number of items indexed so far.</summary>
    public long IndexedCount
    {
        get => _indexedCount;
        private set
        {
            if (SetProperty(ref _indexedCount, value))
            {
                OnPropertyChanged(nameof(IndexedCountText));
            }
        }
    }

    /// <summary>Formatted item count.</summary>
    public string IndexedCountText => Format.Count(IndexedCount);

    /// <summary>True when a GitHub token has been stored.</summary>
    public bool HasGitHubToken => _secrets.Has(SecretKeys.GitHubToken);

    /// <summary>True when a YouTube key has been stored.</summary>
    public bool HasYouTubeKey => _secrets.Has(SecretKeys.YouTubeApiKey);

    private static ObservableCollection<CandidateLocation> BuildCandidates()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Downloads has no SpecialFolder entry; it sits beside the other profile folders.
        var candidates = new List<CandidateLocation>
        {
            Make(Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                "Desktop", "Whatever you are working on right now", selected: true),
            Make(Path.Combine(profile, "Downloads"),
                "Downloads", "Assets, archives and installers you have collected", selected: true),
            Make(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Documents", "Notes, documents and project files", selected: true),
            Make(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "Pictures", "Images, references and screenshots", selected: false),
            Make(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                "Videos", "Footage, captures and references", selected: false),
            Make(Path.Combine(profile, "source"),
                "Source", "Code repositories and development projects", selected: false),
        };

        return [.. candidates.Where(c => c.Exists)];

        static CandidateLocation Make(string path, string label, string description, bool selected) =>
            new(path, label, description, selected && Directory.Exists(path));
    }

    private void AddFolder()
    {
        var folder = _dialogs.PickFolder("Choose a folder for NEXUS to index");
        if (folder is null || Candidates.Any(c => string.Equals(c.Path, folder, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        Candidates.Add(new CandidateLocation(folder, Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)),
            "Custom location", isSelected: true));
        OnPropertyChanged(nameof(CanAdvance));
    }

    private void PromptForSecret(string key, string label)
    {
        var value = _dialogs.PromptForText(
            $"Connect {label}",
            $"Paste your {label}. It is encrypted with Windows DPAPI and stays on this computer.\n\n" +
            "You can skip this and add it later in Settings.");

        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        _secrets.Set(key, value.Trim());
        OnPropertyChanged(nameof(HasGitHubToken));
        OnPropertyChanged(nameof(HasYouTubeKey));
    }

    private async Task NextAsync()
    {
        switch (PageIndex)
        {
            case 0:
            case 1 when !CanAdvance:
                PageIndex++;
                return;

            case 1:
                await SaveLocationsAsync();
                PageIndex++;
                return;

            case 2:
                await SaveProviderChoicesAsync();
                PageIndex++;
                await StartInitialIndexAsync();
                return;

            default:
                await FinishAsync();
                return;
        }
    }

    private async Task SaveLocationsAsync()
    {
        var chosen = Candidates.Where(c => c.IsSelected).Select(c => c.Path).ToList();

        await _settings.UpdateAsync(s =>
        {
            s.Index.Locations = [.. chosen];
            s.Index.PausedLocations.Clear();
        });
    }

    private async Task SaveProviderChoicesAsync()
    {
        await _settings.UpdateAsync(s =>
        {
            // GitHub repository search works without credentials, so it is on by default.
            // The other online sources stay off until they are actually configured.
            s.Providers.GitHub.Enabled = true;
            s.Providers.YouTube.Enabled = _secrets.Has(SecretKeys.YouTubeApiKey);
        });
    }

    private async Task StartInitialIndexAsync()
    {
        IsIndexing = true;
        ProgressText = "Starting the first scan…";

        try
        {
            await _indexing.StartAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The initial index could not be started.");
            ProgressText = "The first scan could not be started. You can retry from the Index screen.";
            IsIndexing = false;
            IsComplete = true;
        }
    }

    private void OnProgressChanged(object? sender, IndexProgress progress)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            IndexedCount = progress.TotalIndexed;

            if (progress.IsRunning)
            {
                IsIndexing = true;
                ProgressText = progress.CurrentLocation is { Length: > 0 } location
                    ? $"Scanning {location}…"
                    : "Scanning…";
            }
            else if (IsIndexing)
            {
                IsIndexing = false;
                IsComplete = true;
                ProgressText = progress.TotalIndexed > 0
                    ? "Your index is ready."
                    : "No files were found in the folders you chose. You can add more from the Index screen.";
            }
        });
    }

    private async Task FinishAsync()
    {
        await _settings.UpdateAsync(s => s.OnboardingCompleted = true);
        _indexing.ProgressChanged -= OnProgressChanged;
        Finished?.Invoke();
    }
}
