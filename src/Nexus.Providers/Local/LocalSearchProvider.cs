namespace Nexus.Providers.Local;

using System.Globalization;
using Microsoft.Extensions.Logging;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Storage;

/// <summary>
/// Searches the local index. This is the only mandatory provider: it needs no network,
/// no credentials and no configuration beyond the folders the user chose to index.
/// </summary>
public sealed class LocalSearchProvider : ISearchProvider
{
    /// <summary>Provider identifier used by <c>source:local</c> and in settings.</summary>
    public const string ProviderId = "local";

    private readonly IIndexStore _store;
    private readonly ILogger<LocalSearchProvider> _logger;
    private ProviderStatus _status = new(ProviderHealth.Ready, "Ready");

    /// <summary>Creates the provider.</summary>
    public LocalSearchProvider(IIndexStore store, ILogger<LocalSearchProvider> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <inheritdoc />
    public ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Local Index",
        "Files, folders, code and projects in the locations you indexed.",
        IsRemote: false,
        RequiresCredentials: false,
        SupportedKinds: new HashSet<ResultKind>(Enum.GetValues<ResultKind>().Where(k =>
            k is not (ResultKind.WebPage or ResultKind.BrowserHistory
                or ResultKind.BrowserBookmark or ResultKind.BrowserDownload or ResultKind.Resource))));

    /// <inheritdoc />
    public ProviderStatus Status => _status;

    /// <inheritdoc />
    public bool CanHandle(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return !request.Query.IsEmpty;
    }

    /// <inheritdoc />
    public async Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var matches = await _store.SearchAsync(
                request.Query, request.Mode, request.MaxResultsPerProvider, cancellationToken);

            var results = new List<SearchResult>(matches.Count);
            foreach (var match in matches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(ToResult(match));
            }

