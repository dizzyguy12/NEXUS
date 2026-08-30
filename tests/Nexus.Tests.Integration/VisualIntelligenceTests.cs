namespace Nexus.Tests.Integration;

using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Indexing;
using Nexus.Core.Media;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Intelligence.Indexing;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Providers;
using Nexus.Intelligence.Runtime;
using Nexus.Intelligence.VectorSearch;
using Nexus.Intelligence.Vision;
using Nexus.Search;
using Nexus.Storage;
using Xunit;

/// <summary>Real local SigLIP visual pipeline tests. These require the local ONNX export.</summary>
public sealed class VisualIntelligenceTests
{
    [SigLipFact]
    public async Task Real_siglip_runtime_embeds_text_and_images()
    {
        var service = CreateVisualService();
        var status = await service.GetStatusAsync();

        Assert.True(
            status.State == IntelligenceRuntimeState.Ready,
            status.Message + " " + status.Detail);
        Assert.Equal(768, service.Dimension);

        var imagePath = CreateSolidImage("siglip-red", Color.Red);
        var text = await service.EmbedTextAsync("red square");
        var image = await service.EmbedImageAsync(imagePath);

        Assert.Equal(768, text.Length);
        Assert.Equal(768, image.Length);
        Assert.True(VectorNorm(text) > 0.01);
        Assert.True(VectorNorm(image) > 0.01);
    }

    [SigLipFact]
    public async Task Real_siglip_indexes_images_and_visual_provider_returns_matches()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation
        {
            Path = db.Directory,
            DisplayName = "Visual",
        });

        var red = CreateSolidImage(Path.Combine(db.Directory, "red-square.png"), Color.Red);
        var blue = CreateSolidImage(Path.Combine(db.Directory, "blue-square.png"), Color.Blue);
        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, red),
            Write(locationId, blue),
        ]);

        var settings = CreateSettings();
        var visual = CreateVisualService(settings);
        var vectors = new SqliteIntelligenceVectorStore(db.Database);
        var indexing = new VisualIndexingService(
            db.Store,
            visual,
            vectors,
            NullLogger<VisualIndexingService>.Instance);

        var indexed = await indexing.IndexImageBatchAsync(10);
        Assert.Equal(2, indexed.VectorsIndexed);

        var provider = new VisualSearchProvider(
            settings,
            indexing,
            visual,
            vectors,
            NullLogger<VisualSearchProvider>.Instance);
        var response = await provider.SearchAsync(new SearchRequest
        {
            Query = new QueryParser().Parse("red square"),
            Mode = SearchMode.Media,
            MaxResultsPerProvider = 10,
            MaxTotalResults = 10,
            ProviderTimeout = TimeSpan.FromSeconds(60),
        }, CancellationToken.None);

        Assert.Equal(ProviderOutcome.Succeeded, response.Outcome);
        Assert.Contains(response.Results, r => r.Location == red && r.Meta(ResultMetadataKeys.MatchReason) == "VISUAL MATCH");
    }

    [SigLipVideoFact]
    public async Task Real_siglip_indexes_representative_video_frame()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation
        {
            Path = db.Directory,
            DisplayName = "Video",
        });

        var video = await CreateVideoFixtureAsync(Path.Combine(db.Directory, "red-frame.mp4"));
        await db.Store.UpsertFilesAsync([Write(locationId, video, ResultKind.Video, "mp4")]);

        var settings = CreateSettings();
        var visual = CreateVisualService(settings);
        var vectors = new SqliteIntelligenceVectorStore(db.Database);
        var indexing = new VisualIndexingService(
            db.Store,
            visual,
            vectors,
            NullLogger<VisualIndexingService>.Instance);

        var indexed = await indexing.IndexVideoFrameBatchAsync(5);

        Assert.True(indexed.VectorsIndexed > 0, indexed.Message);
        var stats = await vectors.GetStatisticsAsync();
        Assert.Equal(1, stats.VideoFrames);
    }

    private static SigLipVisualEmbeddingService CreateVisualService(ISettingsService? settings = null) =>
        new(
            settings ?? CreateSettings(),
            NullLogger<SigLipVisualEmbeddingService>.Instance);

    private static MemorySettingsService CreateSettings() =>
        new(new NexusSettings
        {
            Intelligence =
            {
                Enabled = true,
                VisualSearch =
                {
                    Enabled = true,
                    ModelId = IntelligenceDefaults.SigLipModelId,
                    ModelPath = IntelligenceDefaults.DefaultSigLipDirectory,
                    MinimumSimilarity = 0.05,
                    MaxResults = 10,
                },
            },
        });

    private static string CreateSolidImage(string nameOrPath, Color color)
    {
        var path = Path.IsPathRooted(nameOrPath)
            ? nameOrPath
            : Path.Combine(Path.GetTempPath(), "nexus-tests", Guid.NewGuid().ToString("N"), nameOrPath + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new Bitmap(224, 224);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(color);
        }

        bitmap.Save(path, ImageFormat.Png);
        return path;
    }

    private static async Task<string> CreateVideoFixtureAsync(string path)
    {
        var ffmpeg = MediaToolchain.Ffmpeg.Path
            ?? throw new InvalidOperationException(
                "FFmpeg is required for the video-frame integration test. "
                + "Install it into " + MediaToolchain.ManagedDirectory + " or onto PATH.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            ArgumentList =
            {
                "-v",
                "error",
                "-y",
                "-f",
                "lavfi",
                "-i",
                "color=c=red:s=224x224:d=1",
                "-pix_fmt",
                "yuv420p",
                path,
            },
        }) ?? throw new InvalidOperationException("Could not start ffmpeg.exe.");

        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
        Assert.True(File.Exists(path), "Video fixture was not created.");
        return path;
    }


    private static IndexedFileWrite Write(
        long locationId,
        string path,
        ResultKind kind = ResultKind.Image,
        string extension = "png")
    {
        var info = new FileInfo(path);
        var modified = info.LastWriteTimeUtc;
        var file = new IndexedFile
        {
            LocationId = locationId,
            Path = path,
            Directory = Path.GetDirectoryName(path) ?? string.Empty,
            Name = Path.GetFileName(path),
            NameWithoutExtension = Path.GetFileNameWithoutExtension(path),
            Extension = extension,
            Kind = kind,
            IsDirectory = false,
            SizeBytes = info.Length,
            CreatedUtc = info.CreationTimeUtc,
            ModifiedUtc = modified,
            IndexedUtc = DateTimeOffset.UtcNow,
            State = IndexEntryState.MetadataOnly,
            Fingerprint = IndexedFile.BuildFingerprint(info.Length, modified),
        };

        return new IndexedFileWrite
        {
            File = file,
            SearchableName = file.Name + " " + file.NameWithoutExtension,
            SearchablePath = path,
            SearchableContent = null,
        };
    }

    private static double VectorNorm(float[] vector)
    {
        var sum = 0d;
        foreach (var value in vector)
        {
            sum += value * value;
        }

        return Math.Sqrt(sum);
    }

    private sealed class MemorySettingsService : ISettingsService
    {
        public MemorySettingsService(NexusSettings settings) => Current = settings;

        public NexusSettings Current { get; private set; }

        public IReadOnlyList<SettingsIssue> LoadIssues => [];

        public event EventHandler<SettingsChangedEventArgs>? Changed;

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default)
        {
            var previous = Current;
            Current = settings;
            Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
        {
            var clone = Current.Clone();
            edit(clone);
            return SaveAsync(clone, cancellationToken);
        }

        public Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default)
        {
            Current = new NexusSettings();
            return Task.CompletedTask;
        }
    }
}
