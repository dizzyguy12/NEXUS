namespace Nexus.Indexing;

using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Nexus.Core.Activity;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Core.Settings;
using Nexus.Storage;

/// <summary>
/// Drives all indexing work. A single background worker consumes a queue of jobs, which
/// keeps disk pressure predictable and means pause, cancellation and progress reporting
/// have exactly one place to be enforced.
/// </summary>
public sealed class IndexingService : IIndexingService, IAsyncDisposable
{
    private readonly IIndexStore _store;
    private readonly FileCrawler _crawler;
    private readonly FileSystemMonitor _monitor;
    private readonly UsnChangeJournal _journal;
    private readonly ISettingsService _settings;
    private readonly IActivityLog _activity;
    private readonly ILogger<IndexingService> _logger;

    private readonly Channel<IndexJob> _jobs = Channel.CreateUnbounded<IndexJob>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly CancellationTokenSource _shutdown = new();
    private readonly ManualResetEventSlim _resumeSignal = new(initialState: true);
    private readonly object _progressLock = new();

    private Task? _worker;
    private Timer? _reconcileTimer;
    private IndexProgress _progress = new();
    private bool _disposed;

    /// <summary>Creates the service.</summary>
    public IndexingService(
        IIndexStore store,
        FileCrawler crawler,
        FileSystemMonitor monitor,
        UsnChangeJournal journal,
        ISettingsService settings,
        IActivityLog activity,
        ILogger<IndexingService> logger)
    {
        _store = store;
        _crawler = crawler;
        _monitor = monitor;
        _journal = journal;
        _settings = settings;
        _activity = activity;
        _logger = logger;

        _monitor.ChangesDetected += OnChangesDetected;
        _monitor.WatcherOverflowed += OnWatcherOverflowed;
        _settings.Changed += OnSettingsChanged;
    }

