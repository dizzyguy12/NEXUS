namespace Nexus.Providers.Local;

using System.Globalization;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Storage;

/// <summary>Searches the user's local URL/resource collections.</summary>
public sealed class SavedResourceSearchProvider : ISearchProvider
{
    /// <summary>Provider identifier used by <c>source:saved</c>.</summary>
    public const string ProviderId = "saved";

    private readonly IResourceStore _resources;
    private readonly ILogger<SavedResourceSearchProvider> _logger;
    private ProviderStatus _status = new(ProviderHealth.Ready, "Ready");

    /// <summary>Creates the provider.</summary>
    public SavedResourceSearchProvider(
        IResourceStore resources,
        ILogger<SavedResourceSearchProvider> logger)
    {
        _resources = resources;
        _logger = logger;
    }

    /// <inheritdoc />
    public ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Saved Resources",
        "Local URL/resource collections created inside NEXUS.",
        IsRemote: false,
        RequiresCredentials: false,
        SupportedKinds: new HashSet<ResultKind> { ResultKind.Resource });

    /// <inheritdoc />
    public ProviderStatus Status => _status;

    /// <inheritdoc />
    public bool CanHandle(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Query.IsEmpty)
        {
            return false;
        }

        if (request.Query.Sources.Contains(ProviderId))
        {
            return true;
        }

        return request.Mode is SearchMode.All or SearchMode.Web or SearchMode.Local or SearchMode.Resources;
    }

    /// <inheritdoc />
    public async Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var matches = await _resources.SearchResourcesAsync(
                request.Query, request.MaxResultsPerProvider, cancellationToken);

            var results = matches.Select(ToResult).ToList();
            stopwatch.Stop();
            _status = new ProviderStatus(
                ProviderHealth.Ready,
                $"{matches.Count:N0} saved resource matches",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);

            return ProviderResponse.Success(ProviderId, Descriptor.DisplayName, results, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogWarning(ex, "Saved resource search failed.");
            _status = new ProviderStatus(
                ProviderHealth.Error,
                "Saved resources could not be read.",
                _status.LastSuccessUtc,
                DateTimeOffset.UtcNow,
                ex.Message);

            return ProviderResponse.Empty(
                ProviderId,
                Descriptor.DisplayName,
                ProviderOutcome.Failed,
                "Saved resources could not be read.",
                ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            var collections = await _resources.GetCollectionsAsync(cancellationToken);
            _status = new ProviderStatus(
                ProviderHealth.Ready,
                $"{collections.Count:N0} collections",
                _status.LastSuccessUtc,
                DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _status = new ProviderStatus(
                ProviderHealth.Error,
                "Saved resources unavailable.",
                _status.LastSuccessUtc,
                DateTimeOffset.UtcNow,
                ex.Message);
        }
    }

    /// <summary>Projects a saved resource onto the normalized search result shape.</summary>
    public static SearchResult ToResult(SavedResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var metadata = new Dictionary<string, string>(resource.Metadata, StringComparer.OrdinalIgnoreCase)
        {
            [ResultMetadataKeys.ResourceType] = ResourceClassifier.TypeLabel(resource.ResourceType),
            [ResultMetadataKeys.ResourceFormat] = ResourceClassifier.FormatLabel(resource.Format),
            [ResultMetadataKeys.ResourceAccess] = ResourceClassifier.AccessLabel(resource.Access),
            [ResultMetadataKeys.NormalizedUrl] = resource.NormalizedUrl,
        };

        if (resource.Domain.Length > 0)
        {
            metadata[ResultMetadataKeys.Domain] = resource.Domain;
        }

        if (resource.CollectionNames.Count > 0)
        {
            metadata[ResultMetadataKeys.Collection] = string.Join(", ", resource.CollectionNames);
        }

        if (resource.CollectionId is { } collectionId)
        {
            metadata[ResultMetadataKeys.CollectionId] = collectionId.ToString(CultureInfo.InvariantCulture);
        }

        if (resource.Tags.Count > 0)
        {
            metadata[ResultMetadataKeys.Tags] = string.Join(", ", resource.Tags);
        }

        if (!string.IsNullOrWhiteSpace(resource.OriginalSource))
        {
            metadata[ResultMetadataKeys.OriginalSource] = resource.OriginalSource!;
        }

        return new SearchResult
        {
            Id = "saved:" + resource.Id.ToString(CultureInfo.InvariantCulture),
            SourceId = ProviderId,
            SourceName = "Saved",
            Title = resource.Title,
            Subtitle = resource.CollectionNames.Count > 0
                ? string.Join(", ", resource.CollectionNames)
                : resource.Domain,
            Snippet = BuildSnippet(resource),
            Kind = ResultKind.Resource,
            Location = resource.Url,
            Extension = ResourceClassifier.ExtensionsFor(resource.Format).FirstOrDefault(),
            ModifiedUtc = resource.UpdatedAt,
            ThumbnailUri = resource.ThumbnailRef,
            ProviderScore = 0.92,
            Metadata = metadata,
            Capabilities = ResultCapabilities.Open | ResultCapabilities.CopyUrl | ResultCapabilities.Pin,
            Preview = PreviewKind.Remote,
            Availability = ResultAvailability.Unverified,
            IsPinned = resource.IsFavorite,
        };
    }

    private static string? BuildSnippet(SavedResource resource)
    {
        var parts = new List<string>();
        if (resource.Tags.Count > 0)
        {
            parts.Add("Tags: " + string.Join(", ", resource.Tags));
        }

        if (!string.IsNullOrWhiteSpace(resource.Description))
        {
            parts.Add(resource.Description);
        }

        parts.Add(ResourceClassifier.TypeLabel(resource.ResourceType));
        parts.Add(ResourceClassifier.FormatLabel(resource.Format));
        return string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }
}
