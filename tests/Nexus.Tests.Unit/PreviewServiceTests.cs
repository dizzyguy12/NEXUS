namespace Nexus.Tests.Unit;

using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.App.Services;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Storage;
using Xunit;

public sealed class PreviewServiceTests
{
    [Fact]
    public async Task Text_preview_uses_indexed_content_with_line_numbers()
    {
        using var fixture = await PreviewFixture.CreateAsync();
        var locationId = await fixture.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\P", DisplayName = "P" });
        await fixture.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\P\SwingComponent.cpp", ResultKind.Code, "cpp",
                "SwingComponent.cpp swing component cpp",
                "first line\nCalculateSwingVelocity();\nlast line"),
        ]);

        var preview = await fixture.Preview.LoadAsync(Result("SwingComponent.cpp", @"C:\P\SwingComponent.cpp", ResultKind.Code), CancellationToken.None);

        Assert.Equal("Code", preview.Kind);
        Assert.Contains("2  CalculateSwingVelocity();", preview.Text);
    }

    [Fact]
    public async Task Archive_preview_uses_indexed_archive_entries()
    {
        using var fixture = await PreviewFixture.CreateAsync();
        var locationId = await fixture.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\A", DisplayName = "A" });
        var archive = Write(locationId, @"C:\A\AnimationPack.7z", ResultKind.Archive, "7z",
            "AnimationPack.7z animation pack", null);
        await fixture.Store.UpsertFilesAsync([archive]);
        await fixture.Store.ReplaceArchiveEntriesAsync(archive.File.Id,
        [
            new ArchiveEntryWrite("Spider/Swing_Start.fbx", 100),
            new ArchiveEntryWrite("Spider/Swing_Loop.fbx", 100),
        ]);

        var result = Result("AnimationPack.7z", @"C:\A\AnimationPack.7z", ResultKind.Archive) with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ResultMetadataKeys.ArchiveMatch] = "Spider/Swing_Start.fbx",
            },
        };
        var preview = await fixture.Preview.LoadAsync(result, CancellationToken.None);

        Assert.Equal("Archive", preview.Kind);
        Assert.Contains("MATCH", preview.Text);
        Assert.Contains("Spider/Swing_Start.fbx", preview.Text);
        Assert.Contains("Spider/Swing_Loop.fbx", preview.Text);
    }

    private static SearchResult Result(string title, string path, ResultKind kind) => new()
    {
        Id = "local:" + title,
        SourceId = "local",
        SourceName = "Local",
        Title = title,
        Subtitle = Path.GetDirectoryName(path),
        Location = path,
        Kind = kind,
        Preview = kind is ResultKind.Code ? PreviewKind.Text : PreviewKind.None,
    };

    private static IndexedFileWrite Write(
        long locationId,
        string path,
        ResultKind kind,
        string extension,
        string searchableName,
        string? content)
    {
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
                Extension = extension,
                Kind = kind,
                SizeBytes = 100,
                CreatedUtc = now,
                ModifiedUtc = now,
                IndexedUtc = now,
                State = content is null ? IndexEntryState.MetadataOnly : IndexEntryState.ContentIndexed,
                Fingerprint = IndexedFile.BuildFingerprint(100, now),
            },
            SearchableName = searchableName,
            SearchablePath = path,
            SearchableContent = content,
        };
    }

    private sealed class PreviewFixture : IDisposable
    {
        private readonly string _directory;
        private readonly NexusDatabase _database;

        private PreviewFixture(string directory, NexusDatabase database, SqliteIndexStore store)
        {
            _directory = directory;
            _database = database;
            Store = store;
            Preview = new PreviewService(store);
        }

        public SqliteIndexStore Store { get; }

        public PreviewService Preview { get; }

        public static async Task<PreviewFixture> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), "nexus-preview-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var database = new NexusDatabase(NullLogger<NexusDatabase>.Instance, Path.Combine(directory, "index.db"));
            var store = new SqliteIndexStore(database, NullLogger<SqliteIndexStore>.Instance);
            await store.InitializeAsync();
            return new PreviewFixture(directory, database, store);
        }

        public void Dispose()
        {
            _database.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }
}
