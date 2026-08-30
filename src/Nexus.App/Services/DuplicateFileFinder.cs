namespace Nexus.App.Services;

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Nexus.Core.Indexing;
using Nexus.Storage;

/// <summary>Options for an explicit duplicate-file scan.</summary>
/// <param name="MinSizeBytes">Smallest indexed file that should be considered.</param>
/// <param name="MaxCandidates">Maximum size-grouped candidates to hash in one scan.</param>
public sealed record DuplicateScanOptions(long MinSizeBytes = 1, int MaxCandidates = 20_000);

/// <summary>One file in a confirmed duplicate group.</summary>
public sealed record DuplicateFileItem(string Path, string Name, long SizeBytes, DateTimeOffset ModifiedUtc);

/// <summary>Files with identical byte content.</summary>
public sealed record DuplicateFileGroup(string Hash, long SizeBytes, IReadOnlyList<DuplicateFileItem> Files)
{
    /// <summary>Number of files in the group.</summary>
    public int Count => Files.Count;

    /// <summary>Space that would remain duplicated if one copy were kept. Informational only.</summary>
    public long WastedBytes => Math.Max(0, Files.Count - 1) * SizeBytes;
}

/// <summary>Summary of one duplicate-file scan.</summary>
public sealed record DuplicateScanResult(
    IReadOnlyList<DuplicateFileGroup> Groups,
    int CandidatesScanned,
    int FilesHashed,
    int FilesSkipped,
    TimeSpan Elapsed)
{
    /// <summary>Total duplicate bytes beyond the first copy in every group.</summary>
    public long WastedBytes => Groups.Sum(g => g.WastedBytes);
}

/// <summary>Finds exact duplicate files locally without deleting anything.</summary>
public interface IDuplicateFileFinder
{
    /// <summary>Runs a bounded, user-triggered SHA-256 duplicate scan.</summary>
    Task<DuplicateScanResult> ScanAsync(DuplicateScanOptions options, CancellationToken cancellationToken = default);
}

/// <summary>
/// Exact duplicate finder. The index supplies only files that share a byte size; this
/// service hashes those candidates with SHA-256 and skips anything stale or inaccessible.
/// </summary>
public sealed class DuplicateFileFinder : IDuplicateFileFinder
{
    private readonly IIndexStore _index;

    /// <summary>Creates the finder.</summary>
    public DuplicateFileFinder(IIndexStore index) => _index = index;

    /// <inheritdoc />
    public async Task<DuplicateScanResult> ScanAsync(
        DuplicateScanOptions options, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var candidates = await _index.GetDuplicateCandidatesAsync(
            Math.Max(0, options.MinSizeBytes),
            Math.Max(2, options.MaxCandidates),
            cancellationToken);

        var groups = new List<DuplicateFileGroup>();
        var filesHashed = 0;
        var filesSkipped = 0;

        foreach (var bySize in candidates.GroupBy(f => f.SizeBytes).Where(g => g.Count() > 1))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var byHash = new Dictionary<string, List<IndexedFile>>(StringComparer.Ordinal);
            foreach (var file in bySize)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!TryIsCurrent(file))
                {
                    filesSkipped++;
                    continue;
                }

                var hash = await HashFileAsync(file.Path, cancellationToken);
                if (hash is null)
                {
                    filesSkipped++;
                    continue;
                }

                filesHashed++;
                if (!byHash.TryGetValue(hash, out var bucket))
                {
                    bucket = [];
                    byHash[hash] = bucket;
                }

                bucket.Add(file);
            }

            foreach (var duplicate in byHash.Where(pair => pair.Value.Count > 1))
            {
                groups.Add(new DuplicateFileGroup(
                    duplicate.Key,
                    bySize.Key,
                    duplicate.Value
                        .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                        .Select(f => new DuplicateFileItem(f.Path, f.Name, f.SizeBytes, f.ModifiedUtc))
                        .ToList()));
            }
        }

        stopwatch.Stop();
        return new DuplicateScanResult(
            groups
                .OrderByDescending(g => g.WastedBytes)
                .ThenByDescending(g => g.SizeBytes)
                .ThenBy(g => g.Files[0].Path, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            candidates.Count,
            filesHashed,
            filesSkipped,
            stopwatch.Elapsed);
    }

    private static bool TryIsCurrent(IndexedFile file)
    {
        try
        {
            var info = new FileInfo(file.Path);
            if (!info.Exists || info.Length != file.SizeBytes)
            {
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static async Task<string?> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1024 * 128,
                FileOptions.SequentialScan | FileOptions.Asynchronous);

            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            return Convert.ToHexString(hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
