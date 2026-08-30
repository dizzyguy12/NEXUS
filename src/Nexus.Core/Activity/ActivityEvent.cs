namespace Nexus.Core.Activity;

/// <summary>Severity of a recorded application event.</summary>
public enum ActivitySeverity
{
    /// <summary>Routine progress.</summary>
    Info = 0,

    /// <summary>Something completed successfully and is worth confirming.</summary>
    Success,

    /// <summary>Degraded but recoverable.</summary>
    Warning,

    /// <summary>A real failure the user may need to act on.</summary>
    Error,
}

/// <summary>Broad area an event came from, used for filtering the Activity screen.</summary>
public enum ActivityCategory
{
    /// <summary>Application lifecycle.</summary>
    Application = 0,

    /// <summary>Indexing and the local database.</summary>
    Index,

    /// <summary>Search providers.</summary>
    Provider,

    /// <summary>Search execution.</summary>
    Search,

    /// <summary>Settings and configuration.</summary>
    Settings,

    /// <summary>Storage maintenance.</summary>
    Storage,
}

/// <summary>
/// A real thing that happened, persisted so the Activity screen has genuine history
/// across restarts. Nothing writes here speculatively: every row corresponds to an
/// operation that actually occurred.
/// </summary>
public sealed class ActivityEvent
{
    /// <summary>Row identifier.</summary>
    public long Id { get; set; }

    /// <summary>When the event occurred.</summary>
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Originating area.</summary>
    public ActivityCategory Category { get; set; } = ActivityCategory.Application;

    /// <summary>Severity.</summary>
    public ActivitySeverity Severity { get; set; } = ActivitySeverity.Info;

    /// <summary>One-line description written for a person, not for a log parser.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Optional secondary line with counts, paths or durations.</summary>
    public string? Detail { get; set; }
}

/// <summary>Records real application events for the Activity screen.</summary>
public interface IActivityLog
{
    /// <summary>Appends an event. Never throws; a failing activity log must not break a feature.</summary>
    void Record(ActivityCategory category, ActivitySeverity severity, string message, string? detail = null);

    /// <summary>Returns the most recent events, newest first.</summary>
    Task<IReadOnlyList<ActivityEvent>> GetRecentAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Removes all recorded events.</summary>
    Task ClearAsync(CancellationToken cancellationToken = default);

    /// <summary>Raised when a new event is recorded, so open screens can update live.</summary>
    event EventHandler<ActivityEvent>? EventRecorded;
}
