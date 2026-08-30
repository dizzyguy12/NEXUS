namespace Nexus.Indexing;

using Microsoft.Extensions.Logging;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Core.Projects;
using Nexus.Core.Settings;
using Nexus.Core.Text;
using Nexus.Storage;

/// <summary>What one crawl pass produced.</summary>
/// <param name="Discovered">Entries seen on disk.</param>
/// <param name="Written">Entries inserted or updated.</param>
/// <param name="Touched">Unchanged entries whose scan timestamp was refreshed.</param>
/// <param name="Projects">Project roots detected.</param>
/// <param name="Failures">Directories or files that could not be read.</param>
public sealed record CrawlSummary(long Discovered, long Written, long Touched, long Projects, long Failures);

/// <summary>
/// Walks a directory tree and reconciles it with the index. Traversal is iterative so a
/// deep tree cannot overflow the stack, every directory is read inside its own error
/// boundary, and unchanged files are refreshed with a cheap timestamp update rather than
/// a full re-extraction.
/// </summary>
public sealed class FileCrawler
{
    private const int WriteBatchSize = 400;
    private const int TouchBatchSize = 2_000;

    private readonly IIndexStore _store;
    private readonly TextExtractor _extractor;
    private readonly IOcrEngine _ocr;
    private readonly ILogger<FileCrawler> _logger;

    /// <summary>Creates a crawler.</summary>
    public FileCrawler(IIndexStore store, TextExtractor extractor, IOcrEngine ocr, ILogger<FileCrawler> logger)
    {
        _store = store;
        _extractor = extractor;
        _ocr = ocr;
        _logger = logger;
    }

    /// <summary>Raised as the crawl advances, so the service can publish progress.</summary>
    public event Action<string, long>? Advanced;

    /// <summary>
    /// Scans one location. <paramref name="scanStartedUtc"/> becomes the mark for
    /// mark-and-sweep: every entry seen is stamped with it or later, and the caller sweeps
    /// anything older afterwards.
    /// </summary>
    /// <param name="location">The root to walk. Its <c>Id</c> owns every entry written.</param>
    /// <param name="settings">Index settings in force for this pass.</param>
    /// <param name="exclusions">Compiled exclusion patterns.</param>
    /// <param name="scanStartedUtc">Mark timestamp for reconciliation.</param>
    /// <param name="waitWhilePaused">Awaited between directories so pause takes effect promptly.</param>
    /// <param name="cancellationToken">Cancels the pass.</param>
    /// <param name="exclusionRoot">
    /// The path exclusion patterns are measured from. Defaults to the location's own path;
    /// a partial re-scan passes the original indexed root so patterns keep their meaning.
    /// </param>
    public async Task<CrawlSummary> CrawlAsync(
        IndexedLocation location,
        IndexSettings settings,
        ExclusionMatcher exclusions,
        DateTimeOffset scanStartedUtc,
        Func<CancellationToken, Task> waitWhilePaused,
        CancellationToken cancellationToken,
        string? exclusionRoot = null)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(exclusions);
        ArgumentNullException.ThrowIfNull(waitWhilePaused);

        exclusionRoot ??= location.Path;

        long discovered = 0, written = 0, touched = 0, projects = 0, failures = 0;

        _extractor.MaxCharacters = settings.MaxContentCharacters;
        _extractor.MaxFileSizeBytes = settings.MaxContentFileSizeMb * 1024L * 1024L;

        var workers = ResolveWorkerCount(settings.Mode);
        var pending = new List<PendingEntry>(WriteBatchSize);
        var touchQueue = new List<string>(TouchBatchSize);
        var liveProjectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Each stack frame carries the project that owns the directory, so project
        // membership is inherited by descendants without a second pass.
        var stack = new Stack<(string Path, long? ProjectId, int Depth)>();
        stack.Push((location.Path, null, 0));

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await waitWhilePaused(cancellationToken);

            var (directory, inheritedProjectId, depth) = stack.Pop();

            if (!TryListDirectory(directory, out var files, out var subdirectories))
            {
                failures++;
                continue;
            }

