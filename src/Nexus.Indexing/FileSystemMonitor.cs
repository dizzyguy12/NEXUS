namespace Nexus.Indexing;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

/// <summary>The kind of filesystem change observed.</summary>
public enum FileChangeKind
{
    /// <summary>Created or modified.</summary>
    Upsert = 0,

    /// <summary>Removed.</summary>
    Delete,

    /// <summary>Renamed or moved; <see cref="FileChange.OldPath"/> holds the previous location.</summary>
    Rename,
}

/// <summary>A coalesced filesystem change ready to be applied to the index.</summary>
/// <param name="Path">Current path.</param>
/// <param name="Kind">What happened.</param>
/// <param name="OldPath">Previous path for renames.</param>
/// <param name="LocationPath">The indexed root this change belongs to.</param>
public sealed record FileChange(string Path, FileChangeKind Kind, string? OldPath, string LocationPath);

/// <summary>
/// Watches indexed roots and emits debounced, coalesced changes.
///
/// Filesystem notifications are unreliable by design: the buffer can overflow, a volume
/// can disappear, and events are missed while the application is closed. This class
/// reports overflow explicitly through <see cref="WatcherOverflowed"/> so the indexing
/// service can fall back to a reconciliation sweep instead of trusting the stream.
/// </summary>
public sealed class FileSystemMonitor : IDisposable
{
    private readonly ILogger<FileSystemMonitor> _logger;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, FileChange> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private readonly Timer _debounce;
    private ExclusionMatcher _exclusions = ExclusionMatcher.Empty;
    private bool _disposed;

    /// <summary>How long changes are collected before being emitted as a batch.</summary>
    public TimeSpan DebounceInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Creates a monitor.</summary>
    public FileSystemMonitor(ILogger<FileSystemMonitor> logger)
    {
        _logger = logger;
        _debounce = new Timer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Raised with a coalesced batch of changes.</summary>
    public event Action<IReadOnlyList<FileChange>>? ChangesDetected;

    /// <summary>
    /// Raised when notifications were lost, or a watched root became unavailable. The
    /// only correct response is a full reconciliation of that root.
    /// </summary>
    public event Action<string>? WatcherOverflowed;

    /// <summary>Replaces the watched set. Roots that cannot be watched are reported and skipped.</summary>
    public void Watch(IReadOnlyList<string> roots, ExclusionMatcher exclusions)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(exclusions);

        lock (_sync)
        {
            StopAllWatchers();
            _exclusions = exclusions;

            foreach (var root in roots)
            {
                TryWatch(root);
            }
        }
    }

    private void TryWatch(string root)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                _logger.LogInformation("Not watching {Root}: the location is currently unavailable.", root);
                return;
            }

            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                // 64 KB is the largest buffer Windows will honour. It reduces, but cannot
                // eliminate, overflow — which is why reconciliation exists.
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName
                    | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite
                    | NotifyFilters.Size,
            };

            watcher.Created += (_, e) => Enqueue(e.FullPath, FileChangeKind.Upsert, null, root);
            watcher.Changed += (_, e) => Enqueue(e.FullPath, FileChangeKind.Upsert, null, root);
            watcher.Deleted += (_, e) => Enqueue(e.FullPath, FileChangeKind.Delete, null, root);
            watcher.Renamed += (_, e) => Enqueue(e.FullPath, FileChangeKind.Rename, e.OldFullPath, root);
            watcher.Error += (_, e) => OnWatcherError(root, e.GetException());

            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
            _logger.LogDebug("Watching {Root} for changes.", root);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            _logger.LogWarning(ex, "Could not watch {Root}; it will be reconciled on a schedule instead.", root);
        }
    }

    private void OnWatcherError(string root, Exception exception)
    {
        // InternalBufferOverflowException means events were dropped. A disposed or
        // disconnected volume surfaces here too. Either way the index may now be stale.
        _logger.LogWarning(exception, "Change notifications for {Root} were interrupted; scheduling reconciliation.", root);
        WatcherOverflowed?.Invoke(root);
    }

    private void Enqueue(string path, FileChangeKind kind, string? oldPath, string root)
    {
        if (_disposed || string.IsNullOrEmpty(path))
        {
            return;
        }

        if (_exclusions.IsExcluded(path, root))
        {
            return;
        }

        // Last write wins per path: an editor that touches a file ten times in a second
        // produces one unit of work.
        _pending[path] = new FileChange(path, kind, oldPath, root);
        _debounce.Change(DebounceInterval, Timeout.InfiniteTimeSpan);
    }

    private void Flush()
    {
        if (_disposed || _pending.IsEmpty)
        {
            return;
        }

        var batch = new List<FileChange>(_pending.Count);
        foreach (var key in _pending.Keys)
        {
            if (_pending.TryRemove(key, out var change))
            {
                batch.Add(change);
            }
        }

        if (batch.Count > 0)
        {
            ChangesDetected?.Invoke(batch);
        }
    }

    private void StopAllWatchers()
    {
        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _logger.LogDebug(ex, "A watcher failed to shut down cleanly.");
            }
        }

        _watchers.Clear();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_sync)
        {
            StopAllWatchers();
        }

        _debounce.Dispose();
    }
}
