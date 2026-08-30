namespace Nexus.Intelligence.Providers;

using System.Globalization;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Intelligence.Indexing;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Speech;

/// <summary>Search provider that returns local Whisper transcript matches.</summary>
public sealed class TranscriptSearchProvider : ISearchProvider
{
    /// <summary>Provider id used in <c>source:transcript</c>.</summary>
    public const string ProviderId = "transcript";

    private readonly ISettingsService _settings;
    private readonly ISpeechIndexingService _indexing;
    private readonly ITranscriptStore _transcripts;
    private readonly ILogger<TranscriptSearchProvider> _logger;
    private ProviderStatus _status = new(ProviderHealth.Disabled, "Transcript search disabled");

    /// <summary>Creates the transcript provider.</summary>
    public TranscriptSearchProvider(
        ISettingsService settings,
        ISpeechIndexingService indexing,
        ITranscriptStore transcripts,
        ILogger<TranscriptSearchProvider> logger)
    {
        _settings = settings;
        _indexing = indexing;
        _transcripts = transcripts;
        _logger = logger;
    }

    /// <inheritdoc />
    public ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Transcript",
        "Local Whisper transcript matches from indexed audio and video files.",
        IsRemote: false,
        RequiresCredentials: false,
        SupportedKinds: new HashSet<ResultKind> { ResultKind.Audio, ResultKind.Video });

    /// <inheritdoc />
    public ProviderStatus Status => _status;

    /// <inheritdoc />
    public bool CanHandle(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var intelligence = _settings.Current.Intelligence;
        if (!intelligence.Enabled || !intelligence.SpeechTranscription.Enabled || request.Query.PositiveTokens.Count == 0)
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
            || request.Query.Kinds.Contains(ResultKind.Audio)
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

            var hits = await _transcripts.SearchAsync(
                request.Query,
                Math.Min(_settings.Current.Intelligence.SpeechTranscription.MaxResults, request.MaxResultsPerProvider),
                cancellationToken);
            var results = hits.Select(ToResult).ToList();
            stopwatch.Stop();
            _status = new ProviderStatus(
                ProviderHealth.Ready,
                $"{hits.Count:N0} transcript result{(hits.Count == 1 ? string.Empty : "s")}",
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
            _logger.LogWarning(ex, "Transcript search failed.");
            _status = new ProviderStatus(
                ProviderHealth.Error,
                "Transcript search failed.",
                null,
                DateTimeOffset.UtcNow,
                ex.Message);
            return ProviderResponse.Empty(
                ProviderId,
                Descriptor.DisplayName,
                ProviderOutcome.Failed,
                "Transcript search is temporarily unavailable.",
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

    private static SearchResult ToResult(TranscriptSearchHit hit)
    {
        var timestamp = FormatTimestamp(hit.Start);
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ResultMetadataKeys.MatchReason] = "TRANSCRIPT MATCH",
            [ResultMetadataKeys.Timestamp] = timestamp,
            [ResultMetadataKeys.TranscriptScore] = hit.Score.ToString("0.000", CultureInfo.InvariantCulture),
            [ResultMetadataKeys.IntelligenceModel] = hit.ModelId,
            [ResultMetadataKeys.ContentType] = "transcript",
        };
        if (!string.IsNullOrWhiteSpace(hit.Language))
        {
            metadata["language"] = hit.Language;
        }

        return new SearchResult
        {
            Id = $"transcript:{hit.Id.ToString(CultureInfo.InvariantCulture)}",
            SourceId = ProviderId,
            SourceName = "Transcript",
            Title = hit.Title,
            Subtitle = Path.GetDirectoryName(hit.SourcePath),
            Snippet = "TRANSCRIPT MATCH · " + timestamp + " · " + CleanSnippet(hit.Snippet ?? hit.Text),
            Kind = hit.ResultKind,
            Location = hit.SourcePath,
            Extension = string.IsNullOrWhiteSpace(hit.Extension) ? null : hit.Extension,
            SizeBytes = hit.SizeBytes,
            ModifiedUtc = hit.ModifiedUtcMs is { } modified ? DateTimeOffset.FromUnixTimeMilliseconds(modified) : null,
            ProviderScore = Math.Clamp(hit.Score / 10.0, 0, 0.90),
            RelevanceScore = Math.Clamp(hit.Score / 10.0, 0, 0.90),
            Metadata = metadata,
            Capabilities = ResultCapabilities.Open
                | ResultCapabilities.RevealInExplorer
                | ResultCapabilities.CopyPath
                | ResultCapabilities.Pin
                | ResultCapabilities.OpenContainingFolder
                | ResultCapabilities.OpenWith,
            Preview = PreviewKind.Media,
            Availability = ResolveAvailability(hit.SourcePath),
            ProjectId = null,
        };
    }

    private static string FormatTimestamp(TimeSpan value) =>
        value.TotalHours >= 1
            ? value.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : value.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    private static string CleanSnippet(string value) =>
        value.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();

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
