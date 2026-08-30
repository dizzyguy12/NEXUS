namespace Nexus.Tests.Integration;

using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Indexing;
using Nexus.Intelligence.Embeddings;
using Nexus.Intelligence.Indexing;
using Nexus.Intelligence.Providers;
using Nexus.Intelligence.QueryInterpretation;
using Nexus.Intelligence.Runtime;
using Nexus.Intelligence.VectorSearch;
using Nexus.Providers.Local;
using Nexus.Search;
using Nexus.Storage;
using Xunit;

/// <summary>Real local Qwen semantic pipeline tests. These require Ollama on the dev PC.</summary>
public sealed class SemanticIntelligenceTests
{
    [OllamaFact(IntelligenceDefaults.SemanticEmbeddingModel)]
    public async Task Real_qwen_embeddings_index_and_retrieve_semantic_code()
    {
        var services = await CreateSemanticFixtureAsync();

        var indexing = services.Indexing;
        var indexed = await indexing.IndexBatchAsync(20);
        Assert.True(indexed.ChunksIndexed > 0, indexed.Message);

        var provider = services.SemanticProvider;
        var request = new SearchRequest
        {
            Query = services.Parser.Parse("slow the player after letting go of the web"),
            Mode = SearchMode.Code,
            MaxResultsPerProvider = 20,
            MaxTotalResults = 20,
            ProviderTimeout = TimeSpan.FromSeconds(60),
        };

        var response = await provider.SearchAsync(request, CancellationToken.None);

        Assert.Equal(ProviderOutcome.Succeeded, response.Outcome);
        var hit = Assert.Single(response.Results, r => r.Location == @"C:\Game\SwingComponent.cpp");
        Assert.Contains("SEMANTIC MATCH", hit.Meta(ResultMetadataKeys.MatchReason));
        Assert.True(hit.ProviderScore > 0);
    }

    [OllamaFact(IntelligenceDefaults.SemanticEmbeddingModel)]
    public async Task Real_embeddings_place_paraphrases_closer_together_than_unrelated_text()
    {
        // The property that makes semantic search worth having: two ways of saying the
        // same thing land near each other, and something unrelated does not. If this
        // fails, the vectors are being produced but they do not mean anything.
        var embeddings = new OllamaTextEmbeddingService(
            new OllamaRuntime(new BasicHttpClientFactory(), NullLogger<OllamaRuntime>.Instance));

        var car = await embeddings.EmbedAsync("red sports car", CancellationToken.None);
        var automobile = await embeddings.EmbedAsync("a crimson racing automobile", CancellationToken.None);
        var banana = await embeddings.EmbedAsync("banana on a kitchen table", CancellationToken.None);

        Assert.NotEmpty(car);
        Assert.Equal(car.Length, automobile.Length);
        Assert.Equal(car.Length, banana.Length);

        var paraphrase = Cosine(car, automobile);
        var unrelated = Cosine(car, banana);

        Assert.True(
            paraphrase > unrelated + 0.15,
            $"Paraphrase similarity {paraphrase:F4} should clearly exceed unrelated similarity {unrelated:F4}.");
    }

