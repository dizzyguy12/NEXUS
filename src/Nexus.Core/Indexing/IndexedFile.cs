namespace Nexus.Core.Indexing;

using Nexus.Core.Model;

/// <summary>Lifecycle state of a single indexed entry.</summary>
public enum IndexEntryState
{
    /// <summary>Metadata is recorded; content extraction has not been attempted.</summary>
    MetadataOnly = 0,

    /// <summary>Metadata and extracted content are both current.</summary>
    ContentIndexed,

    /// <summary>Content extraction was attempted and failed; the entry is still searchable by name.</summary>
    ContentFailed,

    /// <summary>The file changed and needs re-processing.</summary>
    Stale,
}

/// <summary>
/// One row of the local index. This is the storage-facing shape; the local provider
/// projects it onto <see cref="SearchResult"/> before anything else sees it.
/// </summary>
public sealed class IndexedFile
{
    /// <summary>Row identifier assigned by the database.</summary>
    public long Id { get; set; }

    /// <summary>Identifier of the indexed location this entry belongs to.</summary>
    public long LocationId { get; set; }

    /// <summary>Absolute path.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Directory containing the entry.</summary>
    public string Directory { get; set; } = string.Empty;

    /// <summary>File or folder name including extension.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Name with the extension removed; ranked more heavily than the full name.</summary>
    public string NameWithoutExtension { get; set; } = string.Empty;

    /// <summary>Lower-cased extension with no leading dot. Empty for folders.</summary>
    public string Extension { get; set; } = string.Empty;

    /// <summary>Normalized category.</summary>
    public ResultKind Kind { get; set; } = ResultKind.File;

    /// <summary>True when the entry is a directory.</summary>
    public bool IsDirectory { get; set; }

    /// <summary>Size in bytes. Zero for folders.</summary>
    public long SizeBytes { get; set; }

    /// <summary>Creation time in UTC.</summary>
    public DateTimeOffset CreatedUtc { get; set; }

    /// <summary>Last write time in UTC.</summary>
    public DateTimeOffset ModifiedUtc { get; set; }

    /// <summary>When NEXUS last processed this entry.</summary>
    public DateTimeOffset IndexedUtc { get; set; }

    /// <summary>Associated project row, when the entry lives inside a detected project.</summary>
    public long? ProjectId { get; set; }

    /// <summary>Content extraction state.</summary>
    public IndexEntryState State { get; set; } = IndexEntryState.MetadataOnly;

    /// <summary>
    /// Cheap change fingerprint: size and last-write ticks. Comparing this avoids
    /// re-extracting content for files that were merely touched.
    /// </summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>Stable platform file identity, when the backing filesystem exposes one.</summary>
    public string? FileIdentity { get; set; }

    /// <summary>Volume serial paired with <see cref="FileIdentity"/>, when known.</summary>
    public string? VolumeSerial { get; set; }

    /// <summary>Extracted searchable text. Never persisted in full for large files.</summary>
    public string? Content { get; set; }

    /// <summary>Builds the standard fingerprint for a size/timestamp pair.</summary>
    public static string BuildFingerprint(long sizeBytes, DateTimeOffset modifiedUtc) =>
        sizeBytes.ToString("x", System.Globalization.CultureInfo.InvariantCulture)
        + ":"
        + modifiedUtc.UtcTicks.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>A folder the user asked NEXUS to index.</summary>
public sealed class IndexedLocation
{
    /// <summary>Row identifier.</summary>
    public long Id { get; set; }

    /// <summary>Absolute root path.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Label shown in the Index screen; defaults to the folder name.</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>False when the user paused this location; it is retained but not crawled.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>Whether file contents are extracted for this location.</summary>
    public bool IndexContent { get; set; } = true;

    /// <summary>When the last full crawl of this location completed.</summary>
    public DateTimeOffset? LastScanUtc { get; set; }

    /// <summary>Number of entries currently held for this location.</summary>
    public long ItemCount { get; set; }

    /// <summary>
    /// True when the volume backing this path is currently reachable. A disconnected
    /// drive is not an error and its entries are retained, just marked unavailable.
    /// </summary>
    public bool IsAvailable { get; set; } = true;
}

/// <summary>Live progress of the indexing service, polled by the UI.</summary>
public sealed record IndexProgress
{
    /// <summary>True when a crawl is currently running.</summary>
    public bool IsRunning { get; init; }

    /// <summary>True when the user paused indexing.</summary>
    public bool IsPaused { get; init; }

    /// <summary>Location currently being processed.</summary>
    public string? CurrentLocation { get; init; }

    /// <summary>File currently being processed, for the detailed progress line.</summary>
    public string? CurrentFile { get; init; }

    /// <summary>Entries processed during the current pass.</summary>
    public long Processed { get; init; }

    /// <summary>Entries discovered but not yet processed, when known.</summary>
    public long Pending { get; init; }

    /// <summary>Total entries currently in the index.</summary>
    public long TotalIndexed { get; init; }

    /// <summary>When the last pass completed.</summary>
    public DateTimeOffset? LastSyncUtc { get; init; }

    /// <summary>Short status phrase such as "Scanning Downloads".</summary>
    public string StatusText { get; init; } = "Idle";
}
