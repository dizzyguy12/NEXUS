// Measures NEXUS performance against a real SQLite index rather than estimating it.
//
// Everything here writes to a temporary database and deletes it afterwards; the user's
// own index is never touched. The numbers this prints are the numbers quoted in the
// release notes, so the tool exists to keep those honest.
//
//   dotnet run -c Release --project build/Nexus.Benchmarks -- --records 1000000

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Core.Media;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Search;
using Nexus.Intelligence.Embeddings;
using Nexus.Intelligence.Indexing;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Providers;
using Nexus.Intelligence.QueryInterpretation;
using Nexus.Intelligence.Runtime;
using Nexus.Intelligence.Speech;
using Nexus.Intelligence.VectorSearch;
using Nexus.Intelligence.Vision;
using Nexus.Providers.Local;
using Nexus.Storage;

var recordCount = ReadIntArgument(args, "--records", 250_000);
var queryRuns = ReadIntArgument(args, "--query-runs", 40);
var crawlFiles = ReadIntArgument(args, "--crawl-files", 20_000);
var outputPath = ReadStringArgument(args, "--output", null);
var includeAi = ReadSwitchArgument(args, "--include-ai");
var aiRuns = ReadIntArgument(args, "--ai-runs", 5);
var hybridVectorRecords = ReadIntArgument(args, "--hybrid-vector-records", 64);

var workspace = Path.Combine(Path.GetTempPath(), "nexus-benchmarks", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workspace);

Console.WriteLine("NEXUS performance benchmark");
Console.WriteLine(new string('-', 72));
Console.WriteLine($"records      : {recordCount:N0}");
Console.WriteLine($"query runs   : {queryRuns:N0} per query");
Console.WriteLine($"crawl files  : {crawlFiles:N0}");
Console.WriteLine($"AI runtime   : {(includeAi ? "enabled" : "disabled")} (--include-ai)");
Console.WriteLine($"workspace    : {workspace}");
Console.WriteLine();

var measurements = new List<Measurement>();

