namespace Nexus.Tests.Unit;

using Microsoft.Extensions.Logging.Abstractions;
using Nexus.App.ViewModels;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Core.Text;
using Nexus.Search;
using Xunit;

public sealed class SearchLogicTests
{
    [Fact]
    public void Query_parser_extracts_operators_phrases_and_exclusions()
    {
        var query = new QueryParser().Parse(
            "source:github type:video ext:cpp path:downloads \"wall running\" -tutorial size:>1gb sort:size lang:csharp duration:>10m fps:60 codec:h264 mode:resources format:fbx resource:tutorial access:free");

        Assert.Contains("github", query.Sources);
        Assert.Contains(ResultKind.Video, query.Kinds);
        Assert.Contains("cpp", query.Extensions);
        Assert.Contains("downloads", query.PathFragments);
        Assert.Equal(SearchSort.SizeDescending, query.Sort);
        Assert.Contains(query.Tokens, t => t.Text == "wall running" && t.Match == TokenMatch.Phrase);
        Assert.Contains(query.Tokens, t => t.Text == "tutorial" && t.IsNegated);
        Assert.Contains(query.Sizes, s => s.Comparison == FilterComparison.GreaterThan && s.Bytes == 1L << 30);
        Assert.Contains("csharp", query.Languages);
        Assert.Contains(query.Durations, d => d.Comparison == FilterComparison.GreaterThan && Math.Abs(d.Value - 600) < 0.1);
        Assert.Contains(query.FrameRates, f => f.Comparison == FilterComparison.Equal && Math.Abs(f.Value - 60) < 0.1);
        Assert.Contains("h264", query.Codecs);
        Assert.Equal(SearchMode.Resources, query.ModeOverride);
        Assert.Contains(ResourceFormat.Fbx, query.ResourceFormats);
        Assert.Contains(ResourceType.Tutorial, query.ResourceTypes);
        Assert.Contains(ResourceAccess.Free, query.ResourceAccesses);
    }

    [Fact]
    public void Query_parser_normalizes_browser_source_aliases()
    {
        var query = new QueryParser().Parse("source:bookmarks type:bookmark nexus");

        Assert.Contains("browser", query.Sources);
        Assert.Contains(ResultKind.BrowserBookmark, query.Kinds);
    }

    [Fact]
    public void Wildcard_extension_query_becomes_filter_only_extension_search()
    {
        var query = new QueryParser().Parse("*.blend");

        Assert.True(query.IsFilterOnly);
        Assert.Empty(query.Tokens);
        Assert.Contains("blend", query.Extensions);
    }

    [Fact]
    public void Fuzzy_matcher_handles_typos_subsequences_and_wildcards()
    {
        Assert.True(FuzzyMatcher.Similarity("swing", "swign") >= 0.75);
        Assert.True(FuzzyMatcher.SubsequenceScore("wsc", "WebSwingComponent") > 0.5);
        Assert.True(FuzzyMatcher.WildcardMatch("*.fbx", "WebSwing_03.fbx"));
        Assert.False(FuzzyMatcher.WildcardMatch("*.blend", "WebSwing_03.fbx"));
    }

    [Fact]
    public void Ranker_prioritizes_exact_local_title_match_over_weaker_matches()
    {
        var parser = new QueryParser();
        var query = parser.Parse("web swing");
        var now = DateTimeOffset.UtcNow;
        var results = new[]
        {
            Result("notes about traversal", "web", "https://example.com/traversal", ResultKind.WebPage, 0.9, now),
            Result("Web Swing", "local", @"C:\Projects\Hero\Web Swing.fbx", ResultKind.Model3D, 0.2, now.AddDays(-5)),
            Result("old web swing backup", "local", @"C:\Projects\Hero\old web swing backup.zip", ResultKind.Archive, 0.4, now.AddYears(-3)),
        };

        var ranked = new RelevanceRanker().Rank(results, query, SearchMode.All);

        Assert.Equal("Web Swing", ranked[0].Title);
        Assert.True(ranked[0].FinalScore >= ranked[1].FinalScore);
    }

    [Fact]
    public void Duplicate_detector_normalizes_urls_and_records_alternate_sources()
    {
        var results = new[]
        {
            Result("Asset page", "web", "https://www.example.com/assets?id=7&utm_source=newsletter", ResultKind.WebPage, 0.8),
            Result("Asset page mirror", "github", "https://example.com/assets?utm_campaign=x&id=7#section", ResultKind.WebPage, 0.9),
        };

        var collapsed = DuplicateDetector.Collapse(results);

        Assert.Single(collapsed.Results);
        Assert.Equal(1, collapsed.Collapsed);
        Assert.Contains("Web", collapsed.Results[0].AlsoFoundIn);
    }

