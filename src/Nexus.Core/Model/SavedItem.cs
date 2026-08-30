namespace Nexus.Core.Model;

using Nexus.Core.Query;

/// <summary>A result the user pinned so it survives across sessions.</summary>
public sealed class SavedResult
{
    /// <summary>Row identifier.</summary>
    public long Id { get; set; }

    /// <summary>Provider the result came from.</summary>
    public string SourceId { get; set; } = string.Empty;

    /// <summary>Filesystem path or URL. Also the natural key used to detect re-pins.</summary>
    public string Location { get; set; } = string.Empty;

    /// <summary>Title captured at the time of saving.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Secondary line captured at the time of saving.</summary>
    public string? Subtitle { get; set; }

    /// <summary>Normalized kind captured at the time of saving.</summary>
    public ResultKind Kind { get; set; } = ResultKind.Unknown;

    /// <summary>When the user saved it.</summary>
    public DateTimeOffset SavedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A query the user saved, including the filters that were active.</summary>
public sealed class SavedSearch
{
    /// <summary>Row identifier.</summary>
    public long Id { get; set; }

    /// <summary>User-supplied name, e.g. "Spider Animation Resources".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The raw query text, re-parsed on every run so operator behaviour stays current.</summary>
    public string QueryText { get; set; } = string.Empty;

    /// <summary>Mode that was active when the search was saved.</summary>
    public SearchMode Mode { get; set; } = SearchMode.All;

    /// <summary>Sort order that was active when the search was saved.</summary>
    public SearchSort Sort { get; set; } = SearchSort.Relevance;

    /// <summary>When it was saved.</summary>
    public DateTimeOffset SavedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When it was last re-run.</summary>
    public DateTimeOffset? LastRunUtc { get; set; }
}

/// <summary>One entry of local search history.</summary>
public sealed class SearchHistoryEntry
{
    /// <summary>Row identifier.</summary>
    public long Id { get; set; }

    /// <summary>Raw query text.</summary>
    public string QueryText { get; set; } = string.Empty;

    /// <summary>Mode the query ran in.</summary>
    public SearchMode Mode { get; set; } = SearchMode.All;

    /// <summary>When it last ran.</summary>
    public DateTimeOffset LastRunUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>How many times this exact query has been run.</summary>
    public int RunCount { get; set; } = 1;

    /// <summary>Number of results the last run produced.</summary>
    public int ResultCount { get; set; }
}