            stopwatch.Stop();
            _status = new ProviderStatus(
                ProviderHealth.Ready, "Ready", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

            return ProviderResponse.Success(ProviderId, Descriptor.DisplayName, results, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex, "Local index search failed.");
            _status = new ProviderStatus(
                ProviderHealth.Error, "The local index could not be read.", null, DateTimeOffset.UtcNow, ex.Message);

            return ProviderResponse.Empty(ProviderId, Descriptor.DisplayName, ProviderOutcome.Failed,
                "The local index could not be read.", ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            var stats = await _store.GetStatisticsAsync(cancellationToken);
            _status = stats.TotalItems > 0
                ? new ProviderStatus(ProviderHealth.Ready,
                    $"{stats.TotalItems:N0} items indexed", _status.LastSuccessUtc, DateTimeOffset.UtcNow)
                : new ProviderStatus(ProviderHealth.Ready,
                    "No items indexed yet", _status.LastSuccessUtc, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _status = new ProviderStatus(
                ProviderHealth.Error, "The local index is unavailable.", null, DateTimeOffset.UtcNow, ex.Message);
        }
    }

    /// <summary>
    /// Projects an index row onto the normalized result shape. Availability is resolved
    /// here so a result whose drive was unplugged is visibly marked rather than silently
    /// broken when the user presses Enter.
    /// </summary>
    public static SearchResult ToResult(IndexMatch match)
    {
        ArgumentNullException.ThrowIfNull(match);
        var file = match.File;

        var capabilities = ResultCapabilities.Open
            | ResultCapabilities.RevealInExplorer
            | ResultCapabilities.CopyPath
            | ResultCapabilities.Pin
            | ResultCapabilities.OpenContainingFolder;

        if (!file.IsDirectory)
        {
            capabilities |= ResultCapabilities.OpenWith;
        }

        if (file.Kind is ResultKind.Code or ResultKind.Data || IsTextLike(file))
        {
            capabilities |= ResultCapabilities.OpenInEditor;
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (FileMetadataMap.LanguageForExtension(file.Extension) is { Length: > 0 } language)
        {
            metadata[ResultMetadataKeys.Language] = language;
        }

        if (match.ArchiveMatch is { Length: > 0 } archiveMatch)
        {
            metadata[ResultMetadataKeys.ArchiveMatch] = archiveMatch;
        }

        if (match.OcrStatus == OcrIndexStatus.Indexed)
        {
            metadata[ResultMetadataKeys.OcrMatch] = "OCR MATCH";
            if (match.OcrEngine is { Length: > 0 } engine)
            {
                metadata[ResultMetadataKeys.OcrEngine] = engine;
            }

            if (match.OcrConfidence is { } confidence)
            {
                metadata[ResultMetadataKeys.OcrConfidence] = confidence.ToString("P0", CultureInfo.InvariantCulture);
            }
        }

        var snippet = BuildSnippet(match);
        if (match.OcrStatus == OcrIndexStatus.Indexed && snippet is { Length: > 0 })
        {
            snippet = "OCR MATCH · " + snippet;
        }

        return new SearchResult
        {
            Id = "local:" + file.Id.ToString(CultureInfo.InvariantCulture),
            SourceId = ProviderId,
            SourceName = "Local",
            Title = file.Name,
            Subtitle = file.Directory,
            Snippet = snippet,
            Kind = file.Kind,
            Location = file.Path,
            Extension = file.Extension.Length == 0 ? null : file.Extension,
            SizeBytes = file.IsDirectory ? null : file.SizeBytes,
            CreatedUtc = file.CreatedUtc,
            ModifiedUtc = file.ModifiedUtc,
            ProviderScore = match.TextScore,
            RelevanceScore = match.TextScore,
            Metadata = metadata,
            Capabilities = capabilities,
            Preview = ResolvePreview(file),
            Availability = ResolveAvailability(file),
            ProjectId = file.ProjectId,
            MatchLine = match.MatchLine,
        };
    }

    private static bool IsTextLike(IndexedFile file) =>
        FileKindMap.IsPlainText(file.Extension);

    private static PreviewKind ResolvePreview(IndexedFile file) => file.Kind switch
    {
        ResultKind.Folder => PreviewKind.Folder,
        ResultKind.Image => PreviewKind.Image,
        ResultKind.Video or ResultKind.Audio => PreviewKind.Media,
        ResultKind.Code or ResultKind.Document or ResultKind.Data => PreviewKind.Text,
        ResultKind.Project or ResultKind.Repository => PreviewKind.Project,
        _ => PreviewKind.None,
    };

    /// <summary>
    /// Determines whether the underlying file is still reachable. The check is cheap and
    /// only distinguishes "gone" from "the whole volume is gone", which is the difference
    /// the user needs: one means delete it, the other means plug the drive back in.
    /// </summary>
    private static ResultAvailability ResolveAvailability(IndexedFile file)
    {
        try
        {
            if (file.IsDirectory ? Directory.Exists(file.Path) : File.Exists(file.Path))
            {
                return ResultAvailability.Available;
            }

            var root = Path.GetPathRoot(file.Path);
            if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
            {
                return ResultAvailability.VolumeOffline;
            }

            return ResultAvailability.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A share that times out is offline, not missing.
            return ResultAvailability.VolumeOffline;
        }
    }

    /// <summary>
    /// Cleans up the FTS snippet for display. SQLite marks matches with <c>&lt;&lt;</c>
    /// and <c>&gt;&gt;</c>; the UI highlights them itself, so the markers are removed and
    /// whitespace is collapsed to keep the row a single line.
    /// </summary>
    internal static string? BuildSnippet(IndexMatch match)
    {
        if (match.ArchiveMatch is { Length: > 0 } archive)
        {
            return "Contains " + archive;
        }

        if (match.Snippet is not { Length: > 0 } snippet)
        {
            return null;
        }

        var cleaned = snippet
            .Replace("<<", string.Empty, StringComparison.Ordinal)
            .Replace(">>", string.Empty, StringComparison.Ordinal);

        var builder = new System.Text.StringBuilder(cleaned.Length);
        var lastWasSpace = false;
        foreach (var ch in cleaned)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (!lastWasSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            builder.Append(ch);
            lastWasSpace = false;
        }

        var text = builder.ToString().Trim();
        return text.Length == 0 ? null : text;
    }
}
