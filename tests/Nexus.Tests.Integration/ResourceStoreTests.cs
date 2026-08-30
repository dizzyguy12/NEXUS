namespace Nexus.Tests.Integration;

using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Providers.Local;
using Nexus.Search;
using Nexus.Storage;
using Xunit;

public sealed class ResourceStoreTests
{
    [Fact]
    public async Task Collections_resources_tags_duplicates_and_search_persist_across_restart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nexus-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "index.db");

        try
        {
            long animationId;
            long secondId;
            using (var database = new NexusDatabase(NullLogger<NexusDatabase>.Instance, path))
            {
                await database.InitializeAsync();
                var store = new SqliteResourceStore(database);
                var animation = await store.CreateCollectionAsync("Animation Resources");
                animation.Name = "Animation Resources";
                await store.UpdateCollectionAsync(animation);
                animationId = animation.Id;

                var saved = await store.SaveResourceAsync(animation.Id, new SavedResource
                {
                    Title = "Mixamo",
                    Url = "https://www.mixamo.com/?utm_source=newsletter",
                    Description = "Mocap animation library",
                    Tags = ["animation", "mocap"],
                    ResourceType = ResourceType.Tool,
                    Access = ResourceAccess.Unknown,
                });

                Assert.Equal(ResourceSaveOutcome.Created, saved.Outcome);
                Assert.Equal("https://mixamo.com/", saved.Resource.NormalizedUrl);

                var second = await store.CreateCollectionAsync("Spider-Man Development");
                secondId = second.Id;
                var duplicate = await store.SaveResourceAsync(second.Id, new SavedResource
                {
                    Title = "Mixamo duplicate",
                    Url = "https://mixamo.com/?utm_campaign=ignored",
                    Tags = ["rigging"],
                });

                Assert.Equal(ResourceSaveOutcome.ExistingAddedToCollection, duplicate.Outcome);
                Assert.Equal(saved.Resource.Id, duplicate.Resource.Id);

                var matches = await store.SearchResourcesAsync(new QueryParser().Parse("mocap source:saved"), 10);
                Assert.Single(matches);
                Assert.Contains("mocap", matches[0].Tags);

                await store.MoveResourceAsync(saved.Resource.Id, second.Id, animation.Id);
            }

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            using (var database = new NexusDatabase(NullLogger<NexusDatabase>.Instance, path))
            {
                await database.InitializeAsync();
                var store = new SqliteResourceStore(database);
                var collections = await store.GetCollectionsAsync();
                Assert.Contains(collections, c => c.Id == animationId && c.Name == "Animation Resources");
                Assert.Contains(collections, c => c.Id == secondId && c.Name == "Spider-Man Development");

                var resources = await store.GetResourcesAsync(animationId, "mixamo", ResourceSort.Name);
                var resource = Assert.Single(resources);
                Assert.Equal("Mixamo", resource.Title);
                Assert.Contains("animation", resource.Tags);
                Assert.Contains("Animation Resources", resource.CollectionNames);

                var all = await store.FindByNormalizedUrlAsync("https://mixamo.com/");
                Assert.Single(all);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public async Task Saved_resource_provider_returns_saved_results_and_honors_resource_filters()
    {
        await using var db = await TempDatabase.CreateAsync();
        var store = new SqliteResourceStore(db.Database);
        var collection = await store.CreateCollectionAsync("Animation Resources");
        await store.SaveResourceAsync(collection.Id, new SavedResource
        {
            Title = "Spider Traversal Animation System",
            Url = "https://github.com/example/spider-traversal",
            Tags = ["animation", "repository"],
            ResourceType = ResourceType.Repository,
            Format = ResourceFormat.Code,
            OriginalSource = "github",
        });
        await store.SaveResourceAsync(collection.Id, new SavedResource
        {
            Title = "ActorCore Animations",
            Url = "https://actorcore.reallusion.com/",
            Tags = ["animation", "mocap"],
            ResourceType = ResourceType.Tool,
        });

        var provider = new SavedResourceSearchProvider(store, NullLogger<SavedResourceSearchProvider>.Instance);

        var sourceSaved = await provider.SearchAsync(new SearchRequest
        {
            Query = new QueryParser().Parse("source:saved animation"),
            Mode = SearchMode.All,
            MaxResultsPerProvider = 10,
        }, CancellationToken.None);

        Assert.Equal(2, sourceSaved.Results.Count);

        var repositories = await provider.SearchAsync(new SearchRequest
        {
            Query = new QueryParser().Parse("animation resource:repository"),
            Mode = SearchMode.Resources,
            MaxResultsPerProvider = 10,
        }, CancellationToken.None);

        var result = Assert.Single(repositories.Results);
        Assert.Equal(ResultKind.Resource, result.Kind);
        Assert.Equal("Repository", result.Meta(ResultMetadataKeys.ResourceType));
        Assert.Equal("Animation Resources", result.Meta(ResultMetadataKeys.Collection));
    }
}
