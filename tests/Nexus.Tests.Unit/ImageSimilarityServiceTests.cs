namespace Nexus.Tests.Unit;

using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.App.Services;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Storage;
using Xunit;

public sealed class ImageSimilarityServiceTests
{
    [Fact]
    public async Task FindSimilar_returns_resized_copy_but_not_unrelated_gradient()
    {
        using var fixture = await ImageFixture.CreateAsync();
        var locationId = await fixture.Store.UpsertLocationAsync(new IndexedLocation
        {
            Path = fixture.Root,
            DisplayName = "Images",
        });

        var target = Path.Combine(fixture.Root, "target.png");
        var resized = Path.Combine(fixture.Root, "target_resized.png");
        var unrelated = Path.Combine(fixture.Root, "unrelated.png");
        SaveGradient(target, 32, increasing: true);
        SaveGradient(resized, 64, increasing: true);
        SaveGradient(unrelated, 32, increasing: false);

        await fixture.Store.UpsertFilesAsync(
        [
            Write(locationId, target),
            Write(locationId, resized),
            Write(locationId, unrelated),
        ]);

        var matches = await fixture.Service.FindSimilarAsync(
            target,
            new ImageSimilarityOptions(MinimumSimilarity: 0.9, MaxCandidates: 20, MaxResults: 10));

        Assert.Contains(matches, m => m.File.Path == resized);
        Assert.DoesNotContain(matches, m => m.File.Path == unrelated);
    }

    private static void SaveGradient(string path, int size, bool increasing)
    {
        using var bitmap = new Bitmap(size, size);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var value = increasing
                    ? (int)Math.Round(255.0 * x / Math.Max(1, size - 1))
                    : (int)Math.Round(255.0 * (size - 1 - x) / Math.Max(1, size - 1));
                bitmap.SetPixel(x, y, Color.FromArgb(value, value, value));
            }
        }

        bitmap.Save(path, ImageFormat.Png);
    }

    private static IndexedFileWrite Write(long locationId, string path)
    {
        var info = new FileInfo(path);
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
                Extension = "png",
                Kind = ResultKind.Image,
                SizeBytes = info.Length,
                CreatedUtc = now,
                ModifiedUtc = now,
                IndexedUtc = now,
                State = IndexEntryState.MetadataOnly,
                Fingerprint = IndexedFile.BuildFingerprint(info.Length, now),
            },
            SearchableName = Path.GetFileName(path),
            SearchablePath = path,
        };
    }

    private sealed class ImageFixture : IDisposable
    {
        private readonly NexusDatabase _database;

        private ImageFixture(string root, NexusDatabase database, SqliteIndexStore store)
        {
            Root = root;
            _database = database;
            Store = store;
            Service = new ImageSimilarityService(store);
        }

        public string Root { get; }

        public SqliteIndexStore Store { get; }

        public ImageSimilarityService Service { get; }

        public static async Task<ImageFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "nexus-image-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var database = new NexusDatabase(NullLogger<NexusDatabase>.Instance, Path.Combine(root, "index.db"));
            var store = new SqliteIndexStore(database, NullLogger<SqliteIndexStore>.Instance);
            await store.InitializeAsync();
            return new ImageFixture(root, database, store);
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