            Advanced?.Invoke(directory, discovered);

            // Project detection runs on the directory's own listing, which the walk has
            // already paid for.
            var projectId = inheritedProjectId;
            var signal = ProjectDetector.Detect(directory, files.Select(Path.GetFileName).Where(n => n is not null).Select(n => n!).ToList(),
                subdirectories.Select(Path.GetFileName).Where(n => n is not null).Select(n => n!).ToList());

            if (signal is not null)
            {
                var project = new DetectedProject
                {
                    Path = directory,
                    Name = signal.Name,
                    Kind = signal.Kind,
                    MarkerPath = signal.MarkerPath,
                    ModifiedUtc = SafeLastWrite(directory),
                    DetectedUtc = scanStartedUtc,
                    HasGit = ProjectDetector.HasGitRepository(directory),
                };
                project.GitBranch = project.HasGit ? ProjectDetector.TryReadGitBranch(directory) : null;

                projectId = await _store.UpsertProjectAsync(project, cancellationToken);
                liveProjectPaths.Add(directory);
                projects++;
            }

            // One fingerprint query per directory instead of one per file.
            var fingerprints = await _store.GetDirectoryFingerprintsAsync(directory, cancellationToken);
            var ocrFingerprints = IsAutomaticOcrEnabled(settings, location)
                ? await _store.GetDirectoryOcrFingerprintsAsync(directory, cancellationToken)
                : new Dictionary<string, OcrFingerprintEntry>(StringComparer.OrdinalIgnoreCase);