try
{
    var databasePath = Path.Combine(workspace, "index.db");
    var database = new NexusDatabase(NullLogger<NexusDatabase>.Instance, databasePath);
    var store = new SqliteIndexStore(database, NullLogger<SqliteIndexStore>.Instance);

    var initialize = Stopwatch.StartNew();
    await store.InitializeAsync();
    initialize.Stop();
    measurements.Add(new Measurement("Database open and migrate", initialize.Elapsed.TotalMilliseconds, "ms"));
    Console.WriteLine($"Database opened and migrated in {initialize.Elapsed.TotalMilliseconds:N0} ms");

    var locationId = await store.UpsertLocationAsync(new IndexedLocation
    {
        Path = @"C:\Benchmark",
        DisplayName = "Benchmark",
    });

    // ---- Seeding --------------------------------------------------------
    Console.Write($"Seeding {recordCount:N0} records");
    var seed = Stopwatch.StartNew();
    const int BatchSize = 5_000;
    var written = 0;

    for (var offset = 0; offset < recordCount; offset += BatchSize)
    {
        var batch = BuildBatch(locationId, offset, Math.Min(BatchSize, recordCount - offset));
        written += await store.UpsertFilesAsync(batch);

        if (offset % 50_000 == 0)
        {
            Console.Write('.');
        }
    }

    seed.Stop();
    Console.WriteLine();

    var perSecond = written / Math.Max(0.001, seed.Elapsed.TotalSeconds);
    measurements.Add(new Measurement("Index write throughput", perSecond, "records/s"));
    measurements.Add(new Measurement("Index write total", seed.Elapsed.TotalSeconds, "s"));
    Console.WriteLine($"Wrote {written:N0} records in {seed.Elapsed.TotalSeconds:N1}s ({perSecond:N0} records/s)");

    var optimize = Stopwatch.StartNew();
    await store.OptimizeAsync();
    optimize.Stop();
    measurements.Add(new Measurement("Index optimize", optimize.Elapsed.TotalSeconds, "s"));

    var statistics = await store.GetStatisticsAsync();
    measurements.Add(new Measurement("Database size", statistics.DatabaseBytes / (1024.0 * 1024.0), "MB"));
    measurements.Add(new Measurement("Indexed items", statistics.TotalItems, "items"));
    Console.WriteLine($"Database holds {statistics.TotalItems:N0} items in {statistics.DatabaseBytes / (1024.0 * 1024.0):N1} MB");
    Console.WriteLine();

    // ---- Query latency ---------------------------------------------------
    Console.WriteLine("Query latency (already-indexed content)");
    Console.WriteLine(new string('-', 72));

    var parser = new QueryParser();
    var midpoint = recordCount / 2;
    var exactName = $"{Corpus.Words[midpoint % Corpus.Words.Length]}-{Corpus.Words[(midpoint / 7) % Corpus.Words.Length]}-{midpoint}";

    var queries = new (string Label, string Text, SearchMode Mode)[]
    {
        ("exact filename", exactName, SearchMode.All),
        ("filename prefix", exactName[..Math.Min(exactName.Length, 14)], SearchMode.All),
        ("single token", "shader", SearchMode.All),
        ("two tokens", "shader texture", SearchMode.All),
        ("extension filter", "ext:cs shader", SearchMode.Code),
        ("kind filter", "type:image texture", SearchMode.Media),
        ("content match", "configuration handling", SearchMode.All),
        ("typo tolerance", "shadre textrue", SearchMode.All),
        ("no match", "zzzzz-nothing-matches-this-zzzzz", SearchMode.All),
        ("worst case: every row", "entry", SearchMode.All),
    };

    foreach (var (label, text, mode) in queries)
    {
        var parsed = parser.Parse(text);
        var samples = new List<double>(queryRuns);

        // One warm-up run so the first sample is not paying for query planning.
        _ = await store.SearchAsync(parsed, mode, 100);

        for (var run = 0; run < queryRuns; run++)
        {
            var stopwatch = Stopwatch.StartNew();
            var matches = await store.SearchAsync(parsed, mode, 100);
            stopwatch.Stop();
            samples.Add(stopwatch.Elapsed.TotalMilliseconds);

            if (run == 0)
            {
                Console.Write($"  {label,-18} {matches.Count,4} hits  ");
            }
        }

        samples.Sort();
        var median = samples[samples.Count / 2];
        var p95 = samples[(int)(samples.Count * 0.95)];
        Console.WriteLine($"median {median,7:N2} ms   p95 {p95,7:N2} ms");

        measurements.Add(new Measurement($"Query median: {label}", median, "ms"));
        measurements.Add(new Measurement($"Query p95: {label}", p95, "ms"));
    }

    Console.WriteLine();

    if (includeAi)
    {
        try
        {
            await RunOptionalAiBenchmarksAsync(
                database,
                store,
                locationId,
                parser,
                Math.Max(1, aiRuns),
                Math.Max(1, hybridVectorRecords),
                workspace,
                measurements);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The optional AI section must never cost us the deterministic measurements
            // that were already taken. Report it and carry on.
            Console.WriteLine($"  AI benchmarks stopped early: {ex.Message}");
            measurements.Add(new Measurement("AI benchmark completed", 0, "bool"));
        }

        Console.WriteLine();
    }

    // ---- Crawl throughput ------------------------------------------------
    Console.WriteLine($"Crawling {crawlFiles:N0} real files on disk");
    Console.WriteLine(new string('-', 72));

    var crawlRoot = Path.Combine(workspace, "tree");
    var created = CreateFileTree(crawlRoot, crawlFiles);
    Console.WriteLine($"  created {created:N0} files across {Math.Max(1, created / 200):N0} directories");

    var crawlDatabase = new NexusDatabase(
        NullLogger<NexusDatabase>.Instance, Path.Combine(workspace, "crawl.db"));
    var crawlStore = new SqliteIndexStore(crawlDatabase, NullLogger<SqliteIndexStore>.Instance);
    await crawlStore.InitializeAsync();

    var crawlLocationId = await crawlStore.UpsertLocationAsync(new IndexedLocation
    {
        Path = crawlRoot,
        DisplayName = "Tree",
    });

    var settings = new Nexus.Core.Settings.IndexSettings
    {
        IndexFileContent = true,
        IndexArchiveContents = false,
        Mode = Nexus.Core.Settings.IndexingMode.Fast,
    };

    var crawler = new Nexus.Indexing.FileCrawler(
        crawlStore,
        new Nexus.Indexing.TextExtractor(NullLogger<Nexus.Indexing.TextExtractor>.Instance),
        new Nexus.Indexing.TesseractOcrEngine(NullLogger<Nexus.Indexing.TesseractOcrEngine>.Instance),
        NullLogger<Nexus.Indexing.FileCrawler>.Instance);

    var firstPass = Stopwatch.StartNew();
    var summary = await crawler.CrawlAsync(
        new IndexedLocation { Id = crawlLocationId, Path = crawlRoot, DisplayName = "Tree" },
        settings,
        new Nexus.Indexing.ExclusionMatcher(Nexus.Core.Settings.IndexSettings.DefaultExclusions),
        DateTimeOffset.UtcNow,
        _ => Task.CompletedTask,
        CancellationToken.None);
    firstPass.Stop();

    var crawlRate = summary.Discovered / Math.Max(0.001, firstPass.Elapsed.TotalSeconds);
    Console.WriteLine($"  first pass : {summary.Discovered:N0} discovered, {summary.Written:N0} written in {firstPass.Elapsed.TotalSeconds:N1}s ({crawlRate:N0} files/s)");
    measurements.Add(new Measurement("Crawl throughput (first pass)", crawlRate, "files/s"));

    // The second pass is the one that matters day to day: nothing changed, so almost
    // everything should be recognised as current and skipped.
    var secondPass = Stopwatch.StartNew();
    var repeat = await crawler.CrawlAsync(
        new IndexedLocation { Id = crawlLocationId, Path = crawlRoot, DisplayName = "Tree" },
        settings,
        new Nexus.Indexing.ExclusionMatcher(Nexus.Core.Settings.IndexSettings.DefaultExclusions),
        DateTimeOffset.UtcNow,
        _ => Task.CompletedTask,
        CancellationToken.None);
    secondPass.Stop();

    var rescanRate = repeat.Discovered / Math.Max(0.001, secondPass.Elapsed.TotalSeconds);
    Console.WriteLine($"  re-scan    : {repeat.Written:N0} rewritten of {repeat.Discovered:N0} in {secondPass.Elapsed.TotalSeconds:N1}s ({rescanRate:N0} files/s)");
    measurements.Add(new Measurement("Re-scan throughput (unchanged tree)", rescanRate, "files/s"));
    measurements.Add(new Measurement("Re-scan rewrites", repeat.Written, "records"));

    crawlDatabase.Dispose();
    database.Dispose();

    // ---- Memory ----------------------------------------------------------
    var process = Process.GetCurrentProcess();
    process.Refresh();
    var workingSet = process.PeakWorkingSet64 / (1024.0 * 1024.0);
    measurements.Add(new Measurement("Peak working set", workingSet, "MB"));

    Console.WriteLine();
    Console.WriteLine($"Peak working set: {workingSet:N0} MB");
}
finally
{
    TryDelete(workspace);
}

