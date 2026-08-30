namespace Nexus.Intelligence.Providers;

using System.Globalization;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Intelligence.Embeddings;
using Nexus.Intelligence.Indexing;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Runtime;
using Nexus.Intelligence.VectorSearch;

/// <summary>Search provider that surfaces persisted Qwen semantic text/code/document vectors.</summary>
public sealed class SemanticSearchProvider : ISearchProvider
{
    /// <summary>Provider id used in <c>source:semantic</c>.</summary>
    public const string ProviderId = "semantic";

    private readonly ISettingsService _settings;
    private readonly ISemanticIndexingService _indexing;
    private readonly ITextEmbeddingService _embeddings;
    private readonly IIntelligenceVectorStore _vectors;
    private readonly ILogger<SemanticSearchProvider> _logger;
    private ProviderStatus _status = new(ProviderHealth.Disabled, "Semantic search disabled");

    /// <summary>Creates the provider.</summary>
    public SemanticSearchProvider(
        ISettingsService settings,
        ISemanticIndexingService indexing,
        ITextEmbeddingService embeddings,
        IIntelligenceVectorStore vectors,
        ILogger<SemanticSearchProvider> logger)
    {
        _settings = settings;
        _indexing = indexing;
        _embeddings = embeddings;
        _vectors = vectors;
        _logger = logger;
    }

    /// <inheritdoc />
    public ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Semantic",
        "Local Qwen3 semantic matches from indexed text, code and documents.",
        IsRemote: false,
        RequiresCredentials: false,
        SupportedKinds: new HashSet<ResultKind>(Enum.GetValues<ResultKind>().Where(ResultKinds.IsLocalFileSystem)));

    /// <inheritdoc />
    public ProviderStatus Status => _status;

    /// <inheritdoc />
    public bool CanHandle(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var intelligence = _settings.Current.Intelligence;
        if (!intelligence.Enabled || !intelligence.SemanticSearch.Enabled || request.Query.PositiveTokens.Count == 0)
        {
            return false;
        }

        if (request.Query.Sources.Count > 0
            && !request.Query.Sources.Contains(ProviderId)
            && !request.Query.Sources.Contains("local"))
        {
            return false;
        }

        return request.Mode is not SearchMode.Web;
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

            var queryText = request.Query.PositiveText;
            var queryEmbedding = await _embeddings.EmbedAsync(queryText, cancellationToken);
            var minSimilarity = _settings.Current.Intelligence.SemanticSearch.MinimumSimilarity;
            var maxResults = Math.Min(
                Math.Max(1, _settings.Current.Intelligence.SemanticSearch.MaxResults),
                request.MaxResultsPerProvider);

            var hits = await _vectors.SearchAsync(
                "semantic",
                _embeddings.ModelId,
                _embeddings.ModelVersion,
                queryEmbedding,
                request.Query,
                maxResults,
                minSimilarity,
                cancellationToken);

            var results = hits.Select(ToResult).ToList();
            stopwatch.Stop();
            _status = new ProviderStatus(
                ProviderHealth.Ready,
                $"{hits.Count:N0} semantic result{(hits.Count == 1 ? string.Empty : "s")}",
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
            _logger.LogWarning(ex, "Semantic search failed.");
            _status = new ProviderStatus(
                ProviderHealth.Error,
                "Semantic search failed.",
                null,
                DateTimeOffset.UtcNow,
                ex.Message);
            return ProviderResponse.Empty(
                ProviderId,
                Descriptor.DisplayName,
                ProviderOutcome.Failed,
                "Semantic search is temporarily unavailable.",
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
            [ResultMetadataKeys.MatchReason] = "SEMANTIC MATCH",
            [ResultMetadataKeys.SemanticSimilarity] = hit.Similarity.ToString("0.000", CultureInfo.InvariantCulture),
            [ResultMetadataKeys.IntelligenceModel] = hit.ModelId,
            [ResultMetadataKeys.ChunkId] = hit.ChunkId.ToString(CultureInfo.InvariantCulture),
            [ResultMetadataKeys.ContentType] = hit.ContentType,
        };

        if (hit.StartLine is { } start)
        {
            metadata["line"] = hit.EndLine is { } end && end != start
                ? $"{start.ToString(CultureInfo.InvariantCulture)}-{end.ToString(CultureInfo.InvariantCulture)}"
                : start.ToString(CultureInfo.InvariantCulture);
        }

        return new SearchResult
        {
            Id = $"semantic:{hit.Id.ToString(CultureInfo.InvariantCulture)}",
            SourceId = ProviderId,
            SourceName = "Semantic",
            Title = hit.Title,
            Subtitle = Path.GetDirectoryName(hit.Path),
            Snippet = BuildSnippet(hit),
            Kind = hit.ResultKind,
            Location = hit.Path,
            Extension = string.IsNullOrWhiteSpace(hit.Extension) ? null : hit.Extension,
            SizeBytes = hit.SizeBytes,
            ModifiedUtc = hit.ModifiedUtcMs is { } modified ? DateTimeOffset.FromUnixTimeMilliseconds(modified) : null,
            MatchLine = hit.StartLine,
            ProviderScore = ScoreForRanking(hit.Similarity),
            RelevanceScore = ScoreForRanking(hit.Similarity),
            Metadata = metadata,
            Capabilities = ResolveCapabilities(hit),
            Preview = ResolvePreview(hit.ResultKind),
            Availability = ResolveAvailability(hit.Path),
            ProjectId = hit.ProjectId,
        };
    }

    private static string BuildSnippet(IntelligenceVectorHit hit)
    {
        var text = hit.Text ?? string.Empty;
        text = text.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
        while (text.Contains("  ", StringComparison.Ordinal))
        {
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        }

        text = text.Trim();
        if (text.Length > 260)
        {
            text = text[..260] + "...";
        }

        var location = hit.StartLine is { } line
            ? "line " + line.ToString(CultureInfo.InvariantCulture)
            : hit.ContentType;
        return text.Length == 0
            ? "SEMANTIC MATCH"
            : "SEMANTIC MATCH · " + location + " · " + text;
    }

    private static double ScoreForRanking(double similarity) =>
        Math.Clamp((similarity - 0.20) / 0.80, 0, 0.92);

    private static ResultCapabilities ResolveCapabilities(IntelligenceVectorHit hit)
    {
        var capabilities = ResultCapabilities.Open
            | ResultCapabilities.RevealInExplorer
            | ResultCapabilities.CopyPath
            | ResultCapabilities.Pin
            | ResultCapabilities.OpenContainingFolder;

        if (hit.ResultKind is ResultKind.Code or ResultKind.Data or ResultKind.Document)
        {
            capabilities |= ResultCapabilities.OpenInEditor;
        }

        capabilities |= ResultCapabilities.OpenWith;
        return capabilities;
    }

    private static PreviewKind ResolvePreview(ResultKind kind) => kind switch
    {
        ResultKind.Folder => PreviewKind.Folder,
        ResultKind.Image => PreviewKind.Image,
        ResultKind.Video or ResultKind.Audio => PreviewKind.Media,
        ResultKind.Code or ResultKind.Document or ResultKind.Data => PreviewKind.Text,
        ResultKind.Project or ResultKind.Repository => PreviewKind.Project,
        _ => PreviewKind.None,
    };

    private static ResultAvailability ResolveAvailability(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                return ResultAvailability.Available;
            }

            var root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
            {
                return ResultAvailability.VolumeOffline;
            }

            return ResultAvailability.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ResultAvailability.VolumeOffline;
        }
    }
}