    [Fact]
    public void Resource_classifier_uses_only_deterministic_signals()
    {
        Assert.Equal(ResourceType.Repository,
            ResourceClassifier.Classify(Result("Traversal System", "github", "https://github.com/example/traversal", ResultKind.Repository, 1)).Type);

        var youtubeTutorial = ResourceClassifier.Classify(
            Result("Advanced Spider-Man Swing Animation Tutorial", "youtube", "https://www.youtube.com/watch?v=1", ResultKind.Video, 1));
        Assert.Equal(ResourceType.Tutorial, youtubeTutorial.Type);
        Assert.Equal(ResourceFormat.Video, youtubeTutorial.Format);

        Assert.Equal(ResourceType.Video,
            ResourceClassifier.Classify(Result("Spider swing reference", "youtube", "https://youtu.be/1", ResultKind.Video, 1)).Type);

        Assert.Equal(ResourceType.Documentation,
            ResourceClassifier.Classify(Result("Animation Retargeting", "web", "https://docs.unrealengine.com/animation", ResultKind.WebPage, 1)).Type);

        var fbxUrl = ResourceClassifier.Classify(
            Result("Spider Swing", "web", "https://example.com/downloads/SpiderSwing.fbx", ResultKind.WebPage, 1));
        Assert.Equal(ResourceType.Download, fbxUrl.Type);
        Assert.Equal(ResourceFormat.Fbx, fbxUrl.Format);

        var blend = ResourceClassifier.Classify(
            Result("HeroTraversal.blend", "local", @"C:\Assets\HeroTraversal.blend", ResultKind.Model3D, 1));
        Assert.Equal(ResourceType.Asset, blend.Type);
        Assert.Equal(ResourceFormat.Blend, blend.Format);

        var zip = ResourceClassifier.Classify(
            Result("AnimationPack.zip", "local", @"C:\Assets\AnimationPack.zip", ResultKind.Archive, 1));
        Assert.Equal(ResourceType.AssetPack, zip.Type);
        Assert.Equal(ResourceFormat.Zip, zip.Format);

        var localFbx = ResourceClassifier.Classify(
            Result("SpiderSwing.fbx", "local", @"C:\Assets\SpiderSwing.fbx", ResultKind.Model3D, 1));
        Assert.Equal(ResourceType.Asset, localFbx.Type);
        Assert.Equal(ResourceFormat.Fbx, localFbx.Format);

        var browser = ResourceClassifier.Classify(
            Result("Free Web Swing Animations", "browser", "https://example.com/free-web-swing", ResultKind.BrowserBookmark, 1));
        Assert.Equal(ResourceType.Website, browser.Type);
        Assert.Equal(ResourceAccess.Free, browser.Access);

        var manual = Result("Manual", "saved", "https://example.com/manual", ResultKind.Resource, 1) with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ResultMetadataKeys.ResourceType] = "Documentation",
                [ResultMetadataKeys.ResourceFormat] = "PDF",
            },
        };
        var manualClass = ResourceClassifier.Classify(manual);
        Assert.Equal(ResourceType.Documentation, manualClass.Type);
        Assert.Equal(ResourceFormat.Pdf, manualClass.Format);

        var unknown = ResourceClassifier.Classify(
            Result("Example page", "web", "https://example.com/page", ResultKind.WebPage, 1));
        Assert.Equal(ResourceType.Website, unknown.Type);
        Assert.Equal(ResourceFormat.Unknown, unknown.Format);
        Assert.Equal(ResourceAccess.Unknown, unknown.Access);
    }

    [Fact]
    public void Resource_url_normalizer_preserves_original_significant_query_values()
    {
        var normalized = ResourceUrlNormalizer.Normalize(
            "HTTPS://WWW.Example.com:443/assets/?id=7&utm_source=newsletter&variant=hero#section");

        Assert.Equal("https://example.com/assets?id=7&variant=hero", normalized);
    }

    [Fact]
    public async Task Source_and_resource_filters_affect_orchestrated_results()
    {
        var parser = new QueryParser();
        var orchestrator = new SearchOrchestrator(
            [
                new StaticProvider("local", false, Result("Hero Rig", "local", @"C:\Assets\HeroRig.blend", ResultKind.Model3D, 1)),
                new StaticProvider("github", true, Result("Traversal Animation Repository", "github", "https://github.com/example/traversal-animation", ResultKind.Repository, 1)),
                new StaticProvider("youtube", true, Result("Blender Rigging Tutorial", "youtube", "https://www.youtube.com/watch?v=1", ResultKind.Video, 1)),
            ],
            new RelevanceRanker(),
            UnavailableSemanticSearchProvider.Instance,
            NullLogger<SearchOrchestrator>.Instance);

        var github = await Search(orchestrator, parser.Parse("animation source:github"));
        Assert.Single(github.Results);
        Assert.Equal("github", github.Results[0].SourceId);

        var blend = await Search(orchestrator, parser.Parse("format:blend source:local"));
        Assert.Single(blend.Results);
        Assert.Equal(ResourceClassifier.FormatLabel(ResourceFormat.Blend), blend.Results[0].Meta(ResultMetadataKeys.ResourceFormat));

        var tutorial = await Search(orchestrator, parser.Parse("resource:tutorial source:youtube"));
        Assert.Single(tutorial.Results);
        Assert.Equal(ResourceClassifier.TypeLabel(ResourceType.Tutorial), tutorial.Results[0].Meta(ResultMetadataKeys.ResourceType));
        Assert.Equal("youtube", tutorial.Results[0].SourceId);
    }

    [Fact]
    public void Settings_validator_repairs_out_of_range_and_privacy_conflicts()
    {
        var settings = new NexusSettings
        {
            Version = -1,
            Appearance = { InterfaceScale = 10, GlowIntensity = double.NaN },
            Search = { MaxResults = 1, KeepHistory = true },
            Index = { MaxContentFileSizeMb = 0, Locations = [" C:\\Work\\ ", "C:\\Work", ""] },
            Providers =
            {
                Web = { Enabled = true },
                WebBackend = WebSearchBackend.None,
                EnableCache = true,
            },
            Privacy =
            {
                StoreSearchHistory = false,
                StoreProviderCache = false,
            },
        };

        var issues = SettingsValidator.Validate(settings);

        Assert.NotEmpty(issues);
        Assert.Equal(NexusSettings.CurrentVersion, settings.Version);
        Assert.Equal(1.5, settings.Appearance.InterfaceScale);
        Assert.Equal(0.0, settings.Appearance.GlowIntensity);
        Assert.Equal(20, settings.Search.MaxResults);
        Assert.False(settings.Search.KeepHistory);
        Assert.False(settings.Providers.Web.Enabled);
        Assert.False(settings.Providers.EnableCache);
        Assert.Single(settings.Index.Locations);
    }

    [Fact]
    public void Filter_panel_hides_sources_that_are_not_ready_for_normal_search()
    {
        var panel = new FilterPanelViewModel(
            () => { },
            [
                new StaticProvider("local", isRemote: false),
                new StaticProvider("github", isRemote: true),
                new StaticProvider(
                    "youtube",
                    isRemote: true,
                    requiresCredentials: true,
                    status: new ProviderStatus(ProviderHealth.NotConfigured, "API key required")),
                new StaticProvider(
                    "web",
                    isRemote: true,
                    requiresCredentials: false,
                    status: new ProviderStatus(ProviderHealth.NotConfigured, "Choose a web backend")),
            ]);

        Assert.Contains(panel.Sources, source => (string)source.Value == "local");
        Assert.Contains(panel.Sources, source => (string)source.Value == "github");
        Assert.DoesNotContain(panel.Sources, source => (string)source.Value == "youtube");
        Assert.DoesNotContain(panel.Sources, source => (string)source.Value == "web");

        panel.RefreshSources(
            [
                new StaticProvider("local", isRemote: false),
                new StaticProvider("github", isRemote: true),
                new StaticProvider(
                    "youtube",
                    isRemote: true,
                    requiresCredentials: true,
                    status: new ProviderStatus(ProviderHealth.Ready, "Ready")),
                new StaticProvider(
                    "web",
                    isRemote: true,
                    requiresCredentials: false,
                    status: new ProviderStatus(ProviderHealth.Ready, "Ready")),
            ]);

        Assert.Contains(panel.Sources, source => (string)source.Value == "youtube");
        Assert.Contains(panel.Sources, source => (string)source.Value == "web");
    }

    private static SearchResult Result(
        string title,
        string sourceId,
        string location,
        ResultKind kind,
        double providerScore,
        DateTimeOffset? modified = null) => new()
        {
            Id = sourceId + ":" + title,
            SourceId = sourceId,
            SourceName = sourceId switch
            {
                "local" => "Local",
                "github" => "GitHub",
                "web" => "Web",
                _ => sourceId,
            },
            Title = title,
            Subtitle = location,
            Location = location,
            Kind = kind,
            ProviderScore = providerScore,
            RelevanceScore = providerScore,
            FinalScore = providerScore,
            ModifiedUtc = modified,
        };

    private static Task<SearchResponse> Search(SearchOrchestrator orchestrator, SearchQuery query) =>
        orchestrator.SearchOnceAsync(new SearchRequest
        {
            Query = query,
            Mode = SearchMode.Resources,
            IsOffline = false,
            MaxResultsPerProvider = 20,
            MaxTotalResults = 20,
        }, CancellationToken.None);

    private sealed class StaticProvider : ISearchProvider
    {
        private readonly IReadOnlyList<SearchResult> _results;
        private readonly ProviderStatus _status;

        public StaticProvider(string id, bool isRemote, params SearchResult[] results)
            : this(
                id,
                isRemote,
                requiresCredentials: false,
                status: new ProviderStatus(ProviderHealth.Ready, "Ready"),
                results: results)
        {
        }

        public StaticProvider(
            string id,
            bool isRemote,
            bool requiresCredentials,
            ProviderStatus status,
            params SearchResult[] results)
        {
            _results = results;
            _status = status;
            Descriptor = new ProviderDescriptor(
                id,
                id,
                id,
                isRemote,
                requiresCredentials,
                SupportedKinds: results.Select(r => r.Kind).ToHashSet());
        }

        public ProviderDescriptor Descriptor { get; }

        public ProviderStatus Status => _status;

        public bool CanHandle(SearchRequest request) => true;

        public Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ProviderResponse.Success(Descriptor.Id, Descriptor.DisplayName, _results, TimeSpan.Zero));

        public Task RefreshStatusAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
