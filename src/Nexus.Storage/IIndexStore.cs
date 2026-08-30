namespace Nexus.Storage;

using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Core.Projects;
using Nexus.Core.Query;

/// <summary>One index row that satisfied a query, with the scoring inputs storage can supply.</summary>
/// <param name="File">The matched entry.</param>
/// <param name="TextScore">
/// Normalized full-text score in [0,1] derived from BM25, or 0 for rows found by
/// metadata filters alone.
/// </param>
/// <param name="Snippet">Highlighted excerpt of matched content, when the match was in content.</param>
/// <param name="MatchLine">1-based line number of the content match, when known.</param>
/// <param name="ArchiveMatch">Name of the matching archive member, when the hit came from archive contents.</param>
/// <param name="OcrStatus">OCR status for the matched file, when OCR has processed it.</param>
/// <param name="OcrEngine">OCR engine that produced the text, when known.</param>
/// <param name="OcrConfidence">Mean OCR confidence, when known.</param>
public sealed record IndexMatch(
    IndexedFile File,
    double TextScore,
    string? Snippet = null,
    int? MatchLine = null,
    string? ArchiveMatch = null,
    OcrIndexStatus? OcrStatus = null,
    string? OcrEngine = null,
    double? OcrConfidence = null);

/// <summary>Aggregate counters shown on the Index screen. Every value is measured, not estimated.</summary>
public sealed record IndexStatistics
{
    /// <summary>Total indexed entries.</summary>
    public long TotalItems { get; init; }

    /// <summary>Entries that are files.</summary>
    public long Files { get; init; }

    /// <summary>Entries that are directories.</summary>
    public long Folders { get; init; }

    /// <summary>Entries classified as code.</summary>
    public long CodeFiles { get; init; }

    /// <summary>Entries whose text content is indexed.</summary>
    public long ContentIndexed { get; init; }

    /// <summary>Detected projects.</summary>
    public long Projects { get; init; }

    /// <summary>Archive member names indexed.</summary>
    public long ArchiveEntries { get; init; }

    /// <summary>Database and journal size in bytes.</summary>
    public long DatabaseBytes { get; init; }

    /// <summary>Combined byte size of everything indexed.</summary>
    public long IndexedContentBytes { get; init; }

    /// <summary>Most recent completed location scan.</summary>
    public DateTimeOffset? LastScanUtc { get; init; }

    /// <summary>Counts by result kind, for the Index screen breakdown.</summary>
    public IReadOnlyDictionary<ResultKind, long> ByKind { get; init; } =
        new Dictionary<ResultKind, long>();
}

/// <summary>One indexed row addressable by Windows file identity.</summary>
public sealed record IndexedIdentityEntry(
    string FileIdentity,
    string Path,
    bool IsDirectory,
    long LocationId);

/// <summary>Persisted NTFS USN journal resume state for one volume.</summary>
public sealed record ChangeJournalState(
    string VolumeSerial,
    string VolumeRoot,
    string FileSystem,
    ulong JournalId,
    long LastProcessedUsn,
    DateTimeOffset UpdatedUtc,
    string Status);

/// <summary>Persisted OCR state for one indexed file.</summary>
public enum OcrIndexStatus
{
    /// <summary>OCR has not been attempted.</summary>
    NotAttempted = 0,

    /// <summary>OCR completed and produced searchable text.</summary>
    Indexed,

    /// <summary>OCR completed but found no useful text.</summary>
    Empty,

    /// <summary>OCR could not read the file.</summary>
    Failed,

    /// <summary>The file was intentionally skipped by policy or resource limits.</summary>
    Skipped,
}

/// <summary>OCR state attached to one indexed file.</summary>
public sealed record OcrIndexEntry(
    long FileId,
    string SourcePath,
    string SourceFingerprint,
    OcrIndexStatus Status,
    string Engine,
    string Language,
    int PageCount,
    double? MeanConfidence,
    DateTimeOffset ProcessedUtc,
    string? ErrorMessage);

/// <summary>Fast directory OCR lookup used by the crawler to avoid repeated work.</summary>
public sealed record OcrFingerprintEntry(string Path, string SourceFingerprint, OcrIndexStatus Status);

/// <summary>Measured OCR state summary for diagnostics.</summary>
public sealed record OcrIndexSummary(long Indexed, long Empty, long Failed, long Skipped, DateTimeOffset? LastProcessedUtc);

/// <summary>
/// Persistence and query surface for the local index. This is the only place in NEXUS
/// that speaks SQL; every caller works in domain terms.
/// </summary>
public interface IIndexStore
{
    /// <summary>Creates or migrates the database. Must be called before anything else.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    // ---- Locations -------------------------------------------------------