    /// <inheritdoc />
    public IndexProgress Progress
    {
        get
        {
            lock (_progressLock)
            {
                return _progress;
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler<IndexProgress>? ProgressChanged;

    /// <inheritdoc />
    public event EventHandler? IndexChanged;

    /// <inheritdoc />
    public bool IsPaused { get; private set; }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _store.InitializeAsync(cancellationToken);
        await SynchronizeLocationsAsync(cancellationToken);

        _worker ??= Task.Run(() => WorkerLoopAsync(_shutdown.Token), CancellationToken.None);

        await RestartMonitoringAsync(cancellationToken);
        ScheduleReconciliation();

        var stats = await _store.GetStatisticsAsync(cancellationToken);
        UpdateProgress(p => p with { TotalIndexed = stats.TotalItems, LastSyncUtc = stats.LastScanUtc });

        // On launch, prefer NTFS USN replay so an indexed drive does not need to be
        // crawled end-to-end every time. Unsupported filesystems keep the existing safe
        // watcher + reconciliation path.
        await QueueStartupCatchUpAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _reconcileTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _monitor.Dispose();
        _jobs.Writer.TryComplete();

        if (_worker is not null)
        {
            try
            {
                await _worker.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // A crawl mid-flight is safe to abandon: the next launch reconciles.
                _logger.LogDebug("Indexing worker did not finish within the shutdown budget.");
            }
        }
    }

    /// <inheritdoc />
    public Task ScanAllAsync(IndexTrigger trigger, CancellationToken cancellationToken = default)
    {
        _jobs.Writer.TryWrite(IndexJob.ScanAll(trigger));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ScanLocationAsync(string path, IndexTrigger trigger, CancellationToken cancellationToken = default)
    {
        _jobs.Writer.TryWrite(IndexJob.ScanLocation(path, trigger));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task AddLocationAsync(string path, CancellationToken cancellationToken = default)
    {
        var full = Path.GetFullPath(path);
        await _settings.UpdateAsync(s =>
        {
            if (!s.Index.Locations.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                s.Index.Locations.Add(full);
            }

            s.Index.PausedLocations.RemoveAll(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
        }, cancellationToken);

        await SynchronizeLocationsAsync(cancellationToken);
        await RestartMonitoringAsync(cancellationToken);
        _activity.Record(ActivityCategory.Index, ActivitySeverity.Info, $"Added index location {full}");
        await ScanLocationAsync(full, IndexTrigger.Manual, cancellationToken);
    }

    /// <inheritdoc />
    public async Task RemoveLocationAsync(string path, CancellationToken cancellationToken = default)
    {
        var full = Path.GetFullPath(path);

        await _settings.UpdateAsync(s =>
        {
            s.Index.Locations.RemoveAll(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
            s.Index.PausedLocations.RemoveAll(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
        }, cancellationToken);

        var locations = await _store.GetLocationsAsync(cancellationToken);
        var match = locations.FirstOrDefault(l => string.Equals(l.Path, full, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            await _store.RemoveLocationAsync(match.Id, cancellationToken);
            _activity.Record(ActivityCategory.Index, ActivitySeverity.Info,
                $"Removed index location {full}", $"{match.ItemCount:N0} entries discarded");
        }

        await RestartMonitoringAsync(cancellationToken);
        await PublishStatisticsAsync(cancellationToken);
        IndexChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public void Pause()
    {
        if (IsPaused)
        {
            return;
        }

        IsPaused = true;
        _resumeSignal.Reset();
        UpdateProgress(p => p with { IsPaused = true, StatusText = "Paused" });
        _activity.Record(ActivityCategory.Index, ActivitySeverity.Info, "Indexing paused");
    }

    /// <inheritdoc />
    public void Resume()
    {
        if (!IsPaused)
        {
            return;
        }

        IsPaused = false;
        _resumeSignal.Set();
        UpdateProgress(p => p with { IsPaused = false, StatusText = "Resuming" });
        _activity.Record(ActivityCategory.Index, ActivitySeverity.Info, "Indexing resumed");
    }

    /// <inheritdoc />
    public async Task RebuildAsync(CancellationToken cancellationToken = default)
    {
        _activity.Record(ActivityCategory.Index, ActivitySeverity.Warning, "Index rebuild started");
        await _store.ClearIndexAsync(cancellationToken);
        await PublishStatisticsAsync(cancellationToken);
        IndexChanged?.Invoke(this, EventArgs.Empty);
        await ScanAllAsync(IndexTrigger.Manual, cancellationToken);
    }

    /// <inheritdoc />
    public async Task OptimizeAsync(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        await _store.OptimizeAsync(cancellationToken);
        stopwatch.Stop();

        var stats = await _store.GetStatisticsAsync(cancellationToken);
        _activity.Record(ActivityCategory.Storage, ActivitySeverity.Success,
            "Index optimization completed",
            $"{stopwatch.ElapsedMilliseconds:N0} ms · database now {FormatBytes(stats.DatabaseBytes)}");

        await PublishStatisticsAsync(cancellationToken);
    }

    // ---- Worker ----------------------------------------------------------

    private async Task WorkerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var job in _jobs.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await ExecuteJobAsync(job, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // A failing job must not kill the worker; the next job still runs.
                    _logger.LogError(ex, "Indexing job {Job} failed.", job.Kind);
                    _activity.Record(ActivityCategory.Index, ActivitySeverity.Error,
                        "An indexing pass could not be completed", ex.Message);
                    UpdateProgress(p => p with { IsRunning = false, StatusText = "Idle" });
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task ExecuteJobAsync(IndexJob job, CancellationToken cancellationToken)
    {
        switch (job.Kind)
        {
            case IndexJobKind.ScanAll:
                await RunScanAsync(null, job.Trigger, cancellationToken);
                break;

            case IndexJobKind.ScanLocation:
                await RunScanAsync(job.Path, job.Trigger, cancellationToken);
                break;

            case IndexJobKind.ApplyChanges:
                await ApplyChangesAsync(job.Changes ?? [], cancellationToken);
                if (job.JournalState is not null)
                {
                    await _store.UpsertChangeJournalStateAsync(job.JournalState, cancellationToken);
                }

                break;
        }
    }

    private async Task RunScanAsync(string? onlyPath, IndexTrigger trigger, CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        var exclusions = new ExclusionMatcher(settings.Index.Exclusions);
        var locations = (await _store.GetLocationsAsync(cancellationToken))
            .Where(l => l.IsEnabled)
            .Where(l => onlyPath is null || string.Equals(l.Path, onlyPath, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (locations.Count == 0)
        {
            UpdateProgress(p => p with { IsRunning = false, StatusText = "Idle" });
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        long totalWritten = 0, totalRemoved = 0, totalFailures = 0;
        var liveProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _crawler.Advanced += OnCrawlAdvanced;
        try
        {
            foreach (var location in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!Directory.Exists(location.Path))
                {
                    // A disconnected drive is not an error and its entries are retained:
                    // they become searchable again the moment the volume returns.
                    _logger.LogInformation("Skipping unavailable location {Path}.", location.Path);
                    _activity.Record(ActivityCategory.Index, ActivitySeverity.Warning,
                        $"Location unavailable: {location.DisplayName}",
                        "Indexed entries were kept and will be verified when it reconnects.");
                    continue;
                }

                UpdateProgress(p => p with
                {
                    IsRunning = true,
                    CurrentLocation = location.DisplayName,
                    StatusText = $"Scanning {location.DisplayName}",
                });

                var scanStarted = DateTimeOffset.UtcNow;
                var summary = await _crawler.CrawlAsync(
                    location, settings.Index, exclusions, scanStarted, WaitWhilePausedAsync, cancellationToken);

                var removed = await _store.SweepStaleAsync(location.Id, scanStarted, cancellationToken);
                await _store.SetLocationScannedAsync(location.Id, DateTimeOffset.UtcNow, cancellationToken);
                await _journal.MarkCleanAsync(location.Path, "USN Journal healthy after reconciliation scan.", cancellationToken);

                liveProjects.UnionWith(_crawler.LiveProjectPaths);
                totalWritten += summary.Written;
                totalRemoved += removed;
                totalFailures += summary.Failures;
            }
        }
        finally
        {
            _crawler.Advanced -= OnCrawlAdvanced;
        }

        await _store.RemoveMissingProjectsAsync(liveProjects, cancellationToken);
        await _store.RefreshProjectFileCountsAsync(cancellationToken);
        stopwatch.Stop();

        UpdateProgress(p => p with
        {
            IsRunning = false,
            CurrentLocation = null,
            CurrentFile = null,
            Pending = 0,
            StatusText = "Idle",
            LastSyncUtc = DateTimeOffset.UtcNow,
        });

        await PublishStatisticsAsync(cancellationToken);

        if (totalWritten > 0 || totalRemoved > 0)
        {
            IndexChanged?.Invoke(this, EventArgs.Empty);

            var detail = $"{stopwatch.Elapsed.TotalSeconds:0.#}s"
                + (totalRemoved > 0 ? $" · {totalRemoved:N0} stale entries removed" : string.Empty)
                + (totalFailures > 0 ? $" · {totalFailures:N0} unreadable locations skipped" : string.Empty);

            _activity.Record(ActivityCategory.Index, ActivitySeverity.Success,
                totalWritten > 0
                    ? $"Indexed {totalWritten:N0} new or updated {(totalWritten == 1 ? "item" : "items")}"
                    : $"Removed {totalRemoved:N0} stale {(totalRemoved == 1 ? "entry" : "entries")}",
                detail);
        }
        else if (trigger is IndexTrigger.Manual)
        {
            _activity.Record(ActivityCategory.Index, ActivitySeverity.Info,
                "Index is already up to date", $"Checked in {stopwatch.Elapsed.TotalSeconds:0.#}s");
        }
    }

    private void OnCrawlAdvanced(string directory, long processed) =>
        UpdateProgress(p => p with { CurrentFile = directory, Processed = processed });

    /// <summary>Applies a coalesced batch of filesystem changes to the index.</summary>
    private async Task ApplyChangesAsync(IReadOnlyList<FileChange> changes, CancellationToken cancellationToken)
    {
        if (changes.Count == 0)
        {
            return;
        }

        var settings = _settings.Current;
        var exclusions = new ExclusionMatcher(settings.Index.Exclusions);
        var locations = await _store.GetLocationsAsync(cancellationToken);

        var deletions = new List<string>();
        var rescanRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touched = 0;

        foreach (var change in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (change.Kind == FileChangeKind.Rename && change.OldPath is { } oldPath)
            {
                // A rename can move an entire subtree; removing the old prefix and
                // re-scanning the new parent is correct for both files and folders.
                await _store.DeleteSubtreeAsync(oldPath, cancellationToken);
                deletions.Add(oldPath);
            }

            if (change.Kind == FileChangeKind.Delete)
            {
                await _store.DeleteSubtreeAsync(change.Path, cancellationToken);
                deletions.Add(change.Path);
                touched++;
                continue;
            }

            if (exclusions.IsExcluded(change.Path, change.LocationPath))
            {
                continue;
            }

            var parent = Path.GetDirectoryName(change.Path);

            if (parent is not null)
            {
                rescanRoots.Add(parent);
            }
        }

        // Re-index the affected directories only. A single-file save must not trigger a
        // full crawl of the user's drive.
        foreach (var root in rescanRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var location = locations.FirstOrDefault(l =>
                l.IsEnabled && root.StartsWith(l.Path, StringComparison.OrdinalIgnoreCase));

            if (location is null || !Directory.Exists(root))
            {
                continue;
            }

            var pseudoLocation = new IndexedLocation
            {
                Id = location.Id,
                Path = root,
                DisplayName = location.DisplayName,
                IsEnabled = true,
                IndexContent = location.IndexContent,
            };

            var scanStarted = DateTimeOffset.UtcNow;
            var summary = await _crawler.CrawlAsync(
                pseudoLocation, settings.Index, exclusions, scanStarted, WaitWhilePausedAsync, cancellationToken,
                exclusionRoot: location.Path);
            touched += (int)summary.Written;
        }

        if (touched > 0 || deletions.Count > 0)
        {
            await _store.RefreshProjectFileCountsAsync(cancellationToken);
            await PublishStatisticsAsync(cancellationToken);
            IndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // ---- Monitoring ------------------------------------------------------

    private void OnChangesDetected(IReadOnlyList<FileChange> changes) =>
        _jobs.Writer.TryWrite(IndexJob.ApplyChanges(changes));

    private void OnWatcherOverflowed(string root)
    {
        _activity.Record(ActivityCategory.Index, ActivitySeverity.Warning,
            "Change notifications were interrupted",
            $"Reconciling {root} to make sure nothing was missed.");
        _ = HandleWatcherOverflowAsync(root);
    }

    private async Task HandleWatcherOverflowAsync(string root)
    {
        try
        {
            var location = (await _store.GetLocationsAsync(_shutdown.Token))
                .FirstOrDefault(l => l.IsEnabled && string.Equals(l.Path, root, StringComparison.OrdinalIgnoreCase));
            if (location is null)
            {
                _jobs.Writer.TryWrite(IndexJob.ScanLocation(root, IndexTrigger.Reconciliation));
                return;
            }

            var catchUp = await _journal.CatchUpAsync(location, _shutdown.Token);
            if (!catchUp.NeedsReconciliation)
            {
                if (catchUp.Changes.Count == 0 && catchUp.NextState is not null)
                {
                    await _store.UpsertChangeJournalStateAsync(catchUp.NextState, _shutdown.Token);
                }
                else
                {
                    _jobs.Writer.TryWrite(IndexJob.ApplyChanges(catchUp.Changes, catchUp.NextState));
                }

                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "USN overflow catch-up failed; scheduling reconciliation.");
        }

        _jobs.Writer.TryWrite(IndexJob.ScanLocation(root, IndexTrigger.Reconciliation));
    }

    private async void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        try
        {
            if (!e.IndexScopeChanged)
            {
                return;
            }

            await SynchronizeLocationsAsync(_shutdown.Token);
            await RestartMonitoringAsync(_shutdown.Token);
            await ScanAllAsync(IndexTrigger.SettingsChange, _shutdown.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // This is an event handler: an escaping exception would tear down the process.
            _logger.LogError(ex, "Failed to apply an index scope change.");
        }
    }

    /// <summary>Reconciles the persisted location rows with what settings now say.</summary>
    private async Task SynchronizeLocationsAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        var existing = await _store.GetLocationsAsync(cancellationToken);
        var configured = settings.Index.Locations
            .Select(p => p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Where(p => p.Length > 0)
            .ToList();

        foreach (var path in configured)
        {
            var paused = settings.Index.PausedLocations.Contains(path, StringComparer.OrdinalIgnoreCase);
            var current = existing.FirstOrDefault(l => string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase));

            await _store.UpsertLocationAsync(new IndexedLocation
            {
                Id = current?.Id ?? 0,
                Path = path,
                DisplayName = current?.DisplayName is { Length: > 0 } name ? name : DeriveName(path),
                IsEnabled = !paused,
                IndexContent = settings.Index.IndexFileContent,
            }, cancellationToken);
        }

        // Drop rows for locations the user removed from settings.
        foreach (var stale in existing.Where(l => !configured.Contains(l.Path, StringComparer.OrdinalIgnoreCase)))
        {
            await _store.RemoveLocationAsync(stale.Id, cancellationToken);
        }
    }

    private async Task QueueStartupCatchUpAsync(CancellationToken cancellationToken)
    {
        var locations = (await _store.GetLocationsAsync(cancellationToken))
            .Where(l => l.IsEnabled && l.IsAvailable)
            .ToList();

        foreach (var location in locations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (location.LastScanUtc is null)
            {
                _activity.Record(ActivityCategory.Index, ActivitySeverity.Info,
                    $"Indexing {location.DisplayName} for the first time",
                    "A full scan is required before journal replay can be used.");
                _jobs.Writer.TryWrite(IndexJob.ScanLocation(location.Path, IndexTrigger.Startup));
                continue;
            }

            var catchUp = await _journal.CatchUpAsync(location, cancellationToken);
            if (catchUp.NeedsReconciliation)
            {
                _activity.Record(ActivityCategory.Index, ActivitySeverity.Info,
                    $"Reconciling {location.DisplayName}",
                    catchUp.Status);
                _jobs.Writer.TryWrite(IndexJob.ScanLocation(location.Path, IndexTrigger.Startup));
                continue;
            }

            if (catchUp.Changes.Count == 0)
            {
                if (catchUp.NextState is not null)
                {
                    await _store.UpsertChangeJournalStateAsync(catchUp.NextState, cancellationToken);
                }

                _activity.Record(ActivityCategory.Index, ActivitySeverity.Info,
                    $"{location.DisplayName} change journal is current",
                    catchUp.Status);
                continue;
            }

            _activity.Record(ActivityCategory.Index, ActivitySeverity.Info,
                $"Replaying {catchUp.Changes.Count:N0} journal changes for {location.DisplayName}",
                catchUp.Status);
            _jobs.Writer.TryWrite(IndexJob.ApplyChanges(catchUp.Changes, catchUp.NextState));
        }
    }

    private async Task RestartMonitoringAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        var roots = (await _store.GetLocationsAsync(cancellationToken))
            .Where(l => l.IsEnabled && l.IsAvailable)
            .Select(l => l.Path)
            .ToList();

        _monitor.Watch(roots, new ExclusionMatcher(settings.Index.Exclusions));
    }

    private void ScheduleReconciliation()
    {
        var minutes = Math.Max(5, _settings.Current.Index.ReconcileIntervalMinutes);
        var period = TimeSpan.FromMinutes(minutes);

        _reconcileTimer?.Dispose();
        _reconcileTimer = new Timer(
            _ =>
            {
                // Never trust the notification stream alone: a periodic sweep is what
                // repairs missed events, sleep/resume gaps and reconnected drives.
                _jobs.Writer.TryWrite(IndexJob.ScanAll(IndexTrigger.Reconciliation));
            },
            null,
            period,
            period);
    }

    private async Task WaitWhilePausedAsync(CancellationToken cancellationToken)
    {
        if (_resumeSignal.IsSet)
        {
            return;
        }

        UpdateProgress(p => p with { StatusText = "Paused", IsPaused = true });
        await Task.Run(() => _resumeSignal.Wait(cancellationToken), cancellationToken);
        UpdateProgress(p => p with { IsPaused = false });
    }

    private async Task PublishStatisticsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var stats = await _store.GetStatisticsAsync(cancellationToken);
            UpdateProgress(p => p with { TotalIndexed = stats.TotalItems, LastSyncUtc = stats.LastScanUtc });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not refresh index statistics.");
        }
    }

    private void UpdateProgress(Func<IndexProgress, IndexProgress> update)
    {
        IndexProgress snapshot;
        lock (_progressLock)
        {
            _progress = update(_progress);
            snapshot = _progress;
        }

        ProgressChanged?.Invoke(this, snapshot);
    }

    private static string DeriveName(string path)
    {
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return name.Length == 0 ? path : name;
    }

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) + " " + units[unit];
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        _monitor.ChangesDetected -= OnChangesDetected;
        _monitor.WatcherOverflowed -= OnWatcherOverflowed;

        await _shutdown.CancelAsync();
        _reconcileTimer?.Dispose();
        _resumeSignal.Set();

        if (_worker is not null)
        {
            try
            {
                await _worker.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                _logger.LogDebug("Indexing worker abandoned at shutdown.");
            }
        }

        _shutdown.Dispose();
        _resumeSignal.Dispose();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexingBackendStatus>> GetChangeTrackingStatusAsync(
        CancellationToken cancellationToken = default)
    {
        var locations = await _store.GetLocationsAsync(cancellationToken);
        return await _journal.GetStatusAsync(locations, cancellationToken);
    }
}

/// <summary>Kinds of queued indexing work.</summary>
internal enum IndexJobKind
{
    ScanAll,
    ScanLocation,
    ApplyChanges,
}

/// <summary>One unit of queued indexing work.</summary>
internal sealed record IndexJob(
    IndexJobKind Kind,
    IndexTrigger Trigger,
    string? Path = null,
    IReadOnlyList<FileChange>? Changes = null,
    ChangeJournalState? JournalState = null)
{
    public static IndexJob ScanAll(IndexTrigger trigger) => new(IndexJobKind.ScanAll, trigger);

    public static IndexJob ScanLocation(string path, IndexTrigger trigger) =>
        new(IndexJobKind.ScanLocation, trigger, path);

    public static IndexJob ApplyChanges(IReadOnlyList<FileChange> changes, ChangeJournalState? state = null) =>
        new(IndexJobKind.ApplyChanges, IndexTrigger.FileSystemEvent, null, changes, state);
}
