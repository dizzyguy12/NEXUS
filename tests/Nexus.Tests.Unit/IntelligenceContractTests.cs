namespace Nexus.Tests.Unit;

using System.IO;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.App.Services;
using Nexus.Core;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Intelligence.Indexing;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Providers;
using Nexus.Intelligence.Speech;
using Nexus.Intelligence.VectorSearch;
using Nexus.Search;
using Xunit;

/// <summary>
/// The contracts NEXUS 2.0 has to keep whether or not a model is present: intelligence
/// stays optional, an unavailable runtime degrades to the deterministic result, and
/// "installed" is never allowed to mean "ready".
/// </summary>
[Collection(NexusPathsCollection.Name)]
public sealed class IntelligenceContractTests
{
    // ---- Semantic ranking -------------------------------------------------

    [Fact]
    public async Task Semantic_ranking_is_unavailable_while_intelligence_is_turned_off()
    {
        var settings = new NexusSettings();
        settings.Intelligence.Enabled = false;
        settings.Intelligence.SemanticSearch.Enabled = true;

        var embeddings = new CountingEmbeddingService();
        var ranker = new EmbeddingSemanticRanker(
            new StubSettingsService(settings),
            embeddings,
            new StubVectorStore(),
            NullLogger<EmbeddingSemanticRanker>.Instance);

        Assert.False(ranker.IsAvailable);

        var scores = await ranker.ScoreAsync(
            new QueryParser().Parse("nexus"),
            [BuildResult("a", @"C:\a.txt", 0.5)],
            CancellationToken.None);

        Assert.Empty(scores);
        Assert.Equal(0, embeddings.Calls);
    }

    [Fact]
    public async Task Semantic_ranking_only_scores_results_that_were_really_embedded()
    {
        var settings = EnabledIntelligence();
        var vectors = new StubVectorStore
        {
            Scores =
            {
                [@"C:\docs\related.md"] = 0.82,
                [@"C:\docs\weak.md"] = 0.10,
            },
        };

        var ranker = new EmbeddingSemanticRanker(
            new StubSettingsService(settings),
            new CountingEmbeddingService(),
            vectors,
            NullLogger<EmbeddingSemanticRanker>.Instance);

        var candidates = new[]
        {
            BuildResult("related", @"C:\docs\related.md", 0.4),
            BuildResult("weak", @"C:\docs\weak.md", 0.4),
            BuildResult("unembedded", @"C:\docs\never-embedded.md", 0.4),
        };

        var scores = await ranker.ScoreAsync(new QueryParser().Parse("nexus"), candidates, CancellationToken.None);

        Assert.Equal(3, scores.Count);
        Assert.True(scores[0] > 0, "A strongly similar embedded result should score above zero.");
        Assert.Equal(0, scores[1]);  // below the configured similarity floor
        Assert.Equal(0, scores[2]);  // no stored vector at all
    }

    [Fact]
    public async Task A_failing_embedding_runtime_leaves_ranking_untouched_and_backs_off()
    {
        var settings = EnabledIntelligence();
        var embeddings = new CountingEmbeddingService { ThrowOnEmbed = true };
        var ranker = new EmbeddingSemanticRanker(
            new StubSettingsService(settings),
            embeddings,
            new StubVectorStore(),
            NullLogger<EmbeddingSemanticRanker>.Instance);

        var candidates = new[] { BuildResult("a", @"C:\a.txt", 0.5) };

        Assert.Empty(await ranker.ScoreAsync(new QueryParser().Parse("nexus"), candidates, CancellationToken.None));
        Assert.Equal(1, embeddings.Calls);

        // After a failure the runtime is written off for a cool-down window, so a user
        // typing does not pay for a dead service on every keystroke.
        Assert.False(ranker.IsAvailable);
        Assert.Empty(await ranker.ScoreAsync(new QueryParser().Parse("nexus"), candidates, CancellationToken.None));
        Assert.Equal(1, embeddings.Calls);
    }

