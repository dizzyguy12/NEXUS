namespace Nexus.Providers.Local;

using System.Globalization;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Projects;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Text;
using Nexus.Storage;

/// <summary>
/// Surfaces detected project roots as first-class results. Projects are held in their own
/// table rather than being ordinary index rows, so they need their own provider to reach
/// the result list — which is also what lets them be ranked and rendered differently.
/// </summary>
public sealed class ProjectSearchProvider : ISearchProvider
{
    /// <summary>Provider identifier.</summary>
    public const string ProviderId = "projects";

    private readonly IIndexStore _store;
    private readonly ILogger<ProjectSearchProvider> _logger;
    private ProviderStatus _status = new(ProviderHealth.Ready, "Ready");

    /// <summary>Creates the provider.</summary>
    public ProjectSearchProvider(IIndexStore store, ILogger<ProjectSearchProvider> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <inheritdoc />
    public ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Projects",
        "Unreal, Unity, Blender, Visual Studio, Git, Python and Node projects found while indexing.",
        IsRemote: false,
        RequiresCredentials: false,
        SupportedKinds: new HashSet<ResultKind> { ResultKind.Project });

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

        // A type: filter that excludes projects means there is nothing for this provider
        // to contribute, and running it would only waste a query.
        return request.Query.Kinds.Count == 0
            || request.Query.Kinds.Contains(ResultKind.Project)
            || request.Query.Kinds.Contains(ResultKind.Repository);
    }

    /// <inheritdoc />
    public async Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var projects = await _store.GetProjectsAsync(cancellationToken);
            var query = request.Query;
            var results = new List<SearchResult>();

            var requestedKind = query.Project is { Length: > 0 } p ? ProjectKinds.Resolve(p) : null;

            foreach (var project in projects)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (requestedKind is not null && project.Kind != requestedKind)
                {
                    continue;
                }

                if (query.Project is { Length: > 0 } name && requestedKind is null
                    && !project.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var score = ScoreProject(project, query);
                if (score <= 0)
                {
                    continue;
                }

                results.Add(ToResult(project, score));
            }

            var ordered = results
                .OrderByDescending(r => r.ProviderScore)
                .Take(request.MaxResultsPerProvider)
                .ToList();

            stopwatch.Stop();
            _status = new ProviderStatus(ProviderHealth.Ready,
                $"{projects.Count:N0} projects detected", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

            return ProviderResponse.Success(ProviderId, Descriptor.DisplayName, ordered, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Project search failed.");
            return ProviderResponse.Empty(ProviderId, Descriptor.DisplayName, ProviderOutcome.Failed,
                "Project results are temporarily unavailable.", ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            var projects = await _store.GetProjectsAsync(cancellationToken);
            _status = new ProviderStatus(ProviderHealth.Ready,
                projects.Count > 0 ? $"{projects.Count:N0} projects detected" : "No projects detected yet",
                _status.LastSuccessUtc, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _status = new ProviderStatus(ProviderHealth.Error, "Projects could not be read.",
                null, DateTimeOffset.UtcNow, ex.Message);
        }
    }

    /// <summary>
    /// Scores a project against the free-text terms. A project only appears when its name,
    /// kind or path actually matches; there is no "show everything" fallback that would
    /// flood ordinary searches with projects.
    /// </summary>
    internal static double ScoreProject(DetectedProject project, SearchQuery query)
    {
        var terms = query.PositiveTokens;
        if (terms.Count == 0)
        {
            // A filter-only query such as `project:unreal` legitimately matches every
            // project of that kind.
            return query.Project is { Length: > 0 } ? 0.6 : 0;
        }

        var name = TextNormalizer.Normalize(project.Name);
        var nameTokens = new HashSet<string>(TextNormalizer.TokenizeIdentifier(project.Name), StringComparer.Ordinal);
        nameTokens.UnionWith(TextNormalizer.Tokenize(project.Name));
        var path = TextNormalizer.Normalize(project.Path);
        var kindLabel = TextNormalizer.Normalize(project.KindLabel);

        double score = 0;
        var matched = 0;

        foreach (var term in terms)
        {
            if (string.Equals(name, term.Normalized, StringComparison.Ordinal))
            {
                score += 1.0;
                matched++;
            }
            else if (nameTokens.Contains(term.Normalized)
                || name.Contains(term.Normalized, StringComparison.Ordinal))
            {
                score += 0.75;
                matched++;
            }
            else if (kindLabel.Contains(term.Normalized, StringComparison.Ordinal))
            {
                score += 0.5;
                matched++;
            }
            else if (path.Contains(term.Normalized, StringComparison.Ordinal))
            {
                score += 0.3;
                matched++;
            }
            else if (FuzzyMatcher.Similarity(name, term.Normalized) >= 0.8)
            {
                score += 0.35;
                matched++;
            }
        }

        // Every term must find some evidence, otherwise "spider unity" would match every
        // Unity project on the machine.
        return matched == terms.Count ? Math.Clamp(score / terms.Count, 0, 1) : 0;
    }

    private static SearchResult ToResult(DetectedProject project, double score)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ResultMetadataKeys.ProjectType] = project.KindLabel,
        };

        if (project.GitBranch is { Length: > 0 } branch)
        {
            metadata["branch"] = branch;
        }

        if (project.FileCount > 0)
        {
            metadata["files"] = project.FileCount.ToString("N0", CultureInfo.CurrentCulture);
        }

        var capabilities = ResultCapabilities.Open
            | ResultCapabilities.RevealInExplorer
            | ResultCapabilities.CopyPath
            | ResultCapabilities.Pin
            | ResultCapabilities.OpenInEditor
            | ResultCapabilities.OpenContainingFolder;

        return new SearchResult
        {
            Id = "project:" + project.Id.ToString(CultureInfo.InvariantCulture),
            SourceId = ProviderId,
            SourceName = "Projects",
            Title = project.Name,
            Subtitle = project.Path,
            Snippet = project.FileCount > 0
                ? $"{project.KindLabel} project · {project.FileCount:N0} indexed files"
                : $"{project.KindLabel} project",
            Kind = ResultKind.Project,
            Location = project.MarkerPath ?? project.Path,
            ModifiedUtc = project.ModifiedUtc,
            ProviderScore = score,
            RelevanceScore = score,
            Metadata = metadata,
            Capabilities = capabilities,
            Preview = PreviewKind.Project,
            Availability = SafeExists(project.Path) ? ResultAvailability.Available : ResultAvailability.Missing,
            ProjectId = project.Id,
            IsPinned = project.IsFavorite,
        };
    }

    private static bool SafeExists(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
