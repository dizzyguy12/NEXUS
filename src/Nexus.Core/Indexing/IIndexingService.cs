namespace Nexus.Core.Indexing;

/// <summary>Why the indexer is doing work, used for progress text and activity entries.</summary>
public enum IndexTrigger
{
    /// <summary>The user asked for it, or the application started with an empty index.</summary>
    Manual = 0,

    /// <summary>Startup catch-up of changes missed while NEXUS was closed.</summary>
    Startup,

    /// <summary>A filesystem change notification.</summary>
    FileSystemEvent,

    /// <summary>The periodic sweep that repairs missed notifications.</summary>
    Reconciliation,

    /// <summary>A settings change altered the indexed scope.</summary>
    SettingsChange,
}

/// <summary>Backend currently used to track changes for one indexed root.</summary>
public enum ChangeTrackingBackend
{
    /// <summary>The backend has not been evaluated yet.</summary>
    Unknown = 0,

    /// <summary>NTFS USN Change Journal replay is available and healthy.</summary>
    UsnJournal,

    /// <summary>FileSystemWatcher plus scheduled reconciliation is being used.</summary>
    WatcherAndReconciliation,
}

/// <summary>Measured change-tracking status for an indexed root.</summary>
public sealed record IndexingBackendStatus(
    string LocationPath,
    string FileSystem,
    ChangeTrackingBackend Backend,
    string JournalStatus,
    ulong? JournalId,
    long? LastProcessedUsn,
    DateTimeOffset? UpdatedUtc);

/// <summary>
/// Owns the local index lifecycle. Everything it does runs off the UI thread, reports
/// progress, honours pause and cancellation, and survives individual file failures.
/// </summary>
public interface IIndexingService
{
    /// <summary>Current progress snapshot.</summary>
    IndexProgress Progress { get; }

    /// <summary>Raised whenever <see cref="Progress"/> changes.</summary>
    event EventHandler<IndexProgress>? ProgressChanged;

    /// <summary>
    /// Raised after a scan pass completes and the index content has changed, so open
    /// result lists can refresh.
    /// </summary>
    event EventHandler? IndexChanged;

    /// <summary>Starts background indexing and change monitoring.</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops monitoring and waits briefly for in-flight work to settle.</summary>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>Queues a full scan of every enabled location.</summary>
    Task ScanAllAsync(IndexTrigger trigger, CancellationToken cancellationToken = default);

    /// <summary>Queues a full scan of one location.</summary>
    Task ScanLocationAsync(string path, IndexTrigger trigger, CancellationToken cancellationToken = default);

    /// <summary>Adds a location, persists it and scans it.</summary>
    Task AddLocationAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Removes a location and everything indexed beneath it.</summary>
    Task RemoveLocationAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Suspends crawling. Filesystem changes continue to be recorded for later.</summary>
    void Pause();

    /// <summary>Resumes crawling.</summary>
    void Resume();

    /// <summary>True while indexing is suspended.</summary>
    bool IsPaused { get; }

    /// <summary>Clears the index and rebuilds it from scratch.</summary>
    Task RebuildAsync(CancellationToken cancellationToken = default);

    /// <summary>Compacts the database and optimizes the full-text index.</summary>
    Task OptimizeAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns live change-tracking backend status for diagnostics.</summary>
    Task<IReadOnlyList<IndexingBackendStatus>> GetChangeTrackingStatusAsync(
        CancellationToken cancellationToken = default);
}