    // ---- Hybrid ranking ---------------------------------------------------

    [Fact]
    public async Task An_exact_filename_match_still_wins_when_semantics_favour_another_file()
    {
        // The hybrid-search rule: semantic evidence separates comparable results, it never
        // overturns an obvious exact hit. Here the semantically related document is given
        // the maximum possible boost and must still lose to the file the user named.
        var exact = BuildResult("Nexus.cs", @"C:\src\Nexus.cs", 0.0, ResultKind.Code);
        var related = BuildResult("architecture-overview.md", @"C:\docs\architecture-overview.md", 0.0, ResultKind.Document);

        var orchestrator = new SearchOrchestrator(
            [new FixedProvider("local", [exact, related])],
            new RelevanceRanker(),
            new MaximumBoostRanker(@"C:\docs\architecture-overview.md"),
            NullLogger<SearchOrchestrator>.Instance);

        var response = await orchestrator.SearchOnceAsync(
            new SearchRequest
            {
                Query = new QueryParser().Parse("Nexus.cs"),
                Mode = SearchMode.All,
                MaxResultsPerProvider = 10,
                MaxTotalResults = 10,
                ProviderTimeout = TimeSpan.FromSeconds(5),
            },
            CancellationToken.None);

        Assert.Equal(@"C:\src\Nexus.cs", response.Results[0].Location);

        var boosted = response.Results.Single(r => r.Location == @"C:\docs\architecture-overview.md");
        Assert.True(boosted.SemanticScore > 0, "The semantic contribution should be recorded on the result.");
    }

    [Fact]
    public async Task Semantic_scores_are_recorded_separately_from_the_final_score()
    {
        var only = BuildResult("notes.md", @"C:\docs\notes.md", 0.0, ResultKind.Document);

        var deterministic = new SearchOrchestrator(
            [new FixedProvider("local", [only])],
            new RelevanceRanker(),
            UnavailableSemanticSearchProvider.Instance,
            NullLogger<SearchOrchestrator>.Instance);

        var boosted = new SearchOrchestrator(
            [new FixedProvider("local", [only])],
            new RelevanceRanker(),
            new MaximumBoostRanker(@"C:\docs\notes.md"),
            NullLogger<SearchOrchestrator>.Instance);

        var request = new SearchRequest
        {
            Query = new QueryParser().Parse("notes"),
            Mode = SearchMode.All,
            MaxResultsPerProvider = 10,
            MaxTotalResults = 10,
            ProviderTimeout = TimeSpan.FromSeconds(5),
        };

        var plain = (await deterministic.SearchOnceAsync(request, CancellationToken.None)).Results[0];
        var enhanced = (await boosted.SearchOnceAsync(request, CancellationToken.None)).Results[0];

        Assert.Equal(0, plain.SemanticScore);
        Assert.Equal(1, enhanced.SemanticScore);
        Assert.Equal(plain.FinalScore + SearchOrchestrator.SemanticWeight, enhanced.FinalScore, 6);
    }

    // ---- Installed is not ready -------------------------------------------

