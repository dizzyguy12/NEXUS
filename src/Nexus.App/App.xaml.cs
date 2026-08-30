namespace Nexus.App;

using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nexus.App.Services;
using Nexus.App.ViewModels;
using Nexus.App.Views;
using Nexus.Core;
using Nexus.Core.Activity;
using Nexus.Core.Indexing;
using Nexus.Core.Providers;
using Nexus.Core.Release;
using Nexus.Core.Security;
using Nexus.Core.Settings;
using Nexus.Indexing;
using Nexus.Intelligence.Embeddings;
using Nexus.Intelligence.Indexing;
using Nexus.Intelligence.Providers;
using Nexus.Intelligence.QueryInterpretation;
using Nexus.Intelligence.Runtime;
using Nexus.Intelligence.Speech;
using Nexus.Intelligence.VectorSearch;
using Nexus.Intelligence.Vision;
using Nexus.Platform.Windows;
using Nexus.Providers.Local;
using Nexus.Providers.Remote;
using Nexus.Search;
using Nexus.Storage;

/// <summary>
/// Application entry point and composition root. This is the only place that knows how
/// every part of NEXUS fits together; nothing below it resolves services by locator.
/// </summary>
public partial class App : Application
{
    private ServiceProvider? _services;
    private FileLoggerProvider? _fileLogger;
    private TrayIconService? _tray;
    private GlobalHotkeyService? _hotkey;
    private ILogger<App>? _logger;
    private Mutex? _singleInstance;
    private Task? _exitTask;

    /// <summary>The resolved service provider, available to views that need late binding.</summary>
    public IServiceProvider Services =>
        _services ?? throw new InvalidOperationException("Services are not available before startup completes.");

    /// <inheritdoc />
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // A second launch should surface the running window rather than start a second
        // indexer against the same database.
        _singleInstance = new Mutex(initiallyOwned: true, @"Local\NEXUS.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            SingleInstanceSignal.SignalExistingInstance(e.Args);
            Shutdown();
            return;
        }

        ApplyDataRootOverride(e.Args);
        NexusPaths.EnsureCreated();

        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        DispatcherUnhandledException += OnDispatcherException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        _services = BuildServices();
        _logger = _services.GetRequiredService<ILogger<App>>();
        _logger.LogInformation("NEXUS {Version} starting.", AppInfo.Version);