    [OllamaFact(IntelligenceDefaults.QueryInterpreterModel)]
    public async Task Real_query_interpreter_turns_a_plain_question_into_python_and_a_date_range()
    {
        var settings = new MemorySettingsService(new NexusSettings
        {
            Intelligence =
            {
                Enabled = true,
                QueryInterpreter =
                {
                    Enabled = true,
                    ModelId = IntelligenceDefaults.QueryInterpreterModelId,
                    ModelName = IntelligenceDefaults.QueryInterpreterModel,
                },
            },
        });

        var parser = new QueryParser();
        var interpreter = new QwenQueryInterpreter(
            settings,
            new OllamaRuntime(new BasicHttpClientFactory(), NullLogger<OllamaRuntime>.Instance),
            parser,
            NullLogger<QwenQueryInterpreter>.Instance);

        var result = await interpreter.InterpretAsync(
            "show Python files modified yesterday",
            CancellationToken.None);

        Assert.True(result.Succeeded, result.Message + " " + result.RawJson);

        // The model's output is only accepted after schema validation, so what is asserted
        // here is the validated NEXUS query, never the raw JSON.
        var parsed = parser.Parse(result.VisibleQuery);
        var visible = result.VisibleQuery.ToLowerInvariant();

        var filtersPython =
            parsed.Extensions.Contains("py")
            || visible.Contains("py", StringComparison.Ordinal)
            || visible.Contains("python", StringComparison.Ordinal);
        Assert.True(filtersPython, "Expected a Python filter, got: " + result.VisibleQuery);

        var hasDateRange = parsed.Modified is not null
            || visible.Contains("after:", StringComparison.Ordinal)
            || visible.Contains("before:", StringComparison.Ordinal)
            || visible.Contains("yesterday", StringComparison.Ordinal);
        Assert.True(hasDateRange, "Expected a date range, got: " + result.VisibleQuery);
    }