    [Fact]
    public async Task A_model_the_runtime_holds_is_installed_but_only_a_probe_makes_it_ready()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);

        try
        {
            var catalog = WriteCatalog(root, """
                {
                  "schemaVersion": 2,
                  "models": [
                    {
                      "id": "qwen3-embedding-0.6b",
                      "displayName": "Qwen3 Embedding 0.6B",
                      "module": "Semantic",
                      "provisioner": "Ollama",
                      "ollamaModel": "qwen3-embedding:0.6b",
                      "purpose": "Test",
                      "sourceUrl": "https://example.com",
                      "revision": "0.6b",
                      "license": "Apache-2.0",
                      "approxDiskBytes": 1,
                      "requiredRamBytes": 1,
                      "recommendedHardware": "CPU",
                      "runtime": "Ollama",
                      "files": []
                    }
                  ]
                }
                """);

            var gateway = new StubRuntimeGateway();
            var manager = new IntelligenceModelManager(
                new StubSettingsService(new NexusSettings()),
                new StubHttpClientFactory(new ScriptedHttpHandler()),
                gateway,
                catalog);

            var missing = await manager.GetModelAsync("qwen3-embedding-0.6b");
            Assert.NotNull(missing);
            Assert.False(missing!.IsInstalled);
            Assert.Equal("Not installed", missing.StatusLabel);
            Assert.Equal(ModelRuntimeState.NotInstalled, missing.Readiness.State);

            // The runtime now holds the weights, but inference has not been proven.
            gateway.Pulled.Add("qwen3-embedding:0.6b");
            gateway.Readiness = new ModelReadiness(ModelRuntimeState.Error, "The model failed to load.");

            var installed = await manager.GetModelAsync("qwen3-embedding-0.6b");
            Assert.True(installed!.IsInstalled);
            Assert.Equal(ModelInstallStatus.Installed, installed.Status);
            Assert.NotEqual("Ready", installed.StatusLabel);

            // Only a successful probe promotes it.
            gateway.Readiness = new ModelReadiness(ModelRuntimeState.Ready, "Ready. Test embedding returned 1024 dimensions.");
            var ready = await manager.GetModelAsync("qwen3-embedding-0.6b");
            Assert.Equal("Ready", ready!.StatusLabel);
            Assert.Equal(ModelRuntimeState.Ready, ready.Readiness.State);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Installing_a_runtime_hosted_model_asks_the_runtime_and_confirms_the_result()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);

        try
        {
            var catalog = WriteCatalog(root, OllamaCatalog("qwen3-4b", "qwen3:4b", "QueryInterpreter"));
            var gateway = new StubRuntimeGateway();
            var manager = new IntelligenceModelManager(
                new StubSettingsService(new NexusSettings()),
                new StubHttpClientFactory(new ScriptedHttpHandler()),
                gateway,
                catalog);

            await manager.InstallAsync("qwen3-4b", null, CancellationToken.None);

            Assert.Contains("qwen3:4b", gateway.PullRequests);
            Assert.Contains("qwen3:4b", gateway.Pulled);

            await manager.UninstallAsync("qwen3-4b", CancellationToken.None);
            Assert.Contains("qwen3:4b", gateway.RemoveRequests);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task A_runtime_that_reports_success_without_the_model_is_treated_as_a_failure()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);

        try
        {
            var catalog = WriteCatalog(root, OllamaCatalog("qwen3-4b", "qwen3:4b", "QueryInterpreter"));
            var gateway = new StubRuntimeGateway { PullSilentlyDoesNothing = true };
            var manager = new IntelligenceModelManager(
                new StubSettingsService(new NexusSettings()),
                new StubHttpClientFactory(new ScriptedHttpHandler()),
                gateway,
                catalog);

            await Assert.ThrowsAsync<InvalidDataException>(
                () => manager.InstallAsync("qwen3-4b", null, CancellationToken.None));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void The_shipped_model_catalog_lists_installable_entries_for_every_module()
    {
        var shipped = Path.Combine(AppContext.BaseDirectory, "Assets", "models.json");
        Assert.True(File.Exists(shipped), "models.json is not being copied to the output.");

        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(shipped));
        var models = document.RootElement.GetProperty("models").EnumerateArray().ToList();

        foreach (var module in new[] { "Semantic", "Visual", "Speech", "QueryInterpreter" })
        {
            var model = models.Single(m => m.GetProperty("module").GetString() == module);
            var provisioner = model.TryGetProperty("provisioner", out var value)
                ? value.GetString()
                : "DirectDownload";

            if (provisioner == "Ollama")
            {
                Assert.False(
                    string.IsNullOrWhiteSpace(model.GetProperty("ollamaModel").GetString()),
                    $"{module} is runtime-hosted but names no runtime model.");
                continue;
            }

            // A direct-download entry with no files is exactly the "catalog metadata only"
            // state that used to make the model manager untestable.
            var files = model.GetProperty("files").EnumerateArray().ToList();
            Assert.True(files.Count > 0, $"{module} lists no downloadable files.");

            foreach (var file in files)
            {
                Assert.StartsWith("https://", file.GetProperty("url").GetString(), StringComparison.Ordinal);
                Assert.Equal(64, file.GetProperty("sha256").GetString()!.Length);
                Assert.True(file.GetProperty("sizeBytes").GetInt64() > 0);
            }
        }
    }

    // ---- Audio decoding without FFmpeg ------------------------------------

    [Fact]
    public void A_sixteen_kilohertz_mono_wav_decodes_without_ffmpeg()
    {
        var samples = WaveAudioReader.Decode(BuildWav(sampleRate: 16_000, channels: 1, bitsPerSample: 16, seconds: 1));

        Assert.Equal(16_000, samples.Length);
        Assert.All(samples, s => Assert.InRange(s, -1f, 1f));
        Assert.Contains(samples, s => Math.Abs(s) > 0.1f);
    }

    [Fact]
    public void A_stereo_forty_four_kilohertz_wav_is_downmixed_and_resampled()
    {
        var samples = WaveAudioReader.Decode(BuildWav(sampleRate: 44_100, channels: 2, bitsPerSample: 16, seconds: 2));

        // Two seconds at Whisper's rate, within one sample of rounding.
        Assert.InRange(samples.Length, 31_990, 32_010);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(24)]
    [InlineData(32)]
    public void Other_pcm_sample_widths_decode_too(int bitsPerSample)
    {
        var samples = WaveAudioReader.Decode(
            BuildWav(sampleRate: 16_000, channels: 1, bitsPerSample: bitsPerSample, seconds: 1));

        Assert.Equal(16_000, samples.Length);
        Assert.All(samples, s => Assert.InRange(s, -1f, 1f));
    }

    [Fact]
    public void A_compressed_wav_is_refused_so_the_caller_can_fall_back_to_ffmpeg()
    {
        var bytes = BuildWav(sampleRate: 16_000, channels: 1, bitsPerSample: 16, seconds: 1);

        // Rewrite the format tag to something only a real decoder handles.
        BitConverter.GetBytes((ushort)0x0055).CopyTo(bytes, 20);

        var failure = Assert.Throws<InvalidDataException>(() => WaveAudioReader.Decode(bytes));
        Assert.Contains("FFmpeg", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_file_that_is_not_a_wav_is_refused_plainly()
    {
        var failure = Assert.Throws<InvalidDataException>(
            () => WaveAudioReader.Decode(Encoding.UTF8.GetBytes("this is definitely not a wav file at all")));

        Assert.Contains("RIFF", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- Video frame sampling ---------------------------------------------

    [Fact]
    public void Frame_sampling_never_embeds_every_frame()
    {
        // Two hours of video is over 200,000 frames. The plan has to stay bounded.
        var twoHours = VisualIndexingService.PlanFrameOffsets(2 * 60 * 60 * 1000);

        Assert.InRange(twoHours.Count, 2, VisualIndexingService.MaximumFramesPerVideo);
        Assert.Equal(twoHours.Count, twoHours.Distinct().Count());
        Assert.True(twoHours.SequenceEqual(twoHours.OrderBy(o => o)), "Offsets should be in ascending order.");
    }

    [Fact]
    public void Frame_sampling_skips_the_very_start_and_end_of_a_video()
    {
        const long TenMinutes = 10 * 60 * 1000;
        var offsets = VisualIndexingService.PlanFrameOffsets(TenMinutes);

        Assert.True(offsets[0] > 0, "Sampling should not start on the first frame, which is often a fade or title card.");
        Assert.True(offsets[^1] < TenMinutes, "Sampling should not run to the very last frame.");
    }

    [Fact]
    public void A_very_short_clip_gets_one_frame_from_the_middle()
    {
        var offsets = VisualIndexingService.PlanFrameOffsets(2_000);

        Assert.Single(offsets);
        Assert.Equal(1_000, offsets[0]);
    }

    [Fact]
    public void An_unknown_duration_still_produces_one_usable_offset()
    {
        Assert.Equal([1_000], VisualIndexingService.PlanFrameOffsets(null));
        Assert.Equal([1_000], VisualIndexingService.PlanFrameOffsets(0));
    }

    // ---- Helpers ----------------------------------------------------------

    private static NexusSettings EnabledIntelligence()
    {
        var settings = new NexusSettings();
        settings.Intelligence.Enabled = true;
        settings.Intelligence.SemanticSearch.Enabled = true;
        settings.Intelligence.SemanticSearch.MinimumSimilarity = 0.30;
        return settings;
    }

    private static SearchResult BuildResult(string title, string location, double score, ResultKind kind = ResultKind.File) =>
        new()
        {
            Id = location,
            SourceId = "local",
            Title = title,
            Location = location,
            Kind = kind,
            Extension = Path.GetExtension(location).TrimStart('.'),
            ProviderScore = score,
        };

    private static string OllamaCatalog(string id, string ollamaModel, string module) => $$"""
        {
          "schemaVersion": 2,
          "models": [
            {
              "id": "{{id}}",
              "displayName": "{{id}}",
              "module": "{{module}}",
              "provisioner": "Ollama",
              "ollamaModel": "{{ollamaModel}}",
              "purpose": "Test",
              "sourceUrl": "https://example.com",
              "revision": "test",
              "license": "Apache-2.0",
              "approxDiskBytes": 1,
              "requiredRamBytes": 1,
              "recommendedHardware": "CPU",
              "runtime": "Ollama",
              "files": []
            }
          ]
        }
        """;

    /// <summary>Builds a valid PCM WAV containing a 440 Hz tone.</summary>
    private static byte[] BuildWav(int sampleRate, int channels, int bitsPerSample, int seconds)
    {
        var frames = sampleRate * seconds;
        var bytesPerSample = bitsPerSample / 8;
        var dataBytes = frames * channels * bytesPerSample;

        using var memory = new MemoryStream(44 + dataBytes);
        using var writer = new BinaryWriter(memory);

        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * bytesPerSample);
        writer.Write((short)(channels * bytesPerSample));
        writer.Write((short)bitsPerSample);
        writer.Write("data"u8);
        writer.Write(dataBytes);

        for (var frame = 0; frame < frames; frame++)
        {
            var value = Math.Sin(2 * Math.PI * 440 * frame / sampleRate) * 0.5;
            for (var channel = 0; channel < channels; channel++)
            {
                switch (bitsPerSample)
                {
                    case 8:
                        writer.Write((byte)((value * 127) + 128));
                        break;
                    case 16:
                        writer.Write((short)(value * short.MaxValue));
                        break;
                    case 24:
                        var scaled = (int)(value * 8_388_607);
                        writer.Write((byte)(scaled & 0xFF));
                        writer.Write((byte)((scaled >> 8) & 0xFF));
                        writer.Write((byte)((scaled >> 16) & 0xFF));
                        break;
                    case 32:
                        writer.Write((int)(value * int.MaxValue));
                        break;
                }
            }
        }

        writer.Flush();
        return memory.ToArray();
    }

    private static string WriteCatalog(string root, string json)
    {
        var path = Path.Combine(root, "models.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-intelligence-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        NexusPaths.OverrideRoot(null);
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    // ---- Test doubles -----------------------------------------------------

    private sealed class CountingEmbeddingService : Nexus.Intelligence.Embeddings.ITextEmbeddingService
    {
        public int Calls { get; private set; }

        public bool ThrowOnEmbed { get; init; }

        public string ModelId => "test-embedding";

        public string ModelVersion => "v1";

        public int? Dimension => 4;

        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken)
        {
            Calls++;
            return ThrowOnEmbed
                ? throw new InvalidOperationException("The embedding runtime is not reachable.")
                : Task.FromResult(new[] { 1f, 0f, 0f, 0f });
        }

        public Task<IReadOnlyList<float[]>> EmbedBatchAsync(
            IReadOnlyList<string> texts,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<float[]>>([.. texts.Select(_ => new[] { 1f, 0f, 0f, 0f })]);
    }

    private sealed class StubVectorStore : IIntelligenceVectorStore
    {
        public Dictionary<string, double> Scores { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task UpsertAsync(
            string module,
            string modelId,
            string modelVersion,
            IReadOnlyList<(SemanticChunk Chunk, float[] Embedding)> embeddings,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<int> ClearAsync(string? module = null, string? modelId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<bool> HasCurrentChunkAsync(
            string module, string sourceKind, string sourceId, int chunkId,
            string modelId, string modelVersion, string sourceFingerprint,
            string extractionVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<IntelligenceVectorHit>> SearchAsync(
            string module, string modelId, string modelVersion, float[] queryEmbedding,
            SearchQuery query, int limit, double minimumSimilarity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IntelligenceVectorHit>>([]);

        public Task<IReadOnlyDictionary<string, double>> ScorePathsAsync(
            string module, string modelId, string modelVersion, float[] queryEmbedding,
            IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, double>>(
                Scores.Where(entry => paths.Contains(entry.Key, StringComparer.OrdinalIgnoreCase))
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase));

        public Task<IntelligenceIndexStatistics> GetStatisticsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new IntelligenceIndexStatistics(0, 0, 0, 0, 0, 0, null));
    }

    /// <summary>A ranker that gives one path the largest adjustment the contract allows.</summary>
    private sealed class MaximumBoostRanker(string location) : ISemanticSearchProvider
    {
        public bool IsAvailable => true;

        public string StatusMessage => "Test ranker";

        public Task<IReadOnlyList<double>> ScoreAsync(
            SearchQuery query,
            IReadOnlyList<SearchResult> candidates,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<double>>(
                [.. candidates.Select(c => string.Equals(c.Location, location, StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.0)]);
    }

    private sealed class FixedProvider(string id, IReadOnlyList<SearchResult> results) : ISearchProvider
    {
        public ProviderDescriptor Descriptor { get; } = new(
            id, id, "Fixed results", IsRemote: false, RequiresCredentials: false,
            SupportedKinds: new HashSet<ResultKind>(Enum.GetValues<ResultKind>()));

        public ProviderStatus Status { get; } = new(ProviderHealth.Ready, "Ready");

        public bool CanHandle(SearchRequest request) => true;

        public Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ProviderResponse.Success(id, id, results, TimeSpan.Zero));

        public Task RefreshStatusAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubRuntimeGateway : IModelRuntimeGateway
    {
        public HashSet<string> Pulled { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> PullRequests { get; } = [];

        public List<string> RemoveRequests { get; } = [];

        public bool PullSilentlyDoesNothing { get; init; }

        public ModelReadiness Readiness { get; set; } = ModelReadiness.Unknown;

        public Task<bool> IsPulledAsync(string ollamaModel, CancellationToken cancellationToken) =>
            Task.FromResult(Pulled.Contains(ollamaModel));

        public Task PullAsync(string ollamaModel, IProgress<ModelInstallProgress>? progress, CancellationToken cancellationToken)
        {
            PullRequests.Add(ollamaModel);
            if (!PullSilentlyDoesNothing)
            {
                Pulled.Add(ollamaModel);
            }

            return Task.CompletedTask;
        }

        public Task RemoveAsync(string ollamaModel, CancellationToken cancellationToken)
        {
            RemoveRequests.Add(ollamaModel);
            Pulled.Remove(ollamaModel);
            return Task.CompletedTask;
        }

        public Task<ModelReadiness> ProbeAsync(string modelId, CancellationToken cancellationToken) =>
            Task.FromResult(Readiness);
    }
}