        _ = StartAsync(e.Args);
    }

    /// <summary>True when NEXUS was launched to verify that it can start, then exit.</summary>
    private static bool IsStartupSelfCheck(string[] args) =>
        args.Contains("--exit-after-startup", StringComparer.OrdinalIgnoreCase);

    private static bool TryReadQuickSearchBenchmarkOutput(string[] args, out string outputPath)
    {
        outputPath = string.Empty;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--benchmark-quick-search-output", StringComparison.OrdinalIgnoreCase)
                && i + 1 < args.Length
                && !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                outputPath = Path.GetFullPath(args[i + 1]);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Exercises the whole startup path without ever showing a window, then exits.
    ///
    /// This is what the release pipeline runs. It deliberately does the expensive parts -
    /// opening the index, resolving every provider, refreshing their status - because a
    /// smoke test that only proves the process launched proves almost nothing.
    /// </summary>
    private async Task RunStartupSelfCheckAsync(IServiceProvider services, ShellViewModel shell)
    {
        var failures = new List<string>();

        try
        {
            var orchestrator = services.GetRequiredService<ISearchOrchestrator>();
            await orchestrator.RefreshProvidersAsync(CancellationToken.None);

            if (orchestrator.Providers.Count == 0)
            {
                failures.Add("No search providers were registered.");
            }

            foreach (var provider in orchestrator.Providers)
            {
                if (provider.Descriptor.Id.Length == 0)
                {
                    failures.Add("A provider reported an empty identifier.");
                }
            }

            var store = services.GetRequiredService<IIndexStore>();
            var statistics = await store.GetStatisticsAsync();
            _logger?.LogInformation(
                "Startup self-check: {Providers} providers, {Items} indexed items, database {Bytes} bytes.",
                orchestrator.Providers.Count, statistics.TotalItems, statistics.DatabaseBytes);

            // Running one real query proves the search pipeline is wired end to end,
            // not merely that its objects could be constructed.
            var response = await orchestrator.SearchOnceAsync(
                new Nexus.Core.Query.SearchRequest
                {
                    Query = services.GetRequiredService<QueryParser>().Parse("nexus"),
                    Mode = Nexus.Core.Model.SearchMode.Local,
                    MaxResultsPerProvider = 5,
                    MaxTotalResults = 5,
                    ProviderTimeout = TimeSpan.FromSeconds(10),
                    IsOffline = true,
                },
                CancellationToken.None);

            foreach (var providerResponse in response.Providers)
            {
                if (providerResponse.Outcome == Nexus.Core.Query.ProviderOutcome.Failed)
                {
                    failures.Add(
                        $"Provider {providerResponse.SourceId} failed: "
                        + (providerResponse.Detail ?? providerResponse.UserMessage ?? "no detail reported"));
                }
            }

            _logger?.LogInformation(
                "Startup self-check completed a local search across {Count} providers.",
                response.Providers.Count);
        }
        catch (Exception ex)
        {
            failures.Add(ex.ToString());
        }

        _ = shell;

        if (failures.Count > 0)
        {
            _logger?.LogCritical("Startup self-check failed:\n{Failures}", string.Join("\n", failures));
            await ExitApplicationAsync(2);
            return;
        }

        _logger?.LogInformation("Startup self-check passed.");
        await ExitApplicationAsync();
    }

    private static void ApplyDataRootOverride(string[] args)
    {
        var configured = Environment.GetEnvironmentVariable("NEXUS_DATA_ROOT");

        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--data-root", StringComparison.OrdinalIgnoreCase)
                && i + 1 < args.Length
                && !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                configured = args[i + 1];
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(configured))
        {
            NexusPaths.OverrideRoot(Path.GetFullPath(configured));
        }
    }

    private async Task StartAsync(string[] args)
    {
        var services = Services;
        var settings = services.GetRequiredService<ISettingsService>();
        var activity = services.GetRequiredService<IActivityLog>();
        var toasts = services.GetRequiredService<IToastService>();

        try
        {
            await settings.LoadAsync();
            ApplyMediaToolchainSettings(settings.Current);
            settings.Changed += (_, e) => ApplyMediaToolchainSettings(e.Current);

            foreach (var issue in settings.LoadIssues)
            {
                // A repaired setting is reported once rather than silently changing behaviour.
                toasts.Show(ToastKind.Warning, "A setting was repaired", $"{issue.Path}: {issue.Message}");
            }

            var store = services.GetRequiredService<IIndexStore>();
            await store.InitializeAsync();

            activity.Record(ActivityCategory.Application, ActivitySeverity.Info,
                $"NEXUS {AppInfo.Version} started");

            var shell = services.GetRequiredService<ShellViewModel>();
            await shell.InitializeAsync();

            var window = services.GetRequiredService<MainWindow>();
            MainWindow = window;

            // A release build is verified by running this path for real: settings load,
            // the database opens and migrates, the shell and every provider resolve, and
            // the process exits 0. Anything that would fail on a user's first launch
            // fails the build instead.
            if (IsStartupSelfCheck(args))
            {
                await RunStartupSelfCheckAsync(services, shell);
                return;
            }

            if (TryReadQuickSearchBenchmarkOutput(args, out var quickSearchBenchmarkOutput))
            {
                await RunQuickSearchBenchmarkAsync(services, quickSearchBenchmarkOutput);
                return;
            }

            // Onboarding runs before the main window is ever shown, so a first-time user
            // never lands in an empty interface wondering what to do.
            if (!settings.Current.OnboardingCompleted && !IsStartupSelfCheck(args))
            {
                var onboarding = services.GetRequiredService<OnboardingWindow>();
                if (onboarding.ShowDialog() != true)
                {
                    _logger?.LogInformation("Onboarding was cancelled; exiting.");
                    await ExitApplicationAsync();
                    return;
                }
            }

            SetUpTray(settings);
            SetUpHotkey(settings);

            var startHidden = args.Contains("--minimized", StringComparer.OrdinalIgnoreCase)
                              && settings.Current.General.StartMinimized
                              && settings.Current.General.ShowTrayIcon;

            if (!startHidden)
            {
                window.Show();
            }

            SingleInstanceSignal.Listen(args => Dispatcher.Invoke(() => HandleActivation(window, shell, args, restore: true)));
            HandleActivation(window, shell, args, restore: false);

            // Indexing starts after the window is interactive: the user can search whatever
            // is already indexed while the catch-up pass runs.
            var indexing = services.GetRequiredService<IIndexingService>();
            await indexing.StartAsync();

            await services.GetRequiredService<ISearchOrchestrator>().RefreshProvidersAsync(CancellationToken.None);
            await shell.RefreshSourcesAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogCritical(ex, "NEXUS failed to start.");
            MessageBox.Show(
                "NEXUS could not start.\n\n" +
                $"A startup error was recorded in:\n{NexusPaths.LogDirectory}",
                "NEXUS", MessageBoxButton.OK, MessageBoxImage.Error);
            await ExitApplicationAsync(1);
        }
    }

    /// <summary>
    /// Points the media toolchain at any folder the user configured. Called on load and on
    /// every settings change so a corrected path takes effect without a restart.
    /// </summary>
    private static void ApplyMediaToolchainSettings(NexusSettings settings)
    {
        var configured = settings.Media?.FfmpegDirectory;
        if (!string.Equals(Nexus.Core.Media.MediaToolchain.ConfiguredDirectory, configured, StringComparison.Ordinal))
        {
            Nexus.Core.Media.MediaToolchain.ConfiguredDirectory = configured;
            Nexus.Core.Media.MediaToolchain.Invalidate();
        }
    }

    private async Task RunQuickSearchBenchmarkAsync(IServiceProvider services, string outputPath)
    {
        var store = services.GetRequiredService<IIndexStore>();
        await SeedQuickSearchBenchmarkAsync(store);

        var window = services.GetRequiredService<QuickSearchWindow>();
        var search = services.GetRequiredService<SearchViewModel>();

        var openSamples = new List<double>();
        var inputSamples = new List<double>();
        var firstResultSamples = new List<double>();
        const int Runs = 8;

        for (var i = 0; i < Runs; i++)
        {
            search.Clear();
            if (window.IsVisible)
            {
                window.Hide();
            }

            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

            var opening = Stopwatch.StartNew();
            window.Toggle();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            opening.Stop();

            if (!window.IsVisible)
            {
                throw new InvalidOperationException(
                    "Quick Search benchmark: the overlay did not become visible.");
            }

            openSamples.Add(opening.Elapsed.TotalMilliseconds);

            // Being on screen is not the same as being ready to type into. Wait for the query
            // box to actually take keyboard focus, and measure that rather than reusing the
            // opening figure, so the number means what its name says.
            var focusing = Stopwatch.StartNew();
            while (!window.IsQueryInputFocused && focusing.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input);
            }

            focusing.Stop();

            if (!window.IsQueryInputFocused)
            {
                throw new InvalidOperationException(
                    "Quick Search benchmark: focus never reached the search box, so the overlay "
                    + "opened but could not be typed into.");
            }

            inputSamples.Add(opening.Elapsed.TotalMilliseconds + focusing.Elapsed.TotalMilliseconds);

            var queryStopwatch = Stopwatch.StartNew();
            var firstResult = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            NotifyCollectionChangedEventHandler? handler = null;
            handler = (_, _) =>
            {
                if (search.Results.Count > 0)
                {
                    firstResult.TrySetResult(queryStopwatch.Elapsed.TotalMilliseconds);
                }
            };
            search.Results.CollectionChanged += handler;

            try
            {
                search.QueryText = "nexus benchmark result";
                await search.CommitSearchAsync();
                if (!firstResult.Task.IsCompleted && search.Results.Count > 0)
                {
                    firstResult.TrySetResult(queryStopwatch.Elapsed.TotalMilliseconds);
                }

                if (firstResult.Task.IsCompletedSuccessfully)
                {
                    firstResultSamples.Add(await firstResult.Task);
                }
            }
            finally
            {
                search.Results.CollectionChanged -= handler;
                queryStopwatch.Stop();
                window.Hide();
            }
        }

        var report = new
        {
            product = "NEXUS",
            benchmark = "Quick Search",
            capturedUtc = DateTimeOffset.UtcNow,
            runs = Runs,
            coldOpeningMs = openSamples.Count > 0 ? openSamples[0] : 0,
            warmOpeningMedianMs = Median(openSamples.Skip(1).ToList()),
            warmOpeningP95Ms = Percentile(openSamples.Skip(1).ToList(), 0.95),
            inputUsableMedianMs = Median(inputSamples),
            inputUsableP95Ms = Percentile(inputSamples, 0.95),
            firstResultMedianMs = Median(firstResultSamples),
            firstResultP95Ms = Percentile(firstResultSamples, 0.95),
            resultSamples = firstResultSamples.Count,
        };

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
        }));

        _logger?.LogInformation("Quick Search benchmark wrote {Path}.", outputPath);
        await ExitApplicationAsync();
    }

    private static async Task SeedQuickSearchBenchmarkAsync(IIndexStore store)
    {
        var locationId = await store.UpsertLocationAsync(new IndexedLocation
        {
            Path = @"C:\NEXUS-Benchmark",
            DisplayName = "NEXUS Benchmark",
        });

        var now = DateTimeOffset.UtcNow;
        var file = new IndexedFile
        {
            LocationId = locationId,
            Path = @"C:\NEXUS-Benchmark\nexus-benchmark-result.txt",
            Directory = @"C:\NEXUS-Benchmark",
            Name = "nexus-benchmark-result.txt",
            NameWithoutExtension = "nexus-benchmark-result",
            Extension = "txt",
            Kind = Nexus.Core.Model.ResultKind.Document,
            IsDirectory = false,
            SizeBytes = 128,
            CreatedUtc = now,
            ModifiedUtc = now,
            IndexedUtc = now,
            State = IndexEntryState.ContentIndexed,
            Fingerprint = IndexedFile.BuildFingerprint(128, now),
        };

        await store.UpsertFilesAsync(
        [
            new IndexedFileWrite
            {
                File = file,
                SearchableName = "nexus benchmark result",
                SearchablePath = file.Path,
                SearchableContent = "Deterministic benchmark result for Quick Search startup timing.",
            },
        ]);
    }

    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }

    private static double Percentile(IReadOnlyList<double> values, double percentile)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(v => v).ToList();
        var index = Math.Clamp((int)Math.Ceiling(sorted.Count * percentile) - 1, 0, sorted.Count - 1);
        return sorted[index];
    }

    private ServiceProvider BuildServices()
    {
        var collection = new ServiceCollection();

        _fileLogger = new FileLoggerProvider(new FileLoggerOptions
        {
            Directory = NexusPaths.LogDirectory,
#if DEBUG
            MinimumLevel = LogLevel.Debug,
#else
            MinimumLevel = LogLevel.Information,
#endif
        });

        collection.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddProvider(_fileLogger);
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        collection.AddHttpClient();

        // ---- Configuration and platform -------------------------------
        collection.AddSingleton<ISettingsService, JsonSettingsService>();
        collection.AddSingleton<ISecretStore, DpapiSecretStore>();
        collection.AddSingleton<IShellService, ShellService>();
        collection.AddSingleton<IStartupRegistration, StartupRegistration>();
        collection.AddSingleton<IExplorerContextMenuRegistration, ExplorerContextMenuRegistration>();
        collection.AddSingleton<INetworkStatus, NetworkStatus>();

        // ---- Storage ---------------------------------------------------
        collection.AddSingleton(provider =>
        {
            var settings = provider.GetRequiredService<ISettingsService>();
            var configured = settings.Current.Index.DatabasePath;
            var path = string.IsNullOrWhiteSpace(configured) ? NexusPaths.DefaultDatabaseFile : configured;
            return new NexusDatabase(provider.GetRequiredService<ILogger<NexusDatabase>>(), path);
        });
        collection.AddSingleton<IIndexStore, SqliteIndexStore>();
        collection.AddSingleton<ILibraryStore, SqliteLibraryStore>();
        collection.AddSingleton<IResourceStore, SqliteResourceStore>();
        collection.AddSingleton<IActivityLog, SqliteActivityLog>();
        collection.AddSingleton<IProviderCache>(provider =>
        {
            var settings = provider.GetRequiredService<ISettingsService>();
            // Honouring the privacy switch at composition time means a disabled cache is
            // genuinely never written, not merely bypassed on read.
            return settings.Current.Providers.EnableCache && settings.Current.Privacy.StoreProviderCache
                ? new SqliteProviderCache(
                    provider.GetRequiredService<NexusDatabase>(),
                    provider.GetRequiredService<ILogger<SqliteProviderCache>>())
                : new NullProviderCache();
        });

        // ---- Indexing --------------------------------------------------
        collection.AddSingleton<TextExtractor>();
        collection.AddSingleton<IOcrEngine, TesseractOcrEngine>();
        collection.AddSingleton<UsnVolumeEnumerator>();
        collection.AddSingleton<UsnChangeJournal>();
        collection.AddSingleton<FileCrawler>();
        collection.AddSingleton<FileSystemMonitor>();
        collection.AddSingleton<IIndexingService, IndexingService>();

        // ---- Optional local intelligence ------------------------------
        collection.AddSingleton<IOllamaRuntime, OllamaRuntime>();
        collection.AddSingleton<ITextEmbeddingService, OllamaTextEmbeddingService>();
        collection.AddSingleton<IIntelligenceVectorStore, SqliteIntelligenceVectorStore>();
        collection.AddSingleton<ISemanticTextSource, SqliteSemanticTextSource>();
        collection.AddSingleton<SemanticChunker>();
        collection.AddSingleton<ISemanticIndexingService, SemanticIndexingService>();
        collection.AddSingleton<IVisualEmbeddingService, SigLipVisualEmbeddingService>();
        collection.AddSingleton<IVisualIndexingService, VisualIndexingService>();
        collection.AddSingleton<ISpeechTranscriptionService, WhisperSpeechTranscriptionService>();
        collection.AddSingleton<ITranscriptStore, SqliteTranscriptStore>();
        collection.AddSingleton<ISpeechIndexingService, SpeechIndexingService>();
        collection.AddSingleton<IQueryInterpreter, QwenQueryInterpreter>();

        // ---- Search ----------------------------------------------------
        collection.AddSingleton<QueryParser>();
        collection.AddSingleton<RelevanceRanker>();

        // Semantic re-ranking is a real embedding-backed service in 2.0 and genuinely
        // absent below it: an earlier release registers the unavailable implementation
        // so that every caller takes the deterministic path, not a pretend one.
        if (ReleaseFeatures.Intelligence)
        {
            collection.AddSingleton<ISemanticSearchProvider, EmbeddingSemanticRanker>();
        }
        else
        {
            collection.AddSingleton<ISemanticSearchProvider>(_ => UnavailableSemanticSearchProvider.Instance);
        }

        collection.AddSingleton<LocalSearchProvider>();
        collection.AddSingleton<BrowserSearchProvider>();
        collection.AddSingleton<SavedResourceSearchProvider>();
        collection.AddSingleton<ProjectSearchProvider>();
        collection.AddSingleton<GitHubSearchProvider>();
        collection.AddSingleton<YouTubeSearchProvider>();
        collection.AddSingleton<WebSearchProvider>();

        if (ReleaseFeatures.Intelligence)
        {
            collection.AddSingleton<SemanticSearchProvider>();
            collection.AddSingleton<VisualSearchProvider>();
            collection.AddSingleton<TranscriptSearchProvider>();
        }

        collection.AddSingleton<IEnumerable<ISearchProvider>>(provider =>
        {
            var providers = new List<ISearchProvider> { provider.GetRequiredService<LocalSearchProvider>() };

            if (ReleaseFeatures.Intelligence)
            {
                providers.Add(provider.GetRequiredService<SemanticSearchProvider>());
                providers.Add(provider.GetRequiredService<VisualSearchProvider>());
                providers.Add(provider.GetRequiredService<TranscriptSearchProvider>());
            }

            providers.Add(provider.GetRequiredService<BrowserSearchProvider>());
            providers.Add(provider.GetRequiredService<SavedResourceSearchProvider>());
            providers.Add(provider.GetRequiredService<ProjectSearchProvider>());
            providers.Add(provider.GetRequiredService<GitHubSearchProvider>());
            providers.Add(provider.GetRequiredService<YouTubeSearchProvider>());
            providers.Add(provider.GetRequiredService<WebSearchProvider>());
            return providers;
        });

        collection.AddSingleton<SearchOrchestrator>();
        collection.AddSingleton<ISearchOrchestrator>(p => p.GetRequiredService<SearchOrchestrator>());

        // ---- UI services -----------------------------------------------
        collection.AddSingleton<IToastService>(_ => new ToastService(Dispatcher));
        collection.AddSingleton<IDialogService, DialogService>();
        collection.AddSingleton<IClipboardService, ClipboardService>();
        collection.AddSingleton<IPreviewService, PreviewService>();
        collection.AddSingleton<IDuplicateFileFinder, DuplicateFileFinder>();
        collection.AddSingleton<INexusBackupService, NexusBackupService>();
        collection.AddSingleton<IUpdateService, UpdateService>();
        collection.AddSingleton<IImageSimilarityService, ImageSimilarityService>();
        collection.AddSingleton<IWebSearchSetupService, WebSearchSetupService>();
        collection.AddSingleton<INexusComponentManager>(provider =>
            new NexusComponentManager(
                provider.GetRequiredService<IHttpClientFactory>(),
                provider.GetRequiredService<ILogger<NexusComponentManager>>(),
                Path.Combine(AppContext.BaseDirectory, "Assets", "components.json")));
        collection.AddSingleton<IModelRuntimeGateway>(provider => ReleaseFeatures.Intelligence
            ? new IntelligenceRuntimeGateway(
                provider.GetRequiredService<IOllamaRuntime>(),
                provider.GetRequiredService<ITextEmbeddingService>(),
                provider.GetRequiredService<IVisualEmbeddingService>(),
                provider.GetRequiredService<ISpeechTranscriptionService>(),
                provider.GetRequiredService<IQueryInterpreter>(),
                provider.GetRequiredService<ILogger<IntelligenceRuntimeGateway>>())
            : UnavailableModelRuntimeGateway.Instance);
        collection.AddSingleton<IIntelligenceModelManager>(provider =>
            new IntelligenceModelManager(
                provider.GetRequiredService<ISettingsService>(),
                provider.GetRequiredService<IHttpClientFactory>(),
                provider.GetRequiredService<IModelRuntimeGateway>(),
                Path.Combine(AppContext.BaseDirectory, "Assets", "models.json")));
        collection.AddSingleton<ResultActionService>();

        // ---- View models -----------------------------------------------
        collection.AddSingleton<ShellViewModel>();
        collection.AddSingleton<SearchViewModel>();
        collection.AddSingleton<DiscoverViewModel>();
        collection.AddSingleton<ProjectsViewModel>();
        collection.AddSingleton<SourcesViewModel>();
        collection.AddSingleton<DiagnosticsViewModel>();
        collection.AddSingleton<IntelligenceViewModel>();
        collection.AddSingleton<DuplicatesViewModel>();
        collection.AddSingleton<IndexViewModel>();
        collection.AddSingleton<ActivityViewModel>();
        collection.AddSingleton<SavedViewModel>();
        collection.AddSingleton<ResourcesViewModel>();
        collection.AddSingleton<SettingsViewModel>();
        collection.AddSingleton<OnboardingViewModel>();

        // ---- Windows ---------------------------------------------------
        collection.AddSingleton<MainWindow>();
        collection.AddTransient<OnboardingWindow>();
        collection.AddSingleton<QuickSearchWindow>();

        return collection.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = false,
            ValidateScopes = false,
        });
    }

    private void SetUpTray(ISettingsService settings)
    {
        if (!settings.Current.General.ShowTrayIcon)
        {
            return;
        }

        _tray = Services.GetRequiredService<ILogger<TrayIconService>>() is { } logger
            ? new TrayIconService(
                logger,
                Services.GetRequiredService<IIndexingService>(),
                onOpen: () => Dispatcher.Invoke(ShowMainWindow),
                onQuickSearch: () => Dispatcher.Invoke(ToggleQuickSearch),
                onSettings: () => Dispatcher.Invoke(ShowSettings),
                onExit: () => Dispatcher.Invoke(() => ExitApplication()))
            : null;

        _tray?.Show();
    }

    private void SetUpHotkey(ISettingsService settings)
    {
        if (!ReleaseFeatures.QuickSearch || !settings.Current.General.EnableGlobalHotkey)
        {
            return;
        }

        _hotkey = new GlobalHotkeyService(Services.GetRequiredService<ILogger<GlobalHotkeyService>>());
        var registered = _hotkey.Register(settings.Current.General.GlobalHotkey, ToggleQuickSearch);

        if (!registered)
        {
            Services.GetRequiredService<IToastService>().Show(
                ToastKind.Warning,
                "Global shortcut unavailable",
                $"{settings.Current.General.GlobalHotkey} is already in use by another application. " +
                "Choose a different combination in Settings.");
        }
    }

    private void ToggleQuickSearch()
    {
        if (!ReleaseFeatures.QuickSearch)
        {
            ShowMainWindow();
            return;
        }

        var window = Services.GetRequiredService<QuickSearchWindow>();
        Dispatcher.Invoke(window.Toggle);
    }

    private void ShowMainWindow()
    {
        if (MainWindow is MainWindow window)
        {
            window.RestoreAndFocus();
        }
    }

    private void ShowSettings()
    {
        ShowMainWindow();
        Services.GetRequiredService<ShellViewModel>().Navigate(Workspace.Settings);
    }

    private void HandleActivation(MainWindow window, ShellViewModel shell, string[] args, bool restore)
    {
        var command = StartupCommand.Parse(args);
        if (command.Kind == StartupCommandKind.Activate || command.Path is not { Length: > 0 } path)
        {
            if (restore)
            {
                window.RestoreAndFocus();
            }

            return;
        }

        window.RestoreAndFocus();
        shell.Navigate(Workspace.Search);
        var query = command.Kind == StartupCommandKind.SearchPath
            ? $"in:\"{EscapeQueryPath(path)}\""
            : $"path:\"{EscapeQueryPath(path)}\"";

        _ = shell.Search.RunQueryAsync(query, Nexus.Core.Model.SearchMode.All);
    }

    private static string EscapeQueryPath(string path) =>
        path.Replace("\"", string.Empty, StringComparison.Ordinal);

    /// <summary>Tears down services and exits. The single place that ends the process.</summary>
    public void ExitApplication() => _ = ExitApplicationAsync();

    /// <summary>Tears down services asynchronously and exits. The single place that ends the process.</summary>
    public Task ExitApplicationAsync(int exitCode = 0)
    {
        _exitTask ??= ExitApplicationCoreAsync(exitCode);
        return _exitTask;
    }

    /// <summary>Disposes a DI root using the async path required by async-only services.</summary>
    public static async ValueTask DisposeServiceProviderAsync(ServiceProvider services)
    {
        if (services is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
            return;
        }

        services.Dispose();
    }

    private async Task ExitApplicationCoreAsync(int exitCode)
    {
        _logger?.LogInformation("NEXUS shutting down.");

        try
        {
            _hotkey?.Dispose();
            _hotkey = null;
            _tray?.Dispose();
            _tray = null;

            var services = _services;
            _services = null;

            if (services is not null)
            {
                services.GetService<IActivityLog>()?.Record(
                    ActivityCategory.Application, ActivitySeverity.Info, "NEXUS closed");

                // Give indexing a bounded window to stop cleanly; an abandoned crawl is
                // safe because the next launch reconciles.
                if (services.GetService<IIndexingService>() is { } indexing)
                {
                    await indexing.StopAsync().WaitAsync(TimeSpan.FromSeconds(4));
                }

                await DisposeServiceProviderAsync(services);
            }
        }
        catch (TimeoutException ex)
        {
            _logger?.LogWarning(ex, "A component timed out while shutting down.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "A component did not shut down cleanly.");
        }
        finally
        {
            _fileLogger?.Dispose();
            _fileLogger = null;
            _singleInstance?.Dispose();
            _singleInstance = null;
            await ShutdownOnDispatcherAsync(exitCode);
        }
    }

    private async Task ShutdownOnDispatcherAsync(int exitCode)
    {
        if (Dispatcher.CheckAccess())
        {
            Shutdown(exitCode);
            return;
        }

        await Dispatcher.InvokeAsync(() => Shutdown(exitCode));
    }

    /// <inheritdoc />
    protected override void OnExit(ExitEventArgs e)
    {
        _fileLogger?.Dispose();
        _fileLogger = null;
        base.OnExit(e);
    }

    // ---- Global failure handling ---------------------------------------

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "Unhandled UI exception.");

        // A failure in one interaction must not take down a search tool that may be
        // mid-index. The error is logged, surfaced plainly, and the app keeps running.
        _services?.GetService<IToastService>()?.Show(
            ToastKind.Error,
            "Something went wrong",
            "The action could not be completed. Details were written to the diagnostics log.");

        e.Handled = true;
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _logger?.LogCritical(ex, "Unhandled application exception. Terminating: {Terminating}", e.IsTerminating);
        }

        _fileLogger?.Dispose();
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "Unobserved background task exception.");
        e.SetObserved();
    }
}

/// <summary>Product identity shown in the About panel and written to the log.</summary>
public static class AppInfo
{
    /// <summary>Product name.</summary>
    public const string Name = "NEXUS";

    /// <summary>One-line description used on the About panel and in onboarding.</summary>
    public const string Tagline = "Universal Search Engine";

    /// <summary>Semantic version, taken from the assembly so it cannot drift from the build.</summary>
    public static string Version =>
        System.Reflection.Assembly.GetExecutingAssembly()
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion.Split('+')[0]
        ?? "1.0.0";
}