    /// <summary>Cosine similarity between two embeddings.</summary>
    private static double Cosine(float[] left, float[] right)
    {
        double dot = 0, leftNorm = 0, rightNorm = 0;
        for (var i = 0; i < left.Length; i++)
        {
            dot += left[i] * right[i];
            leftNorm += left[i] * left[i];
            rightNorm += right[i] * right[i];
        }

        var denominator = Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm);
        return denominator <= 0 ? 0 : dot / denominator;
    }

    [OllamaFact(IntelligenceDefaults.SemanticEmbeddingModel)]
    public async Task Hybrid_ranking_keeps_exact_filename_above_semantic_matches()
    {
        var services = await CreateSemanticFixtureAsync();
        await services.Indexing.IndexBatchAsync(20);

        var orchestrator = new SearchOrchestrator(
            new ISearchProvider[]
            {
                services.LocalProvider,
                services.SemanticProvider,
            },
            new RelevanceRanker(),
            UnavailableSemanticSearchProvider.Instance,
            NullLogger<SearchOrchestrator>.Instance);

        var response = await orchestrator.SearchOnceAsync(new SearchRequest
        {
            Query = services.Parser.Parse("SpiderAnimation.fbx"),
            Mode = SearchMode.All,
            MaxResultsPerProvider = 20,
            MaxTotalResults = 20,
            ProviderTimeout = TimeSpan.FromSeconds(60),
        }, CancellationToken.None);

        Assert.NotEmpty(response.Results);
        Assert.Equal(@"C:\Game\SpiderAnimation.fbx", response.Results[0].Location);
    }

    [OllamaFact(IntelligenceDefaults.QueryInterpreterModel)]
    public async Task Real_qwen_query_interpreter_returns_valid_nexus_query()
    {
        var http = new BasicHttpClientFactory();
        var ollama = new OllamaRuntime(http, NullLogger<OllamaRuntime>.Instance);
        var health = await ollama.CheckHealthAsync();
        Assert.True(health.ServiceReachable, health.Message + " " + health.Detail);
        Assert.True(health.Models.ContainsKey(IntelligenceDefaults.QueryInterpreterModel),
            $"Missing {IntelligenceDefaults.QueryInterpreterModel}.");

        var settings = new MemorySettingsService(new NexusSettings
        {
            Intelligence =
            {
                Enabled = true,
                QueryInterpreter =
                {
                    Enabled = true,
                    ModelId = IntelligenceDefaults.QueryInterpreterModelId,
                    ModelName = IntelligenceDefaults.QueryInterpreterModel,
                },
            },
        });

        var parser = new QueryParser();
        var interpreter = new QwenQueryInterpreter(
            settings,
            ollama,
            parser,
            NullLogger<QwenQueryInterpreter>.Instance);

        var result = await interpreter.InterpretAsync(
            "find spider animation videos modified last month but exclude tutorials",
            CancellationToken.None);

        Assert.True(result.Succeeded, result.Message + " " + result.RawJson);
        var parsed = parser.Parse(result.VisibleQuery);
        Assert.False(parsed.IsEmpty);
        Assert.True(parsed.Modified is not null || parsed.Kinds.Count > 0 || parsed.NegatedTokens.Count > 0, result.VisibleQuery);
    }

    private static async Task<SemanticFixture> CreateSemanticFixtureAsync()
    {
        var http = new BasicHttpClientFactory();
        var ollama = new OllamaRuntime(http, NullLogger<OllamaRuntime>.Instance);
        var health = await ollama.CheckHealthAsync();
        Assert.True(health.ServiceReachable, health.Message + " " + health.Detail);
        Assert.True(health.Models.ContainsKey(IntelligenceDefaults.SemanticEmbeddingModel),
            $"Missing {IntelligenceDefaults.SemanticEmbeddingModel}.");

        var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation
        {
            Path = @"C:\Game",
            DisplayName = "Game",
        });

        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\Game\SwingComponent.cpp", ResultKind.Code, "cpp",
                """
                void ApplyPostSwingDeceleration()
                {
                    PlayerVelocity *= 0.65f;
                    bReleasedWeb = true;
                }
                """),
            Write(locationId, @"C:\Game\TraversalNotes.md", ResultKind.Document, "md",
                "The traversal controller gradually decreases momentum after detachment."),
            Write(locationId, @"C:\Game\SpiderAnimation.fbx", ResultKind.Model3D, "fbx", null),
        ]);

        var settings = new MemorySettingsService(new NexusSettings
        {
            Intelligence =
            {
                Enabled = true,
                SemanticSearch =
                {
                    Enabled = true,
                    ModelId = IntelligenceDefaults.SemanticModelId,
                    ModelName = IntelligenceDefaults.SemanticEmbeddingModel,
                    MinimumSimilarity = 0.20,
                    MaxResults = 20,
                },
            },
        });

        var vectors = new SqliteIntelligenceVectorStore(db.Database);
        var embeddings = new OllamaTextEmbeddingService(ollama);
        var source = new SqliteSemanticTextSource(db.Database);
        var chunker = new SemanticChunker();
        var indexing = new SemanticIndexingService(
            settings,
            ollama,
            embeddings,
            source,
            chunker,
            vectors,
            NullLogger<SemanticIndexingService>.Instance);
        var semantic = new SemanticSearchProvider(
            settings,
            indexing,
            embeddings,
            vectors,
            NullLogger<SemanticSearchProvider>.Instance);
        var local = new LocalSearchProvider(db.Store, NullLogger<LocalSearchProvider>.Instance);

        return new SemanticFixture(db, settings, new QueryParser(), indexing, semantic, local);
    }

    private static IndexedFileWrite Write(
        long locationId,
        string path,
        ResultKind kind,
        string extension,
        string? content)
    {
        var now = DateTimeOffset.UtcNow;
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
            SizeBytes = content?.Length ?? 128,
            CreatedUtc = now,
            ModifiedUtc = now,
            IndexedUtc = now,
            State = content is null ? IndexEntryState.MetadataOnly : IndexEntryState.ContentIndexed,
            Fingerprint = IndexedFile.BuildFingerprint(content?.Length ?? 128, now),
        };

        return new IndexedFileWrite
        {
            File = file,
            SearchableName = file.Name + " " + file.NameWithoutExtension,
            SearchablePath = path,
            SearchableContent = content,
        };
    }

    private sealed record SemanticFixture(
        TempDatabase Database,
        MemorySettingsService Settings,
        QueryParser Parser,
        ISemanticIndexingService Indexing,
        SemanticSearchProvider SemanticProvider,
        LocalSearchProvider LocalProvider);

    private sealed class BasicHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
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