    /// <summary>All configured locations.</summary>
    Task<IReadOnlyList<IndexedLocation>> GetLocationsAsync(CancellationToken cancellationToken = default);

    /// <summary>Inserts or updates a location by path and returns its identifier.</summary>
    Task<long> UpsertLocationAsync(IndexedLocation location, CancellationToken cancellationToken = default);

    /// <summary>Removes a location and every entry beneath it.</summary>
    Task RemoveLocationAsync(long locationId, CancellationToken cancellationToken = default);

    /// <summary>Records the completion time of a location scan.</summary>
    Task SetLocationScannedAsync(long locationId, DateTimeOffset when, CancellationToken cancellationToken = default);

    // ---- Files -----------------------------------------------------------

    /// <summary>
    /// Fingerprints of every entry directly inside <paramref name="directory"/>, keyed by
    /// full path. The crawler uses this to skip files that have not changed.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> GetDirectoryFingerprintsAsync(
        string directory, CancellationToken cancellationToken = default);

    /// <summary>Writes a batch of entries in a single transaction, replacing existing rows by path.</summary>
    Task<int> UpsertFilesAsync(IReadOnlyList<IndexedFileWrite> batch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Refreshes only the scan timestamp of entries that were found unchanged. This is the
    /// cheap half of reconciliation: it keeps the sweep from deleting live files without
    /// re-extracting their content or rewriting their full-text rows.
    /// </summary>
    Task<int> TouchFilesAsync(
        IReadOnlyList<string> paths, DateTimeOffset scannedUtc, CancellationToken cancellationToken = default);

    /// <summary>Removes entries by exact path.</summary>
    Task<int> DeleteFilesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default);

    /// <summary>Removes every entry at or beneath a path. Used when a folder is deleted or moved.</summary>
    Task<int> DeleteSubtreeAsync(string rootPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes entries in a location that were not touched by the scan that started at
    /// <paramref name="scanStartedUtc"/> — the sweep half of mark-and-sweep reconciliation.
    /// </summary>
    Task<int> SweepStaleAsync(long locationId, DateTimeOffset scanStartedUtc, CancellationToken cancellationToken = default);

    /// <summary>Looks up a single entry by exact path.</summary>
    Task<IndexedFile?> GetByPathAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Reads stored extracted text for an entry, for the preview panel.</summary>
    Task<string?> GetContentAsync(long fileId, CancellationToken cancellationToken = default);

    /// <summary>Replaces the recorded member names of an archive.</summary>
    Task ReplaceArchiveEntriesAsync(
        long fileId, IReadOnlyList<ArchiveEntryWrite> entries, CancellationToken cancellationToken = default);

    /// <summary>Reads recorded member names of an archive, bounded for previews.</summary>
    Task<IReadOnlyList<ArchiveEntryWrite>> GetArchiveEntriesAsync(
        long fileId, int limit, CancellationToken cancellationToken = default);

    // ---- Projects --------------------------------------------------------

    /// <summary>Inserts or updates a project by path and returns its identifier.</summary>
    Task<long> UpsertProjectAsync(DetectedProject project, CancellationToken cancellationToken = default);

    /// <summary>All detected projects, most recently modified first.</summary>
    Task<IReadOnlyList<DetectedProject>> GetProjectsAsync(CancellationToken cancellationToken = default);

    /// <summary>Removes projects whose root no longer exists on disk.</summary>
    Task<int> RemoveMissingProjectsAsync(IReadOnlySet<string> livePaths, CancellationToken cancellationToken = default);

    /// <summary>Sets or clears a project's favourite flag.</summary>
    Task SetProjectFavoriteAsync(long projectId, bool isFavorite, CancellationToken cancellationToken = default);

    /// <summary>Recomputes per-project file counts after a scan.</summary>
    Task RefreshProjectFileCountsAsync(CancellationToken cancellationToken = default);

    // ---- Search ----------------------------------------------------------

    /// <summary>Executes a parsed query against the index.</summary>
    Task<IReadOnlyList<IndexMatch>> SearchAsync(
        SearchQuery query, SearchMode mode, int limit, CancellationToken cancellationToken = default);

    /// <summary>Entries added or updated most recently, for the Discover workspace.</summary>
    Task<IReadOnlyList<IndexedFile>> GetRecentlyIndexedAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Entries the user opened most often, for the Discover workspace.</summary>
    Task<IReadOnlyList<IndexedFile>> GetFrequentlyOpenedAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Files whose byte size is shared by at least one other indexed file. Duplicate
    /// detection hashes only these candidates, keeping the expensive work user-triggered
    /// and bounded.
    /// </summary>
    Task<IReadOnlyList<IndexedFile>> GetDuplicateCandidatesAsync(
        long minSizeBytes, int limit, CancellationToken cancellationToken = default);

    /// <summary>Finds deterministic local neighbours for a selected indexed file.</summary>
    Task<IReadOnlyList<IndexedFile>> GetRelatedFilesAsync(
        string path, int limit, CancellationToken cancellationToken = default);

    /// <summary>Returns indexed image files, bounded for explicit visual-similarity scans.</summary>
    Task<IReadOnlyList<IndexedFile>> GetImageFilesAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Returns indexed video files, bounded for explicit visual frame scans.</summary>
    Task<IReadOnlyList<IndexedFile>> GetVideoFilesAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Returns indexed audio and video files, bounded for speech transcription batches.</summary>
    Task<IReadOnlyList<IndexedFile>> GetAudioVideoFilesAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Records that the user opened a result, powering Discover's frequency list.</summary>
    Task RecordOpenAsync(string location, CancellationToken cancellationToken = default);

    // ---- Change Journal --------------------------------------------------

    /// <summary>Reads indexed rows keyed by stable file identity for one volume.</summary>
    Task<IReadOnlyList<IndexedIdentityEntry>> GetIdentityMapAsync(
        string volumeSerial, CancellationToken cancellationToken = default);

    /// <summary>Reads persisted USN resume state for one volume.</summary>
    Task<ChangeJournalState?> GetChangeJournalStateAsync(
        string volumeSerial, CancellationToken cancellationToken = default);

    /// <summary>Returns every persisted USN resume state.</summary>
    Task<IReadOnlyList<ChangeJournalState>> GetChangeJournalStatesAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Inserts or updates persisted USN resume state for one volume.</summary>
    Task UpsertChangeJournalStateAsync(
        ChangeJournalState state, CancellationToken cancellationToken = default);

    // ---- OCR -------------------------------------------------------------

    /// <summary>Reads OCR fingerprints for entries directly inside one directory.</summary>
    Task<IReadOnlyDictionary<string, OcrFingerprintEntry>> GetDirectoryOcrFingerprintsAsync(
        string directory, CancellationToken cancellationToken = default);

    /// <summary>Writes OCR state rows after their owning files have been upserted.</summary>
    Task UpsertOcrResultsAsync(
        IReadOnlyList<OcrIndexEntry> results, CancellationToken cancellationToken = default);

    /// <summary>Measured OCR summary for diagnostics.</summary>
    Task<OcrIndexSummary> GetOcrSummaryAsync(CancellationToken cancellationToken = default);

    // ---- Maintenance -----------------------------------------------------

    /// <summary>Measured index statistics.</summary>
    Task<IndexStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes all indexed rows, retaining locations and user library data.</summary>
    Task ClearIndexAsync(CancellationToken cancellationToken = default);

    /// <summary>Compacts the database and rebuilds the full-text index.</summary>
    Task OptimizeAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// An entry plus everything the full-text index needs. Kept separate from
/// <see cref="IndexedFile"/> so that read paths never carry the large text payloads.
/// </summary>
public sealed class IndexedFileWrite
{
    /// <summary>The entry metadata.</summary>
    public required IndexedFile File { get; init; }

    /// <summary>Expanded name tokens: the raw name plus identifier and stem variants.</summary>
    public string SearchableName { get; init; } = string.Empty;

    /// <summary>Expanded path tokens.</summary>
    public string SearchablePath { get; init; } = string.Empty;

    /// <summary>Extracted text, already truncated to the configured limit. Null when none.</summary>
    public string? SearchableContent { get; init; }

    /// <summary>Structured metadata used by advanced filters.</summary>
    public IReadOnlyList<IndexMetadataWrite> Metadata { get; init; } = [];
}

/// <summary>One structured metadata value attached to an indexed file.</summary>
/// <param name="Key">Normalized metadata key.</param>
/// <param name="TextValue">Text value for exact or LIKE filters.</param>
/// <param name="NumberValue">Numeric value for range filters.</param>
public sealed record IndexMetadataWrite(string Key, string? TextValue = null, double? NumberValue = null);

/// <summary>One member of an indexed archive.</summary>
/// <param name="Name">Member path inside the archive.</param>
/// <param name="SizeBytes">Uncompressed size when reported.</param>
public sealed record ArchiveEntryWrite(string Name, long SizeBytes);
