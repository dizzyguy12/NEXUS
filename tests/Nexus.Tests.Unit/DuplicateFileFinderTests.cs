namespace Nexus.Tests.Unit;

using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.App.Services;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Storage;
using Xunit;

public sealed class DuplicateFileFinderTests
{
    [Fact]
    public async Task Scan_hashes_same_size_candidates_and_returns_only_identical_files()
    {
        using var fixture = await DuplicateFixture.CreateAsync();
        var locationId = await fixture.Store.UpsertLocationAsync(new IndexedLocation
        {
            Path = fixture.Root,
            DisplayName = "Duplicates",
        });

        var first = Path.Combine(fixture.Root, "first.bin");
        var second = Path.Combine(fixture.Root, "nested", "second.bin");
        var different = Path.Combine(fixture.Root, "different.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        await File.WriteAllBytesAsync(first, [1, 2, 3, 4, 5, 6]);
        await File.WriteAllBytesAsync(second, [1, 2, 3, 4, 5, 6]);
        await File.WriteAllBytesAsync(different, [6, 5, 4, 3, 2, 1]);

        await fixture.Store.UpsertFilesAsync(
        [
            Write(locationId, first),
            Write(locationId, second),
            Write(locationId, different),
        ]);

        var result = await fixture.Finder.ScanAsync(new DuplicateScanOptions(MinSizeBytes: 0, MaxCandidates: 100));

        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Count);
        Assert.Equal(6, group.SizeBytes);
        Assert.Equal(6, group.WastedBytes);
        Assert.Contains(group.Files, f => f.Path == first);
        Assert.Contains(group.Files, f => f.Path == second);
        Assert.DoesNotContain(group.Files, f => f.Path == different);
        Assert.Equal(3, result.FilesHashed);
        Assert.Equal(0, result.FilesSkipped);
    }

    [Fact]
    public async Task Scan_skips_stale_index_rows_without_failing()
    {
        using var fixture = await DuplicateFixture.CreateAsync();
        var locationId = await fixture.Store.UpsertLocationAsync(new IndexedLocation
        {
            Path = fixture.Root,
            DisplayName = "Duplicates",
        });

        var live = Path.Combine(fixture.Root, "live.txt");
        var missing = Path.Combine(fixture.Root, "missing.txt");
        await File.WriteAllTextAsync(live, "same");

        await fixture.Store.UpsertFilesAsync(
        [
            Write(locationId, live),
            Write(locationId, missing, sizeBytes: 4),
        ]);

        var result = await fixture.Finder.ScanAsync(new DuplicateScanOptions(MinSizeBytes: 0, MaxCandidates: 100));

        Assert.Empty(result.Groups);
        Assert.Equal(1, result.FilesHashed);
        Assert.Equal(1, result.FilesSkipped);
    }

    private static IndexedFileWrite Write(long locationId, string path, long? sizeBytes = null)
    {
        var info = new FileInfo(path);
        var size = sizeBytes ?? info.Length;
        var now = DateTimeOffset.UtcNow;
        return new IndexedFileWrite
        {
            File = new IndexedFile
            {
                LocationId = locationId,
                Path = path,
                Directory = Path.GetDirectoryName(path)!,
                Name = Path.GetFileName(path),
                NameWithoutExtension = Path.GetFileNameWithoutExtension(path),
                Extension = Path.GetExtension(path).TrimStart('.'),
                Kind = ResultKind.File,
                SizeBytes = size,
                CreatedUtc = now,
                ModifiedUtc = now,
                IndexedUtc = now,
                State = IndexEntryState.MetadataOnly,
                Fingerprint = IndexedFile.BuildFingerprint(size, now),
            },
            SearchableName = Path.GetFileName(path),
            SearchablePath = path,
        };
    }

    private sealed class DuplicateFixture : IDisposable
    {
        private readonly NexusDatabase _database;

        private DuplicateFixture(string root, NexusDatabase database, SqliteIndexStore store)
        {
            Root = root;
            _database = database;
            Store = store;
            Finder = new DuplicateFileFinder(store);
        }

        public string Root { get; }

        public SqliteIndexStore Store { get; }

        public DuplicateFileFinder Finder { get; }

        public static async Task<DuplicateFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "nexus-duplicate-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var database = new NexusDatabase(NullLogger<NexusDatabase>.Instance, Path.Combine(root, "index.db"));
            var store = new SqliteIndexStore(database, NullLogger<SqliteIndexStore>.Instance);
            await store.InitializeAsync();
            return new DuplicateFixture(root, database, store);
        }

        public void Dispose()
        {
            _database.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }
}