if (outputPath is { Length: > 0 })
{
    var report = new
    {
        product = "NEXUS",
        capturedUtc = DateTimeOffset.UtcNow,
        machine = new
        {
            processors = Environment.ProcessorCount,
            os = Environment.OSVersion.VersionString,
            dotnet = Environment.Version.ToString(),
        },
        parameters = new { records = recordCount, queryRuns, crawlFiles, includeAi, aiRuns, hybridVectorRecords },
        measurements = measurements.Select(m => new { m.Name, m.Value, m.Unit }),
    };

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
    await File.WriteAllTextAsync(
        outputPath,
        JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"Wrote {outputPath}");
}

return 0;

// ---------------------------------------------------------------------------

static async Task RunOptionalAiBenchmarksAsync(
    NexusDatabase database,
    SqliteIndexStore store,
    long locationId,
    QueryParser parser,
    int runs,
    int hybridVectorRecords,
    string workspace,
    List<Measurement> measurements)
{
    Console.WriteLine("Optional local AI benchmarks");
    Console.WriteLine(new string('-', 72));

    var http = new BasicHttpClientFactory();
    var ollama = new OllamaRuntime(http, NullLogger<OllamaRuntime>.Instance);
    OllamaHealth? health = null;
    try
    {
        health = await ollama.CheckHealthAsync(CancellationToken.None);
        Console.WriteLine($"  Ollama      : {health.Message}");
        measurements.Add(new Measurement("Ollama reachable", health.ServiceReachable ? 1 : 0, "bool"));
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
    {
        Console.WriteLine($"  Ollama      : unavailable ({ex.Message})");
        measurements.Add(new Measurement("Ollama reachable", 0, "bool"));
    }

    OllamaTextEmbeddingService? embeddings = null;
    if (health?.Models.ContainsKey(IntelligenceDefaults.SemanticEmbeddingModel) == true)
    {
        embeddings = new OllamaTextEmbeddingService(ollama);
        await BenchmarkQwenEmbeddingAsync(embeddings, runs, measurements);
        await BenchmarkHybridSearchAsync(
            database,
            store,
            locationId,
            parser,
            ollama,
            embeddings,
            Math.Max(4, hybridVectorRecords),
            runs,
            measurements);
    }
    else
    {
        Console.WriteLine($"  Qwen embed  : {IntelligenceDefaults.SemanticEmbeddingModel} not available");
        measurements.Add(new Measurement("Qwen embedding available", 0, "bool"));
    }

    if (health?.Models.ContainsKey(IntelligenceDefaults.QueryInterpreterModel) == true)
    {
        await BenchmarkQwenGenerationAsync(ollama, runs, measurements);
    }
    else
    {
        Console.WriteLine($"  Qwen 4B     : {IntelligenceDefaults.QueryInterpreterModel} not available");
        measurements.Add(new Measurement("Qwen 4B available", 0, "bool"));
    }

    await BenchmarkSigLipAsync(database, store, locationId, workspace, runs, measurements);
    await BenchmarkWhisperAsync(workspace, runs, measurements);
}

static async Task BenchmarkQwenEmbeddingAsync(
    OllamaTextEmbeddingService embeddings,
    int runs,
    List<Measurement> measurements)
{
    _ = await embeddings.EmbedAsync("nexus embedding warmup", CancellationToken.None);

    var samples = new List<double>();
    for (var i = 0; i < runs; i++)
    {
        var stopwatch = Stopwatch.StartNew();
        var vector = await embeddings.EmbedAsync(
            "nexus release benchmark semantic query " + i.ToString(CultureInfo.InvariantCulture),
            CancellationToken.None);
        stopwatch.Stop();
        if (vector.Length == 0)
        {
            throw new InvalidDataException("Qwen embedding returned an empty vector.");
        }

        samples.Add(stopwatch.Elapsed.TotalMilliseconds);
    }

    var batchSize = Math.Max(16, runs * 8);
    var batch = Enumerable.Range(0, batchSize)
        .Select(i => "NEXUS batch embedding document " + i.ToString(CultureInfo.InvariantCulture))
        .ToList();
    var batchStopwatch = Stopwatch.StartNew();
    var vectors = await embeddings.EmbedBatchAsync(batch, CancellationToken.None);
    batchStopwatch.Stop();
    if (vectors.Count != batch.Count)
    {
        throw new InvalidDataException("Qwen embedding batch returned the wrong number of vectors.");
    }

    var throughput = batch.Count / Math.Max(0.001, batchStopwatch.Elapsed.TotalSeconds);
    measurements.Add(new Measurement("Qwen embedding available", 1, "bool"));
    measurements.Add(new Measurement("Qwen embedding single median", Median(samples), "ms"));
    measurements.Add(new Measurement("Qwen embedding single p95", Percentile(samples, 0.95), "ms"));
    measurements.Add(new Measurement("Qwen embedding batch throughput", throughput, "texts/s"));
    measurements.Add(new Measurement("Qwen embedding dimension", vectors[0].Length, "dimensions"));
    Console.WriteLine($"  Qwen embed  : median {Median(samples):N2} ms, p95 {Percentile(samples, 0.95):N2} ms, {throughput:N2} texts/s");
}

static async Task BenchmarkQwenGenerationAsync(
    OllamaRuntime ollama,
    int runs,
    List<Measurement> measurements)
{
    var samples = new List<double>();
    var prompt = """
        Convert this request into compact JSON fields for a desktop search app:
        show Python files modified yesterday
        """;

    for (var i = 0; i < runs; i++)
    {
        var stopwatch = Stopwatch.StartNew();
        var generated = await ollama.GenerateAsync(
            IntelligenceDefaults.QueryInterpreterModel,
            prompt,
            "json",
            TimeSpan.FromSeconds(90),
            CancellationToken.None);
        stopwatch.Stop();
        if (string.IsNullOrWhiteSpace(generated))
        {
            throw new InvalidDataException("Qwen 4B returned an empty response.");
        }

        samples.Add(stopwatch.Elapsed.TotalMilliseconds);
    }

    measurements.Add(new Measurement("Qwen 4B available", 1, "bool"));
    measurements.Add(new Measurement("Qwen 4B query interpretation median", Median(samples), "ms"));
    measurements.Add(new Measurement("Qwen 4B query interpretation p95", Percentile(samples, 0.95), "ms"));
    Console.WriteLine($"  Qwen 4B     : median {Median(samples):N2} ms, p95 {Percentile(samples, 0.95):N2} ms");
}

static async Task BenchmarkHybridSearchAsync(
    NexusDatabase database,
    SqliteIndexStore store,
    long locationId,
    QueryParser parser,
    IOllamaRuntime ollama,
    OllamaTextEmbeddingService embeddings,
    int vectorRecords,
    int runs,
    List<Measurement> measurements)
{
    var writes = BuildHybridBatch(locationId, vectorRecords);
    await store.UpsertFilesAsync(writes);

    var texts = writes.Select(w => w.SearchableContent ?? w.SearchableName).ToList();
    var vectors = await embeddings.EmbedBatchAsync(texts, CancellationToken.None);
    var chunks = writes.Select((write, i) => (
        Chunk: new SemanticChunk(
            "file",
            write.File.Path,
            null,
            write.File.Path,
            write.File.Name,
            write.File.Kind,
            write.File.Extension,
            write.File.ProjectId,
            ProjectName: null,
            write.File.ModifiedUtc.ToUnixTimeMilliseconds(),
            write.File.SizeBytes,
            "text/plain",
            ChunkId: 0,
            texts[i],
            StartLine: null,
            EndLine: null,
            Page: null,
            TimestampStartMs: null,
            TimestampEndMs: null,
            write.File.Fingerprint,
            "benchmark-v1"),
        Embedding: vectors[i]))
        .ToList();

    var vectorStore = new SqliteIntelligenceVectorStore(database);
    await vectorStore.UpsertAsync(
        "semantic",
        embeddings.ModelId,
        embeddings.ModelVersion,
        chunks,
        CancellationToken.None);

    var settings = BenchmarkSettings.SemanticEnabled();
    var hybridRanker = new EmbeddingSemanticRanker(
        settings,
        embeddings,
        vectorStore,
        NullLogger<EmbeddingSemanticRanker>.Instance);
    // The shipped hybrid pipeline is three parts: the lexical provider finds exact,
    // prefix and full-text matches, the semantic provider retrieves by meaning, and the
    // ranker blends the two. Measuring only the ranker would leave out retrieval, which
    // is where most of the time goes.
    var local = new LocalSearchProvider(store, NullLogger<LocalSearchProvider>.Instance);
    var semanticIndexing = new SemanticIndexingService(
        settings,
        ollama,
        embeddings,
        new SqliteSemanticTextSource(database),
        new SemanticChunker(),
        vectorStore,
        NullLogger<SemanticIndexingService>.Instance);
    var semantic = new SemanticSearchProvider(
        settings,
        semanticIndexing,
        embeddings,
        vectorStore,
        NullLogger<SemanticSearchProvider>.Instance);

    var orchestrator = new SearchOrchestrator(
        new ISearchProvider[] { local, semantic },
        new RelevanceRanker(),
        hybridRanker,
        NullLogger<SearchOrchestrator>.Instance);

    var exactResponse = await orchestrator.SearchOnceAsync(new SearchRequest
    {
        Query = parser.Parse("nexus-hybrid-exact"),
        Mode = SearchMode.All,
        MaxResultsPerProvider = 50,
        MaxTotalResults = 50,
        ProviderTimeout = TimeSpan.FromSeconds(20),
    }, CancellationToken.None);

    var exactTop = exactResponse.Results.FirstOrDefault()?.Location;
    if (!string.Equals(exactTop, @"C:\Benchmark\hybrid\nexus-hybrid-exact.txt", StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidDataException("Hybrid ranking did not keep the exact filename result first.");
    }

    var samples = new List<double>();
    for (var i = 0; i < runs; i++)
    {
        var stopwatch = Stopwatch.StartNew();
        var response = await orchestrator.SearchOnceAsync(new SearchRequest
        {
            Query = parser.Parse("slow player after releasing the web"),
            Mode = SearchMode.All,
            MaxResultsPerProvider = 50,
            MaxTotalResults = 50,
            ProviderTimeout = TimeSpan.FromSeconds(20),
        }, CancellationToken.None);
        stopwatch.Stop();
        if (response.Results.Count == 0)
        {
            throw new InvalidDataException("Hybrid benchmark returned no results.");
        }

        samples.Add(stopwatch.Elapsed.TotalMilliseconds);
    }

    measurements.Add(new Measurement("Hybrid exact ranking preserved", 1, "bool"));
    measurements.Add(new Measurement("Hybrid search median", Median(samples), "ms"));
    measurements.Add(new Measurement("Hybrid search p95", Percentile(samples, 0.95), "ms"));
    measurements.Add(new Measurement("Hybrid vector records", vectorRecords, "records"));
    Console.WriteLine($"  Hybrid      : median {Median(samples):N2} ms, p95 {Percentile(samples, 0.95):N2} ms over {vectorRecords:N0} vectors");
}

static async Task BenchmarkSigLipAsync(
    NexusDatabase database,
    SqliteIndexStore store,
    long locationId,
    string workspace,
    int runs,
    List<Measurement> measurements)
{
    var settings = BenchmarkSettings.VisualEnabled();
    await settings.LoadAsync();
    using var visual = new SigLipVisualEmbeddingService(settings, NullLogger<SigLipVisualEmbeddingService>.Instance);
    var status = await visual.GetStatusAsync(CancellationToken.None);
    if (status.State != IntelligenceRuntimeState.Ready)
    {
        Console.WriteLine($"  SigLIP      : unavailable ({status.Message})");
        measurements.Add(new Measurement("SigLIP available", 0, "bool"));
        return;
    }

    var images = CreateBenchmarkImages(Path.Combine(workspace, "images"), Math.Max(3, runs));
    _ = await visual.EmbedImageAsync(images[0], CancellationToken.None);

    var samples = new List<double>();
    foreach (var image in images.Take(runs))
    {
        var stopwatch = Stopwatch.StartNew();
        var vector = await visual.EmbedImageAsync(image, CancellationToken.None);
        stopwatch.Stop();
        if (vector.Length == 0)
        {
            throw new InvalidDataException("SigLIP returned an empty image vector.");
        }

        samples.Add(stopwatch.Elapsed.TotalMilliseconds);
    }

    var batchStopwatch = Stopwatch.StartNew();
    foreach (var image in images)
    {
        _ = await visual.EmbedImageAsync(image, CancellationToken.None);
    }

    batchStopwatch.Stop();
    var imagesPerSecond = images.Count / Math.Max(0.001, batchStopwatch.Elapsed.TotalSeconds);

    measurements.Add(new Measurement("SigLIP available", 1, "bool"));
    measurements.Add(new Measurement("SigLIP image median", Median(samples), "ms"));
    measurements.Add(new Measurement("SigLIP image p95", Percentile(samples, 0.95), "ms"));
    measurements.Add(new Measurement("SigLIP batch throughput", imagesPerSecond, "images/s"));
    Console.WriteLine($"  SigLIP      : median {Median(samples):N2} ms, p95 {Percentile(samples, 0.95):N2} ms, {imagesPerSecond:N2} images/s");

    if (MediaToolchain.Ffmpeg.Path is not { Length: > 0 } ffmpeg)
    {
        Console.WriteLine("  Video frames: FFmpeg unavailable");
        measurements.Add(new Measurement("Video frame benchmark available", 0, "bool"));
        return;
    }

    var video = await CreateBenchmarkVideoAsync(ffmpeg, workspace);
    if (video is null)
    {
        Console.WriteLine("  Video frames: could not create synthetic video fixture");
        measurements.Add(new Measurement("Video frame benchmark available", 0, "bool"));
        return;
    }

    var now = DateTimeOffset.UtcNow;
    await store.UpsertFilesAsync(
    [
        new IndexedFileWrite
        {
            File = new IndexedFile
            {
                LocationId = locationId,
                Path = video,
                Directory = Path.GetDirectoryName(video) ?? workspace,
                Name = Path.GetFileName(video),
                NameWithoutExtension = Path.GetFileNameWithoutExtension(video),
                Extension = "mp4",
                Kind = ResultKind.Video,
                IsDirectory = false,
                SizeBytes = new FileInfo(video).Length,
                CreatedUtc = now,
                ModifiedUtc = now,
                IndexedUtc = now,
                State = IndexEntryState.MetadataOnly,
                Fingerprint = IndexedFile.BuildFingerprint(new FileInfo(video).Length, now),
            },
            SearchableName = "nexus benchmark video",
            SearchablePath = video,
        },
    ]);

    var indexing = new VisualIndexingService(
        store,
        visual,
        new SqliteIntelligenceVectorStore(database),
        NullLogger<VisualIndexingService>.Instance);
    var videoStopwatch = Stopwatch.StartNew();
    var indexed = await indexing.IndexVideoFrameBatchAsync(1, CancellationToken.None);
    videoStopwatch.Stop();

    measurements.Add(new Measurement("Video frame benchmark available", indexed.VectorsIndexed > 0 ? 1 : 0, "bool"));
    measurements.Add(new Measurement("Video sampled-frame processing", videoStopwatch.Elapsed.TotalMilliseconds, "ms"));
    measurements.Add(new Measurement("Video sampled frames indexed", indexed.VectorsIndexed, "frames"));
    Console.WriteLine($"  Video frames: {indexed.VectorsIndexed:N0} frame(s) in {videoStopwatch.Elapsed.TotalMilliseconds:N2} ms");
}

static async Task BenchmarkWhisperAsync(
    string workspace,
    int runs,
    List<Measurement> measurements)
{
    var settings = BenchmarkSettings.SpeechEnabled();
    await settings.LoadAsync();
    using var speech = new WhisperSpeechTranscriptionService(settings, NullLogger<WhisperSpeechTranscriptionService>.Instance);
    var status = await speech.GetStatusAsync(CancellationToken.None);
    if (status.State != IntelligenceRuntimeState.Ready)
    {
        Console.WriteLine($"  Whisper     : unavailable ({status.Message})");
        measurements.Add(new Measurement("Whisper available", 0, "bool"));
        return;
    }

    var audioSeconds = Math.Max(2, Math.Min(10, runs + 1));
    var audio = WriteToneWav(Path.Combine(workspace, "whisper-benchmark.wav"), TimeSpan.FromSeconds(audioSeconds));
    var samples = new List<double>();
    var segmentCount = 0;

    for (var i = 0; i < runs; i++)
    {
        var stopwatch = Stopwatch.StartNew();
        var segments = await speech.TranscribeAsync(audio, "benchmark-" + i.ToString(CultureInfo.InvariantCulture), CancellationToken.None);
        stopwatch.Stop();
        segmentCount += segments.Count;
        samples.Add(stopwatch.Elapsed.TotalMilliseconds);
    }

    var median = Median(samples);
    var p95 = Percentile(samples, 0.95);
    measurements.Add(new Measurement("Whisper available", 1, "bool"));
    measurements.Add(new Measurement("Whisper audio length", audioSeconds, "s"));
    measurements.Add(new Measurement("Whisper transcription median", median, "ms"));
    measurements.Add(new Measurement("Whisper transcription p95", p95, "ms"));
    measurements.Add(new Measurement("Whisper real-time factor median", (median / 1000.0) / audioSeconds, "x"));
    measurements.Add(new Measurement("Whisper transcript segments", segmentCount, "segments"));
    Console.WriteLine($"  Whisper     : {audioSeconds:N0}s audio, median {median:N2} ms, p95 {p95:N2} ms, RTF {(median / 1000.0) / audioSeconds:N2}");
}

static IReadOnlyList<IndexedFileWrite> BuildHybridBatch(long locationId, int count)
{
    var now = DateTimeOffset.UtcNow;
    var writes = new List<IndexedFileWrite>
    {
        CreateHybridWrite(
            locationId,
            @"C:\Benchmark\hybrid\nexus-hybrid-exact.txt",
            "nexus hybrid exact",
            "The exact filename target must remain first even when semantic ranking is active.",
            now),
        CreateHybridWrite(
            locationId,
            @"C:\Benchmark\hybrid\movement-notes.txt",
            "movement notes",
            "Reduce the player's velocity after they let go of the traversal web.",
            now),
    };

    for (var i = writes.Count; i < count; i++)
    {
        writes.Add(CreateHybridWrite(
            locationId,
            $@"C:\Benchmark\hybrid\semantic-fixture-{i}.txt",
            "semantic fixture " + i.ToString(CultureInfo.InvariantCulture),
            "Benchmark corpus entry about indexing, ranking, previews, and local files " + i.ToString(CultureInfo.InvariantCulture) + ".",
            now.AddMinutes(-i)));
    }

    return writes;
}

static IndexedFileWrite CreateHybridWrite(
    long locationId,
    string path,
    string nameText,
    string content,
    DateTimeOffset modified)
{
    var name = Path.GetFileName(path);
    var file = new IndexedFile
    {
        LocationId = locationId,
        Path = path,
        Directory = Path.GetDirectoryName(path) ?? string.Empty,
        Name = name,
        NameWithoutExtension = Path.GetFileNameWithoutExtension(name),
        Extension = Path.GetExtension(name).TrimStart('.'),
        Kind = ResultKind.Document,
        IsDirectory = false,
        SizeBytes = content.Length,
        CreatedUtc = modified,
        ModifiedUtc = modified,
        IndexedUtc = DateTimeOffset.UtcNow,
        State = IndexEntryState.ContentIndexed,
        Fingerprint = IndexedFile.BuildFingerprint(content.Length, modified),
    };

    return new IndexedFileWrite
    {
        File = file,
        SearchableName = nameText + " " + name,
        SearchablePath = path,
        SearchableContent = content,
    };
}

static IReadOnlyList<string> CreateBenchmarkImages(string directory, int count)
{
    Directory.CreateDirectory(directory);
    var paths = new List<string>();
    for (var i = 0; i < count; i++)
    {
        var path = Path.Combine(directory, "image-" + i.ToString(CultureInfo.InvariantCulture) + ".png");
        using var bitmap = new Bitmap(256, 256);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(240, 245 - (i % 80), 250));
        using var brush = new SolidBrush(Color.FromArgb(40 + (i * 25) % 200, 100 + (i * 13) % 120, 180 - (i * 17) % 120));
        graphics.FillEllipse(brush, 24 + (i % 20), 32, 180, 180);
        using var pen = new Pen(Color.FromArgb(32, 32, 32), 4);
        graphics.DrawRectangle(pen, 30, 30, 190, 190);
        bitmap.Save(path, ImageFormat.Png);
        paths.Add(path);
    }

    return paths;
}

static async Task<string?> CreateBenchmarkVideoAsync(string ffmpeg, string workspace)
{
    var path = Path.Combine(workspace, "video-benchmark.mp4");
    var info = new ProcessStartInfo
    {
        FileName = ffmpeg,
        UseShellExecute = false,
        RedirectStandardError = true,
        RedirectStandardOutput = true,
        CreateNoWindow = true,
    };
    foreach (var argument in new[]
    {
        "-v", "error",
        "-y",
        "-f", "lavfi",
        "-i", "testsrc=duration=2:size=320x240:rate=2",
        "-pix_fmt", "yuv420p",
        path,
    })
    {
        info.ArgumentList.Add(argument);
    }

    using var process = Process.Start(info);
    if (process is null)
    {
        return null;
    }

    var error = await process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    return process.ExitCode == 0 && File.Exists(path) && new FileInfo(path).Length > 0
        ? path
        : null;
}

static string WriteToneWav(string path, TimeSpan duration)
{
    const int sampleRate = 16_000;
    const short channels = 1;
    const short bitsPerSample = 16;
    var sampleCount = (int)(sampleRate * duration.TotalSeconds);
    var dataBytes = sampleCount * channels * (bitsPerSample / 8);

    using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
    using var writer = new BinaryWriter(stream, Encoding.ASCII);
    writer.Write(Encoding.ASCII.GetBytes("RIFF"));
    writer.Write(36 + dataBytes);
    writer.Write(Encoding.ASCII.GetBytes("WAVE"));
    writer.Write(Encoding.ASCII.GetBytes("fmt "));
    writer.Write(16);
    writer.Write((short)1);
    writer.Write(channels);
    writer.Write(sampleRate);
    writer.Write(sampleRate * channels * (bitsPerSample / 8));
    writer.Write((short)(channels * (bitsPerSample / 8)));
    writer.Write(bitsPerSample);
    writer.Write(Encoding.ASCII.GetBytes("data"));
    writer.Write(dataBytes);

    for (var i = 0; i < sampleCount; i++)
    {
        var t = i / (double)sampleRate;
        var sample = (short)(Math.Sin(2 * Math.PI * 440 * t) * short.MaxValue * 0.2);
        writer.Write(sample);
    }

    return path;
}

static double Median(IReadOnlyList<double> values)
{
    if (values.Count == 0)
    {
        return 0;
    }

    var sorted = values.OrderBy(v => v).ToList();
    return sorted[sorted.Count / 2];
}

static double Percentile(IReadOnlyList<double> values, double percentile)
{
    if (values.Count == 0)
    {
        return 0;
    }

    var sorted = values.OrderBy(v => v).ToList();
    var index = Math.Clamp((int)Math.Ceiling(sorted.Count * percentile) - 1, 0, sorted.Count - 1);
    return sorted[index];
}

static IReadOnlyList<IndexedFileWrite> BuildBatch(long locationId, int offset, int count)
{
    var writes = new List<IndexedFileWrite>(count);
    var now = DateTimeOffset.UtcNow;

    for (var i = 0; i < count; i++)
    {
        var index = offset + i;
        (string Extension, ResultKind Kind) shape = (index % 5) switch
        {
            0 => ("cs", ResultKind.Code),
            1 => ("md", ResultKind.Document),
            2 => ("png", ResultKind.Image),
            3 => ("json", ResultKind.Data),
            _ => ("txt", ResultKind.Document),
        };

        var extension = shape.Extension;
        var kind = shape.Kind;

        // Deterministic pseudo-random word choice, so a run is reproducible.
        var wordA = Corpus.Words[index % Corpus.Words.Length];
        var wordB = Corpus.Words[(index / 7) % Corpus.Words.Length];
        var wordC = Corpus.Words[(index / 53) % Corpus.Words.Length];

        var directory = $@"C:\Benchmark\{wordC}-{index / 4000}\{wordB}-{index / 200}";
        var name = $"{wordA}-{wordB}-{index}.{extension}";
        var path = Path.Combine(directory, name);

        var file = new IndexedFile
        {
            LocationId = locationId,
            Path = path,
            Directory = directory,
            Name = name,
            NameWithoutExtension = Path.GetFileNameWithoutExtension(name),
            Extension = extension,
            Kind = kind,
            IsDirectory = false,
            SizeBytes = 1024 + (index % 8192),
            CreatedUtc = now.AddMinutes(-index),
            ModifiedUtc = now.AddMinutes(-index),
            IndexedUtc = now,
            State = IndexEntryState.ContentIndexed,
            Fingerprint = IndexedFile.BuildFingerprint(1024 + (index % 8192), now.AddMinutes(-index)),
        };

        writes.Add(new IndexedFileWrite
        {
            File = file,
            SearchableName = $"{name} {wordA} {wordB} {index}",
            SearchablePath = path,
            SearchableContent = index % 4 == 0
                ? $"{wordC} {wordA} notes for entry {index}. "
                    + $"This file covers {wordB} handling and its {wordC} configuration."
                : null,
        });
    }

    return writes;
}

static int CreateFileTree(string root, int fileCount)
{
    Directory.CreateDirectory(root);
    var created = 0;

    for (var i = 0; i < fileCount; i++)
    {
        var directory = Path.Combine(root, $"module-{i / 200}", $"section-{i / 20}");
        Directory.CreateDirectory(directory);

        var path = Path.Combine(directory, $"tree-file-{i}.txt");
        File.WriteAllText(
            path,
            $"NEXUS benchmark file {i}. Module {i / 200}. Deterministic ranking pipeline sample content.");
        created++;
    }

    return created;
}

static void TryDelete(string directory)
{
    try
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
    catch (IOException)
    {
        Console.WriteLine($"Note: could not remove {directory}; the OS will reclaim it.");
    }
}

static bool ReadSwitchArgument(string[] args, string name) =>
    Array.Exists(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

static int ReadIntArgument(string[] args, string name, int fallback)
{
    var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
    return index >= 0 && index + 1 < args.Length
        && int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        ? value
        : fallback;
}

static string? ReadStringArgument(string[] args, string name, string? fallback)
{
    var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
}


/// <summary>
/// The word list the synthetic corpus is built from.
///
/// A real filesystem does not repeat the same words in every file. Drawing names from a
/// vocabulary means a common term matches a few per cent of the index rather than all of
/// it, which is what makes the query timings meaningful rather than a measure of one
/// pathological corpus.
/// </summary>
internal static class Corpus
{
    /// <summary>Words used to build synthetic file and directory names.</summary>
    public static readonly string[] Words =
    [
    "render", "shader", "texture", "material", "mesh", "rig", "anim", "camera", "light",
    "audio", "mixer", "track", "scene", "level", "terrain", "foliage", "particle",
    "physics", "collider", "navmesh", "pathfind", "inventory", "quest", "dialogue",
    "controller", "input", "binding", "settings", "profile", "session", "network",
    "packet", "socket", "protocol", "serializer", "parser", "lexer", "compiler", "linker",
    "cache", "index", "query", "schema", "migration", "backup", "restore", "export",
    "import", "report", "invoice", "ledger", "budget", "forecast", "roadmap", "spec",
    "design", "review", "retro", "standup", "release", "hotfix", "patch", "changelog",
    "readme", "license", "notice", "contract", "proposal", "estimate", "timesheet",
    "screenshot", "thumbnail", "banner", "icon", "logo", "wallpaper", "portrait",
    "landscape", "macro", "closeup", "panorama", "timelapse", "interview", "podcast",
    "lecture", "tutorial", "demo", "sample", "fixture", "mock", "harness", "runner",
    "benchmark", "profiler", "tracer", "logger", "monitor", "dashboard", "widget",
];
}

/// <summary>
/// Hands out plain clients for the local Ollama service. The benchmark has no DI
/// container, and Ollama is on loopback, so there is nothing to pool or configure.
/// </summary>
internal sealed class BasicHttpClientFactory : IHttpClientFactory
{
    /// <inheritdoc />
    public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromMinutes(5) };
}

/// <summary>
/// In-memory settings for the benchmark.
///
/// Each factory turns on exactly one intelligence module, so a benchmark measures the
/// path it names and nothing else. Nothing is read from or written to the user's real
/// configuration.
/// </summary>
internal sealed class BenchmarkSettings : ISettingsService
{
    private BenchmarkSettings(NexusSettings settings) => Current = settings;

    /// <inheritdoc />
    public NexusSettings Current { get; private set; }

    /// <inheritdoc />
    public IReadOnlyList<SettingsIssue> LoadIssues => [];

    /// <inheritdoc />
    public event EventHandler<SettingsChangedEventArgs>? Changed;

    /// <summary>Settings with only semantic search enabled.</summary>
    public static BenchmarkSettings SemanticEnabled() => Build(settings =>
    {
        settings.Intelligence.SemanticSearch.Enabled = true;
        settings.Intelligence.SemanticSearch.ModelId = IntelligenceDefaults.SemanticModelId;
        settings.Intelligence.SemanticSearch.ModelName = IntelligenceDefaults.SemanticEmbeddingModel;
        settings.Intelligence.SemanticSearch.MinimumSimilarity = 0.30;
        settings.Intelligence.SemanticSearch.MaxResults = 40;
    });

    /// <summary>Settings with only visual search enabled.</summary>
    public static BenchmarkSettings VisualEnabled() => Build(settings =>
    {
        settings.Intelligence.VisualSearch.Enabled = true;
        settings.Intelligence.VisualSearch.ModelId = IntelligenceDefaults.SigLipModelId;
        settings.Intelligence.VisualSearch.ModelPath = IntelligenceDefaults.DefaultSigLipDirectory;
    });

    /// <summary>Settings with only speech transcription enabled.</summary>
    public static BenchmarkSettings SpeechEnabled() => Build(settings =>
    {
        settings.Intelligence.SpeechTranscription.Enabled = true;
        settings.Intelligence.SpeechTranscription.ModelId = IntelligenceDefaults.WhisperModelId;
        settings.Intelligence.SpeechTranscription.ModelPath = IntelligenceDefaults.DefaultWhisperModelFile;
    });

    /// <summary>Settings with only natural-language query interpretation enabled.</summary>
    public static BenchmarkSettings QueryInterpreterEnabled() => Build(settings =>
    {
        settings.Intelligence.QueryInterpreter.Enabled = true;
        settings.Intelligence.QueryInterpreter.ModelId = IntelligenceDefaults.QueryInterpreterModelId;
        settings.Intelligence.QueryInterpreter.ModelName = IntelligenceDefaults.QueryInterpreterModel;
    });

    /// <inheritdoc />
    public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default)
    {
        var previous = Current;
        Current = settings;
        Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
    {
        var previous = Current.Clone();
        edit(Current);
        Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default)
    {
        Current = new NexusSettings();
        return Task.CompletedTask;
    }

    private static BenchmarkSettings Build(Action<NexusSettings> configure)
    {
        var settings = new NexusSettings();
        settings.Intelligence.Enabled = true;
        configure(settings);
        return new BenchmarkSettings(settings);
    }
}

/// <summary>One recorded measurement.</summary>
internal sealed record Measurement(string Name, double Value, string Unit);