            foreach (var subdirectory in subdirectories)
            {
                var name = Path.GetFileName(subdirectory);
                if (name.Length == 0 || exclusions.IsDirectoryExcluded(subdirectory, name, exclusionRoot))
                {
                    continue;
                }

                if (!settings.IncludeHiddenFiles && IsHiddenOrSystem(subdirectory))
                {
                    continue;
                }

                // Depth is bounded defensively: a reparse-point loop would otherwise walk
                // forever even though junctions are skipped.
                if (depth < 64)
                {
                    stack.Push((subdirectory, projectId, depth + 1));
                }

                discovered++;
                var folderEntry = BuildFolderEntry(subdirectory, location.Id, projectId, scanStartedUtc);
                if (folderEntry is not null)
                {
                    if (fingerprints.TryGetValue(subdirectory, out var existing)
                        && string.Equals(existing, folderEntry.File.Fingerprint, StringComparison.Ordinal))
                    {
                        touchQueue.Add(subdirectory);
                    }
                    else
                    {
                        pending.Add(new PendingEntry(folderEntry, extractionNeeded: false, metadataNeeded: false, ocrNeeded: false, extension: null, sizeBytes: 0));
                    }
                }
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var name = Path.GetFileName(file);
                if (name.Length == 0 || exclusions.IsExcluded(file, exclusionRoot))
                {
                    continue;
                }

                if (!settings.IncludeHiddenFiles && IsHiddenOrSystem(file))
                {
                    continue;
                }

                discovered++;

                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    if (!info.Exists)
                    {
                        // Deleted between listing and stat: nothing to index.
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    failures++;
                    continue;
                }

                var modified = SafeUtc(() => info.LastWriteTimeUtc);
                var fingerprint = IndexedFile.BuildFingerprint(info.Length, modified);
                var identity = WindowsFileIdentityReader.TryRead(file, isDirectory: false);
                var extension = FileKindMap.NormalizeExtension(name);
                var kind = FileKindMap.FromFileName(name);
                var needsOcr = ShouldRunOcrForFile(file, extension, kind, info.Length, settings, location);
                var hasCurrentOcr = needsOcr
                    && ocrFingerprints.TryGetValue(file, out var ocrState)
                    && string.Equals(ocrState.SourceFingerprint, fingerprint, StringComparison.Ordinal)
                    && ocrState.Status != OcrIndexStatus.NotAttempted;

                if (fingerprints.TryGetValue(file, out var storedFingerprint)
                    && string.Equals(storedFingerprint, fingerprint, StringComparison.Ordinal)
                    && (!needsOcr || hasCurrentOcr))
                {
                    touchQueue.Add(file);
                    if (touchQueue.Count >= TouchBatchSize)
                    {
                        touched += await FlushTouchesAsync(touchQueue, scanStartedUtc, cancellationToken);
                    }

                    continue;
                }

                var metadata = FileMetadataExtractor.ReadBasic(file, extension, kind);
                var entry = new IndexedFileWrite
                {
                    File = new IndexedFile
                    {
                        LocationId = location.Id,
                        Path = file,
                        Directory = directory,
                        Name = name,
                        NameWithoutExtension = Path.GetFileNameWithoutExtension(name),
                        Extension = extension,
                        Kind = kind,
                        IsDirectory = false,
                        SizeBytes = info.Length,
                        CreatedUtc = SafeUtc(() => info.CreationTimeUtc),
                        ModifiedUtc = modified,
                        IndexedUtc = scanStartedUtc,
                        ProjectId = projectId,
                        State = IndexEntryState.MetadataOnly,
                        Fingerprint = fingerprint,
                        FileIdentity = identity?.FileIdentity,
                        VolumeSerial = identity?.VolumeSerial,
                    },
                    SearchableName = BuildSearchableName(name),
                    SearchablePath = BuildSearchablePath(file),
                    Metadata = metadata,
                };

                var needsExtraction = location.IndexContent
                    && (settings.IndexFileContent && FileKindMap.SupportsTextExtraction(extension)
                        || settings.IndexArchiveContents && FileKindMap.IsIndexableArchive(extension));
                var needsMetadata = kind is ResultKind.Video or ResultKind.Audio;

                pending.Add(new PendingEntry(entry, needsExtraction, needsMetadata, needsOcr && !hasCurrentOcr, extension, info.Length));

                if (pending.Count >= WriteBatchSize)
                {
                    written += await FlushBatchAsync(pending, settings, location, workers, cancellationToken);
                }
            }
        }

        if (pending.Count > 0)
        {
            written += await FlushBatchAsync(pending, settings, location, workers, cancellationToken);
        }

        if (touchQueue.Count > 0)
        {
            touched += await FlushTouchesAsync(touchQueue, scanStartedUtc, cancellationToken);
        }

        LiveProjectPaths = liveProjectPaths;
        return new CrawlSummary(discovered, written, touched, projects, failures);
    }

    /// <summary>Project roots seen during the most recent crawl, used to prune vanished projects.</summary>
    public IReadOnlySet<string> LiveProjectPaths { get; private set; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Extracts content for a batch in parallel, then writes the whole batch in one
    /// transaction. Extraction is the slow part and is the only thing parallelized;
    /// database writes stay serialized, which is what SQLite wants.
    /// </summary>
    private async Task<long> FlushBatchAsync(
        List<PendingEntry> pending,
        IndexSettings settings,
        IndexedLocation location,
        int workers,
        CancellationToken cancellationToken)
    {
        var extractionTargets = pending.Where(p => p.ExtractionNeeded).ToList();
        var metadataTargets = pending.Where(p => p.MetadataNeeded).ToList();
        var ocrTargets = pending.Where(p => p.OcrNeeded).ToList();
        var archiveWrites = new List<(IndexedFileWrite Entry, IReadOnlyList<ArchiveEntryWrite> Entries)>();
        var archiveLock = new object();

        if (metadataTargets.Count > 0)
        {
            await Parallel.ForEachAsync(
                metadataTargets,
                new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken },
                async (target, ct) =>
                {
                    var extra = await FileMetadataExtractor.ReadMediaAsync(
                        target.Entry.File.Path,
                        target.Entry.File.Kind,
                        ct);

                    if (extra.Count > 0)
                    {
                        lock (target.Metadata)
                        {
                            target.Metadata.AddRange(extra);
                        }
                    }
                });
        }

        if (extractionTargets.Count > 0)
        {
            await Parallel.ForEachAsync(
                extractionTargets,
                new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken },
                async (target, ct) =>
                {
                    var result = await _extractor.ExtractAsync(
                        target.Entry.File.Path,
                        target.Extension ?? string.Empty,
                        target.SizeBytes,
                        settings.IndexFileContent && location.IndexContent,
                        settings.IndexArchiveContents && location.IndexContent,
                        ct);

                    target.Entry.File.State = result.Succeeded
                        ? (result.Text is not null ? IndexEntryState.ContentIndexed : IndexEntryState.MetadataOnly)
                        : IndexEntryState.ContentFailed;

                    target.Text = result.Text;

                    if (result.ArchiveEntries is { Count: > 0 } entries)
                    {
                        lock (archiveLock)
                        {
                            archiveWrites.Add((target.Entry, entries));
                        }
                    }
                });
        }

        if (ocrTargets.Count > 0)
        {
            await Parallel.ForEachAsync(
                ocrTargets,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = settings.Mode == IndexingMode.Low ? 1 : 2,
                    CancellationToken = cancellationToken,
                },
                async (target, ct) =>
                {
                    var result = await ExtractOcrAsync(target, settings, ct);
                    target.Ocr = result;

                    if (result.Status == OcrIndexStatus.Indexed && result.Text is { Length: > 0 } text)
                    {
                        target.Text = string.IsNullOrWhiteSpace(target.Text)
                            ? text
                            : target.Text + "\n" + text;
                        target.Entry.File.State = IndexEntryState.ContentIndexed;
                    }
                    else if (target.Entry.File.State == IndexEntryState.MetadataOnly
                             && result.Status == OcrIndexStatus.Failed)
                    {
                        target.Entry.File.State = IndexEntryState.ContentFailed;
                    }

                    lock (target.Metadata)
                    {
                        target.Metadata.Add(new IndexMetadataWrite(FileMetadataKeys.OcrStatus, result.Status.ToString()));
                        target.Metadata.Add(new IndexMetadataWrite(FileMetadataKeys.OcrEngine, result.Engine));
                        if (result.MeanConfidence is { } confidence)
                        {
                            target.Metadata.Add(new IndexMetadataWrite(FileMetadataKeys.OcrConfidence, NumberValue: confidence));
                        }
                    }
                });
        }

        var batch = pending
            .Select(p => new IndexedFileWrite
            {
                File = p.Entry.File,
                SearchableName = p.Entry.SearchableName,
                SearchablePath = p.Entry.SearchablePath,
                SearchableContent = CombineSearchableContent(p.Text, p.Metadata),
                Metadata = [.. p.Metadata
                    .Where(m => !string.IsNullOrWhiteSpace(m.Key))
                    .DistinctBy(m => (m.Key.ToLowerInvariant(), m.TextValue?.ToLowerInvariant(), m.NumberValue))],
            })
            .ToList();

        var written = await _store.UpsertFilesAsync(batch, cancellationToken);
        var ocrWrites = pending
            .Where(p => p.Ocr is not null && p.Entry.File.Id > 0)
            .Select(p => new OcrIndexEntry(
                p.Entry.File.Id,
                p.Entry.File.Path,
                p.Entry.File.Fingerprint,
                p.Ocr!.Status,
                p.Ocr.Engine,
                p.Ocr.Language,
                p.Ocr.PageCount,
                p.Ocr.MeanConfidence,
                DateTimeOffset.UtcNow,
                p.Ocr.ErrorMessage))
            .ToList();

        foreach (var (entry, entries) in archiveWrites)
        {
            // File ids are assigned by the upsert above, so archive members can only be
            // written after the batch has been committed.
            if (entry.File.Id > 0)
            {
                await _store.ReplaceArchiveEntriesAsync(entry.File.Id, entries, cancellationToken);
            }
        }

        if (ocrWrites.Count > 0)
        {
            await _store.UpsertOcrResultsAsync(ocrWrites, cancellationToken);
        }

        pending.Clear();
        return written;
    }

    private async Task<OcrExtractionResult> ExtractOcrAsync(
        PendingEntry target,
        IndexSettings settings,
        CancellationToken cancellationToken)
    {
        var extension = FileKindMap.NormalizeExtension(target.Extension);
        if (extension == "pdf")
        {
            if (!string.IsNullOrWhiteSpace(target.Text))
            {
                return OcrExtractionResult.Skipped(
                    "Tesseract 5.5",
                    settings.Ocr.Language,
                    "PDF already contains extractable text; scanned-page OCR skipped.");
            }

            return await _ocr.ExtractPdfAsync(
                target.Entry.File.Path,
                settings.Ocr.Language,
                settings.Ocr.MaxCharacters,
                cancellationToken);
        }

        return await _ocr.ExtractImageAsync(
            target.Entry.File.Path,
            settings.Ocr.Language,
            settings.Ocr.MaxCharacters,
            cancellationToken);
    }

    private async Task<long> FlushTouchesAsync(
        List<string> paths, DateTimeOffset scanStartedUtc, CancellationToken cancellationToken)
    {
        var count = await _store.TouchFilesAsync(paths, scanStartedUtc, cancellationToken);
        paths.Clear();
        return count;
    }

    /// <summary>
    /// Expands a file name into the token soup the full-text index stores. This is what
    /// makes a plain-language query find <c>WebSwing_03.fbx</c>: the stored text contains
    /// the original name plus its identifier splits and stems, so an FTS token match on
    /// "swing" succeeds where a prefix search on the whole name would not.
    /// </summary>
    internal static string BuildSearchableName(string fileName)
    {
        var parts = new List<string> { fileName };
        parts.AddRange(TextNormalizer.TokenizeIdentifier(Path.GetFileNameWithoutExtension(fileName)));
        parts.AddRange(TextNormalizer.Tokenize(fileName));

        foreach (var token in parts.ToList())
        {
            var stem = TextNormalizer.Stem(token);
            if (!string.Equals(stem, token, StringComparison.Ordinal))
            {
                parts.Add(stem);
            }
        }

        return string.Join(' ', parts.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Expands a path into searchable directory tokens.</summary>
    internal static string BuildSearchablePath(string path)
    {
        var parts = new List<string> { path };
        foreach (var segment in path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            parts.Add(segment);
            parts.AddRange(TextNormalizer.TokenizeIdentifier(segment));
        }

        return string.Join(' ', parts.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string? CombineSearchableContent(string? text, IReadOnlyList<IndexMetadataWrite> metadata)
    {
        var metadataText = FileMetadataExtractor.ToSearchableText(metadata);
        if (string.IsNullOrWhiteSpace(text))
        {
            return metadataText.Length == 0 ? null : metadataText;
        }

        return metadataText.Length == 0 ? text : text + "\n" + metadataText;
    }

    private IndexedFileWrite? BuildFolderEntry(string path, long locationId, long? projectId, DateTimeOffset scanStartedUtc)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            var name = info.Name;
            var modified = SafeUtc(() => info.LastWriteTimeUtc);
            var identity = WindowsFileIdentityReader.TryRead(path, isDirectory: true);

            return new IndexedFileWrite
            {
                File = new IndexedFile
                {
                    LocationId = locationId,
                    Path = path,
                    Directory = info.Parent?.FullName ?? path,
                    Name = name,
                    NameWithoutExtension = name,
                    Extension = string.Empty,
                    Kind = ResultKind.Folder,
                    IsDirectory = true,
                    SizeBytes = 0,
                    CreatedUtc = SafeUtc(() => info.CreationTimeUtc),
                    ModifiedUtc = modified,
                    IndexedUtc = scanStartedUtc,
                    ProjectId = projectId,
                    State = IndexEntryState.MetadataOnly,
                    Fingerprint = IndexedFile.BuildFingerprint(0, modified),
                    FileIdentity = identity?.FileIdentity,
                    VolumeSerial = identity?.VolumeSerial,
                },
                SearchableName = BuildSearchableName(name),
                SearchablePath = BuildSearchablePath(path),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lists a directory, returning false when it cannot be read. An inaccessible folder
    /// is an ordinary condition — permissions, a disconnected share, a vanished temp
    /// directory — and must never abort the surrounding scan.
    /// </summary>
    private bool TryListDirectory(string directory, out string[] files, out string[] subdirectories)
    {
        files = [];
        subdirectories = [];

        try
        {
            files = Directory.GetFiles(directory);
            subdirectories = Directory.GetDirectories(directory)
                .Where(d => !IsReparsePoint(d))
                .ToArray();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException
                                       or IOException or PathTooLongException or System.Security.SecurityException)
        {
            _logger.LogDebug(ex, "Skipping unreadable directory {Directory}.", directory);
            return false;
        }
    }

    /// <summary>
    /// True for junctions and symlinks. Following them would index the same tree twice and
    /// can create cycles.
    /// </summary>
    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    private static bool IsHiddenOrSystem(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// Reads a timestamp defensively. Some filesystems report values outside the range
    /// <see cref="DateTimeOffset"/> accepts, which would otherwise throw mid-scan.
    /// </summary>
    private static DateTimeOffset SafeUtc(Func<DateTime> read)
    {
        try
        {
            var value = read();
            return value < new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                ? DateTimeOffset.UnixEpoch
                : new DateTimeOffset(value, TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.UnixEpoch;
        }
    }

    private static DateTimeOffset SafeLastWrite(string path)
    {
        try
        {
            return new DateTimeOffset(Directory.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return DateTimeOffset.UnixEpoch;
        }
    }

    private static bool IsAutomaticOcrEnabled(IndexSettings settings, IndexedLocation location) =>
        location.IndexContent
        && settings.Ocr.Policy is OcrProcessingPolicy.SelectedFolders or OcrProcessingPolicy.Background;

    private static bool ShouldRunOcrForFile(
        string path,
        string extension,
        ResultKind kind,
        long sizeBytes,
        IndexSettings settings,
        IndexedLocation location)
    {
        if (!IsAutomaticOcrEnabled(settings, location))
        {
            return false;
        }

        if (sizeBytes > settings.Ocr.MaxImageFileSizeMb * 1024L * 1024L)
        {
            return false;
        }

        if (settings.Ocr.Policy == OcrProcessingPolicy.SelectedFolders
            && !IsInsideAny(path, settings.Ocr.SelectedFolders))
        {
            return false;
        }

        if (kind == ResultKind.Image)
        {
            return extension is "png" or "jpg" or "jpeg" or "bmp" or "tif" or "tiff";
        }

        return settings.Ocr.IncludeScannedPdfPages && extension == "pdf";
    }

    private static bool IsInsideAny(string path, IReadOnlyList<string> roots)
    {
        if (roots.Count == 0)
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                var fullRoot = Path.GetFullPath(root.Trim());
                if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
                {
                    fullRoot += Path.DirectorySeparatorChar;
                }

                if (fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(
                        fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }

        return false;
    }

    /// <summary>Maps the user's resource-budget choice onto a worker count.</summary>
    internal static int ResolveWorkerCount(IndexingMode mode)
    {
        var cores = Environment.ProcessorCount;
        return mode switch
        {
            IndexingMode.Low => 1,
            IndexingMode.Fast => Math.Max(2, cores - 1),
            _ => Math.Max(2, cores / 2),
        };
    }

    /// <summary>An entry awaiting content extraction and its eventual write.</summary>
    private sealed class PendingEntry(
        IndexedFileWrite entry,
        bool extractionNeeded,
        bool metadataNeeded,
        bool ocrNeeded,
        string? extension,
        long sizeBytes)
    {
        public IndexedFileWrite Entry { get; } = entry;

        public bool ExtractionNeeded { get; } = extractionNeeded;

        public bool MetadataNeeded { get; } = metadataNeeded;

        public bool OcrNeeded { get; } = ocrNeeded;

        public string? Extension { get; } = extension;

        public long SizeBytes { get; } = sizeBytes;

        public string? Text { get; set; }

        public OcrExtractionResult? Ocr { get; set; }

        public List<IndexMetadataWrite> Metadata { get; } = [.. entry.Metadata];
    }
}
