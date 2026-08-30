namespace Nexus.Intelligence.Providers;

using System.Globalization;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Intelligence.Indexing;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.VectorSearch;
using Nexus.Intelligence.Vision;

/// <summary>Search provider that retrieves images and representative video frames with SigLIP.</summary>
public sealed class VisualSearchProvider : ISearchProvider
{
    /// <summary>Provider id used in <c>source:visual</c>.</summary>
    public const string ProviderId = "visual";

    private readonly ISettingsService _settings;
    private readonly IVisualIndexingService _indexing;
    private readonly IVisualEmbeddingService _visual;
    private readonly IIntelligenceVectorStore _vectors;
    private readonly ILogger<VisualSearchProvider> _logger;
    private ProviderStatus _status = new(ProviderHealth.Disabled, "Visual search disabled");

    /// <summary>Creates the visual search provider.</summary>
    public VisualSearchProvider(
        ISettingsService settings,
        IVisualIndexingService indexing,
        IVisualEmbeddingService visual,
        IIntelligenceVectorStore vectors,
        ILogger<VisualSearchProvider> logger)
    {
        _settings = settings;
        _indexing = indexing;
        _visual = visual;
        _vectors = vectors;
        _logger = logger;
    }

    /// <inheritdoc />
    public ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Visual",
        "Local SigLIP matches from indexed images and representative video frames.",
        IsRemote: false,
        RequiresCredentials: false,
        SupportedKinds: new HashSet<ResultKind> { ResultKind.Image, ResultKind.Video });

    /// <inheritdoc />
    public ProviderStatus Status => _status;

    /// <inheritdoc />
    public bool CanHandle(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var intelligence = _settings.Current.Intelligence;
        if (!intelligence.Enabled || !intelligence.VisualSearch.Enabled || request.Query.PositiveTokens.Count == 0)
        {
            return false;
        }

        if (request.Query.Sources.Count > 0
            && !request.Query.Sources.Contains(ProviderId)
            && !request.Query.Sources.Contains("local"))
        {
            return false;
        }

        if (request.Mode is SearchMode.Web or SearchMode.Code or SearchMode.Documents or SearchMode.Projects or SearchMode.Resources)
        {
            return false;
        }

        return request.Query.Kinds.Count == 0
            || request.Query.Kinds.Contains(ResultKind.Image)
            || request.Query.Kinds.Contains(ResultKind.Video);
    }

    /// <inheritdoc />
    public async Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var status = await _indexing.GetStatusAsync(cancellationToken);
            ApplyStatus(status);
            if (status.State != IntelligenceRuntimeState.Ready)
            {
                return ProviderResponse.Empty(
                    ProviderId,
                    Descriptor.DisplayName,
                    ProviderOutcome.Skipped,
                    status.Message,
                    status.Detail);
            }

            var queryEmbedding = await _visual.EmbedTextAsync(request.Query.PositiveText, cancellationToken);
            var hits = await _vectors.SearchAsync(
                "visual",
                _visual.ModelId,
                _visual.ModelVersion,
                queryEmbedding,
                request.Query,
                Math.Min(_settings.Current.Intelligence.VisualSearch.MaxResults, request.MaxResultsPerProvider),
                _settings.Current.Intelligence.VisualSearch.MinimumSimilarity,
                cancellationToken);

            var results = hits.Select(ToResult).ToList();
            stopwatch.Stop();
            _status = new ProviderStatus(
                ProviderHealth.Ready,
                $"{hits.Count:N0} visual result{(hits.Count == 1 ? string.Empty : "s")}",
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
            _logger.LogWarning(ex, "Visual search failed.");
            _status = new ProviderStatus(
                ProviderHealth.Error,
                "Visual search failed.",
                null,
                DateTimeOffset.UtcNow,
                ex.Message);
            return ProviderResponse.Empty(
                ProviderId,
                Descriptor.DisplayName,
                ProviderOutcome.Failed,
                "Visual search is temporarily unavailable.",
                ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        var status = await _indexing.GetStatusAsync(cancellationToken);
        ApplyStatus(status);
    }

    private void ApplyStatus(IntelligenceModuleStatus status)
    {
        _status = status.State switch
        {
            IntelligenceRuntimeState.Ready => new ProviderStatus(ProviderHealth.Ready, status.Message, _status.LastSuccessUtc, status.CheckedUtc),
            IntelligenceRuntimeState.Disabled => new ProviderStatus(ProviderHealth.Disabled, status.Message, _status.LastSuccessUtc, status.CheckedUtc),
            IntelligenceRuntimeState.RuntimeMissing or IntelligenceRuntimeState.ModelMissing or IntelligenceRuntimeState.NotInstalled =>
                new ProviderStatus(ProviderHealth.NotConfigured, status.Message, _status.LastSuccessUtc, status.CheckedUtc, status.Detail),
            IntelligenceRuntimeState.Available or IntelligenceRuntimeState.Degraded =>
                new ProviderStatus(ProviderHealth.Offline, status.Message, _status.LastSuccessUtc, status.CheckedUtc, status.Detail),
            _ => new ProviderStatus(ProviderHealth.Error, status.Message, _status.LastSuccessUtc, status.CheckedUtc, status.Detail),
        };
    }

    private static SearchResult ToResult(IntelligenceVectorHit hit)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ResultMetadataKeys.MatchReason] = "VISUAL MATCH",
            [ResultMetadataKeys.VisualSimilarity] = hit.Similarity.ToString("0.000", CultureInfo.InvariantCulture),
            [ResultMetadataKeys.IntelligenceModel] = hit.ModelId,
            [ResultMetadataKeys.ChunkId] = hit.ChunkId.ToString(CultureInfo.InvariantCulture),
            [ResultMetadataKeys.ContentType] = hit.ContentType,
        };

        if (hit.TimestampStartMs is { } timestamp)
        {
            metadata["timestamp"] = FormatTimestamp(timestamp);
        }

        return new SearchResult
        {
            Id = $"visual:{hit.Id.ToString(CultureInfo.InvariantCulture)}",
            SourceId = ProviderId,
            SourceName = "Visual",
            Title = hit.Title,
            Subtitle = Path.GetDirectoryName(hit.Path),
            Snippet = BuildSnippet(hit),
            Kind = hit.ResultKind,
            Location = hit.Path,
            Extension = string.IsNullOrWhiteSpace(hit.Extension) ? null : hit.Extension,
            SizeBytes = hit.SizeBytes,
            ModifiedUtc = hit.ModifiedUtcMs is { } modified ? DateTimeOffset.FromUnixTimeMilliseconds(modified) : null,
            ProviderScore = ScoreForRanking(hit.Similarity),
            RelevanceScore = ScoreForRanking(hit.Similarity),
            Metadata = metadata,
            Capabilities = ResultCapabilities.Open
                | ResultCapabilities.RevealInExplorer
                | ResultCapabilities.CopyPath
                | ResultCapabilities.Pin
                | ResultCapabilities.OpenContainingFolder
                | ResultCapabilities.OpenWith,
            Preview = hit.ResultKind == ResultKind.Image ? PreviewKind.Image : PreviewKind.Media,
            Availability = ResolveAvailability(hit.Path),
            ProjectId = hit.ProjectId,
        };
    }

    private static string BuildSnippet(IntelligenceVectorHit hit)
    {
        if (hit.TimestampStartMs is { } timestamp)
        {
            return "VISUAL MATCH · frame at " + FormatTimestamp(timestamp);
        }

        return "VISUAL MATCH · " + hit.ContentType;
    }

    private static string FormatTimestamp(long timestampMs)
    {
        var value = TimeSpan.FromMilliseconds(timestampMs);
        return value.TotalHours >= 1
            ? value.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : value.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }

    private static double ScoreForRanking(double similarity) =>
        Math.Clamp((similarity - 0.15) / 0.85, 0, 0.95);

    private static ResultAvailability ResolveAvailability(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                return ResultAvailability.Available;
            }

            var root = Path.GetPathRoot(path);
            return !string.IsNullOrEmpty(root) && !Directory.Exists(root)
                ? ResultAvailability.VolumeOffline
                : ResultAvailability.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ResultAvailability.VolumeOffline;
        }
    }
}
