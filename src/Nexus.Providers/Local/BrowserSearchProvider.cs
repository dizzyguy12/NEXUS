namespace Nexus.Providers.Local;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Core.Text;

/// <summary>Searches local browser history, bookmarks and downloads from read-only profile snapshots.</summary>
public sealed class BrowserSearchProvider : ISearchProvider
{
    /// <summary>Provider identifier used by <c>source:browser</c>.</summary>
    public const string ProviderId = "browser";

    private static readonly IReadOnlySet<ResultKind> Supported =
        new HashSet<ResultKind>
        {
            ResultKind.WebPage,
            ResultKind.BrowserHistory,
            ResultKind.BrowserBookmark,
            ResultKind.BrowserDownload,
        };

    private readonly ISettingsService _settings;
    private readonly BrowserProfileLocator _locator;
    private readonly ILogger<BrowserSearchProvider> _logger;
    private readonly SemaphoreSlim _snapshotGate = new(1, 1);
    private IReadOnlyList<BrowserItem> _snapshot = [];
    private DateTimeOffset _snapshotUtc = DateTimeOffset.MinValue;
    private ProviderStatus _status = new(ProviderHealth.Ready, "Ready");

    /// <summary>Creates the provider.</summary>
    public BrowserSearchProvider(ISettingsService settings, ILogger<BrowserSearchProvider> logger)
        : this(settings, new BrowserProfileLocator(), logger)
    {
    }

    internal BrowserSearchProvider(
        ISettingsService settings,
        BrowserProfileLocator locator,
        ILogger<BrowserSearchProvider> logger)
    {
        _settings = settings;
        _locator = locator;
        _logger = logger;
    }

    /// <inheritdoc />
    public ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Browser",
        "Local Chrome, Edge and Firefox history, bookmarks and downloads.",
        IsRemote: false,
        RequiresCredentials: false,
        SupportedKinds: Supported);

    /// <inheritdoc />
    public ProviderStatus Status => _status;

    /// <inheritdoc />
    public bool CanHandle(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_settings.Current.Providers.Browser.Enabled || request.Query.IsEmpty)
        {
            return false;
        }

        if (request.Query.Sources.Contains(ProviderId))
        {
            return KindsAreCompatible(request.Query);
        }

        if (request.Mode is not (SearchMode.All or SearchMode.Local or SearchMode.Web or SearchMode.Resources))
        {
            return false;
        }

        return KindsAreCompatible(request.Query);
    }

    /// <inheritdoc />
    public async Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var snapshot = await GetSnapshotAsync(cancellationToken);
            var results = snapshot
                .Where(item => Matches(item, request.Query))
                .Select(item => ToResult(item, request.Query))
                .OrderByDescending(r => SortScore(r, request.Query))
                .ThenByDescending(r => r.ModifiedUtc ?? DateTimeOffset.MinValue)
                .Take(request.MaxResultsPerProvider)
                .ToList();

            stopwatch.Stop();
            _status = new ProviderStatus(
                ProviderHealth.Ready,
                $"{snapshot.Count:N0} browser entries",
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
            _logger.LogWarning(ex, "Browser search failed.");
            _status = new ProviderStatus(
                ProviderHealth.Error,
                "Browser data could not be read.",
                _status.LastSuccessUtc,
                DateTimeOffset.UtcNow,
                ex.Message);

            return ProviderResponse.Empty(
                ProviderId,
                Descriptor.DisplayName,
                ProviderOutcome.Failed,
                "Browser data could not be read.",
                ex.Message);
        }
    }

    /// <inheritdoc />
    public Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        if (!_settings.Current.Providers.Browser.Enabled)
        {
            _status = new ProviderStatus(ProviderHealth.Disabled, "Disabled");
            return Task.CompletedTask;
        }

        try
        {
            var count = _locator.Discover(_settings.Current).Count();
            _status = new ProviderStatus(
                ProviderHealth.Ready,
                count == 0 ? "No browser profiles found" : $"{count:N0} browser profiles available",
                _status.LastSuccessUtc,
                DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _status = new ProviderStatus(
                ProviderHealth.Error,
                "Browser profiles could not be inspected.",
                _status.LastSuccessUtc,
                DateTimeOffset.UtcNow,
                ex.Message);
        }

        return Task.CompletedTask;
    }

    private async Task<IReadOnlyList<BrowserItem>> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var ttl = TimeSpan.FromMinutes(ReadInt(_settings.Current.Providers.Browser, "snapshotMinutes", 2, 1, 60));
        if (DateTimeOffset.UtcNow - _snapshotUtc < ttl)
        {
            return _snapshot;
        }

        await _snapshotGate.WaitAsync(cancellationToken);
        try
        {
            if (DateTimeOffset.UtcNow - _snapshotUtc < ttl)
            {
                return _snapshot;
            }

            var snapshot = await Task.Run(() => BuildSnapshot(cancellationToken), cancellationToken);
            _snapshot = snapshot;
            _snapshotUtc = DateTimeOffset.UtcNow;
            return snapshot;
        }
        finally
        {
            _snapshotGate.Release();
        }
    }

    private IReadOnlyList<BrowserItem> BuildSnapshot(CancellationToken cancellationToken)
    {
        var provider = _settings.Current.Providers.Browser;
        var includeHistory = ReadBool(provider, "history", defaultValue: true);
        var includeBookmarks = ReadBool(provider, "bookmarks", defaultValue: true);
        var includeDownloads = ReadBool(provider, "downloads", defaultValue: true);
        var disabledProfiles = ReadSet(provider, "disabledProfiles");
        var items = new List<BrowserItem>();

        foreach (var profile in _locator.Discover(_settings.Current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (disabledProfiles.Contains(profile.Id)
                || !ReadBool(provider, profile.Family.OptionKey, defaultValue: true))
            {
                continue;
            }

            try
            {
                if (profile.Family.IsChromium)
                {
                    if (includeHistory && profile.HistoryPath is { } history)
                    {
                        items.AddRange(ReadChromiumHistory(profile, history, cancellationToken));
                    }

                    if (includeDownloads && profile.HistoryPath is { } downloadDb)
                    {
                        items.AddRange(ReadChromiumDownloads(profile, downloadDb, cancellationToken));
                    }

                    if (includeBookmarks && profile.BookmarksPath is { } bookmarks)
                    {
                        items.AddRange(ReadChromiumBookmarks(profile, bookmarks, cancellationToken));
                    }
                }
                else
                {
                    if (profile.PlacesPath is { } places)
                    {
                        if (includeHistory)
                        {
                            items.AddRange(ReadFirefoxHistory(profile, places, cancellationToken));
                        }

                        if (includeBookmarks)
                        {
                            items.AddRange(ReadFirefoxBookmarks(profile, places, cancellationToken));
                        }

                        if (includeDownloads)
                        {
                            items.AddRange(ReadFirefoxDownloads(profile, places, cancellationToken));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or SqliteException or JsonException or ArgumentException)
            {
                _logger.LogDebug(ex, "Skipping unreadable browser profile {Profile}.", profile.Id);
            }
        }

        return [.. items
            .DistinctBy(i => (i.Kind, i.Location.ToLowerInvariant(), i.Profile.Id.ToLowerInvariant()))
            .OrderByDescending(i => i.Timestamp ?? DateTimeOffset.MinValue)
            .Take(ReadInt(provider, "snapshotLimit", 10_000, 100, 100_000))];
    }

    private static IReadOnlyList<BrowserItem> ReadChromiumHistory(
        BrowserProfile profile, string path, CancellationToken cancellationToken) =>
        WithSnapshot(path, connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT url, COALESCE(NULLIF(title, ''), url), last_visit_time, visit_count
                FROM urls
                WHERE url IS NOT NULL AND url <> ''
                ORDER BY last_visit_time DESC
                LIMIT 4000;
                """;

            var rows = new List<BrowserItem>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = reader.GetString(0);
                if (!IsHttpUrl(url, out var uri))
                {
                    continue;
                }

                rows.Add(new BrowserItem(
                    ResultKind.BrowserHistory,
                    reader.GetString(1),
                    uri.AbsoluteUri,
                    uri.Host,
                    null,
                    ChromeTime(reader.GetInt64(2)),
                    reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    null,
                    profile));
            }

            return rows;
        });

    private static IReadOnlyList<BrowserItem> ReadChromiumDownloads(
        BrowserProfile profile, string path, CancellationToken cancellationToken) =>
        WithSnapshot(path, connection =>
        {
            var columns = ReadColumns(connection, "downloads");
            if (columns.Count == 0)
            {
                return [];
            }

            string Column(params string[] names) =>
                names.FirstOrDefault(n => columns.Contains(n, StringComparer.OrdinalIgnoreCase)) is { } name
                    ? "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]"
                    : "NULL";

            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT {Column("target_path", "current_path", "full_path")} AS target_path,
                       {Column("tab_url", "site_url", "referrer")} AS tab_url,
                       {Column("site_url", "tab_url", "referrer")} AS site_url,
                       {Column("start_time")} AS start_time,
                       {Column("received_bytes")} AS received_bytes,
                       {Column("total_bytes")} AS total_bytes
                FROM downloads
                ORDER BY start_time DESC
                LIMIT 2000;
                """;

            var rows = new List<BrowserItem>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = GetString(reader, 0);
                var url = FirstHttp(GetString(reader, 1), GetString(reader, 2));
                if (string.IsNullOrWhiteSpace(target) && url is null)
                {
                    continue;
                }

                var title = !string.IsNullOrWhiteSpace(target) ? Path.GetFileName(target) : url!.Host;
                var location = !string.IsNullOrWhiteSpace(target) ? target! : url!.AbsoluteUri;
                rows.Add(new BrowserItem(
                    ResultKind.BrowserDownload,
                    title.Length == 0 ? location : title,
                    location,
                    !string.IsNullOrWhiteSpace(target) ? Path.GetDirectoryName(target) : url?.Host,
                    FileKindMap.NormalizeExtension(target),
                    reader.IsDBNull(3) ? null : ChromeTime(reader.GetInt64(3)),
                    null,
                    ReadDownloadSize(reader, receivedOrdinal: 4, totalOrdinal: 5),
                    profile,
                    url?.AbsoluteUri));
            }

            return rows;
        });

    private static IReadOnlyList<BrowserItem> ReadChromiumBookmarks(
        BrowserProfile profile, string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var document = JsonDocument.Parse(stream);
        if (!document.RootElement.TryGetProperty("roots", out var roots))
        {
            return [];
        }

        var rows = new List<BrowserItem>();
        foreach (var root in roots.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            WalkChromiumBookmarkNode(profile, root.Value, root.Name, rows, cancellationToken);
        }

        return rows;
    }

    private static void WalkChromiumBookmarkNode(
        BrowserProfile profile,
        JsonElement node,
        string folder,
        List<BrowserItem> rows,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var type = GetJsonString(node, "type");
        if (type == "url" && GetJsonString(node, "url") is { } rawUrl && IsHttpUrl(rawUrl, out var uri))
        {
            var title = GetJsonString(node, "name") ?? uri.Host;
            rows.Add(new BrowserItem(
                ResultKind.BrowserBookmark,
                title,
                uri.AbsoluteUri,
                folder,
                null,
                ChromeTimeString(GetJsonString(node, "date_added")),
                null,
                null,
                profile));
            return;
        }

        if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            var name = GetJsonString(node, "name");
            var nextFolder = string.IsNullOrWhiteSpace(name) ? folder : folder + "/" + name;
            foreach (var child in children.EnumerateArray())
            {
                WalkChromiumBookmarkNode(profile, child, nextFolder, rows, cancellationToken);
            }
        }
    }

    private static IReadOnlyList<BrowserItem> ReadFirefoxHistory(
        BrowserProfile profile, string path, CancellationToken cancellationToken) =>
        WithSnapshot(path, connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT url, COALESCE(NULLIF(title, ''), url), last_visit_date, visit_count
                FROM moz_places
                WHERE url IS NOT NULL AND url <> '' AND last_visit_date IS NOT NULL
                ORDER BY last_visit_date DESC
                LIMIT 4000;
                """;

            var rows = new List<BrowserItem>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = reader.GetString(0);
                if (!IsHttpUrl(url, out var uri))
                {
                    continue;
                }

                rows.Add(new BrowserItem(
                    ResultKind.BrowserHistory,
                    reader.GetString(1),
                    uri.AbsoluteUri,
                    uri.Host,
                    null,
                    reader.IsDBNull(2) ? null : FirefoxTime(reader.GetInt64(2)),
                    reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    null,
                    profile));
            }

            return rows;
        });

    private static IReadOnlyList<BrowserItem> ReadFirefoxBookmarks(
        BrowserProfile profile, string path, CancellationToken cancellationToken) =>
        WithSnapshot(path, connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT p.url, COALESCE(NULLIF(b.title, ''), NULLIF(p.title, ''), p.url), b.dateAdded
                FROM moz_bookmarks b
                JOIN moz_places p ON p.id = b.fk
                WHERE b.type = 1 AND p.url IS NOT NULL AND p.url <> ''
                ORDER BY b.dateAdded DESC
                LIMIT 4000;
                """;

            var rows = new List<BrowserItem>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = reader.GetString(0);
                if (!IsHttpUrl(url, out var uri))
                {
                    continue;
                }

                rows.Add(new BrowserItem(
                    ResultKind.BrowserBookmark,
                    reader.GetString(1),
                    uri.AbsoluteUri,
                    uri.Host,
                    null,
                    reader.IsDBNull(2) ? null : FirefoxTime(reader.GetInt64(2)),
                    null,
                    null,
                    profile));
            }

            return rows;
        });

    private static IReadOnlyList<BrowserItem> ReadFirefoxDownloads(
        BrowserProfile profile, string path, CancellationToken cancellationToken) =>
        WithSnapshot(path, connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT p.url, COALESCE(NULLIF(p.title, ''), p.url), a.content, a.dateAdded
                FROM moz_annos a
                JOIN moz_anno_attributes aa ON aa.id = a.anno_attribute_id
                JOIN moz_places p ON p.id = a.place_id
                WHERE aa.name = 'downloads/destinationFileURI'
                ORDER BY a.dateAdded DESC
                LIMIT 2000;
                """;

            var rows = new List<BrowserItem>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = IsHttpUrl(reader.GetString(0), out var uri) ? uri : null;
                var target = FilePathFromUri(GetString(reader, 2));
                if (string.IsNullOrWhiteSpace(target) && url is null)
                {
                    continue;
                }

                var location = !string.IsNullOrWhiteSpace(target) ? target! : url!.AbsoluteUri;
                rows.Add(new BrowserItem(
                    ResultKind.BrowserDownload,
                    !string.IsNullOrWhiteSpace(target) ? Path.GetFileName(target) : reader.GetString(1),
                    location,
                    !string.IsNullOrWhiteSpace(target) ? Path.GetDirectoryName(target) : url?.Host,
                    FileKindMap.NormalizeExtension(target),
                    reader.IsDBNull(3) ? null : FirefoxTime(reader.GetInt64(3)),
                    null,
                    null,
                    profile,
                    url?.AbsoluteUri));
            }

            return rows;
        });

    private static bool Matches(BrowserItem item, SearchQuery query)
    {
        if (query.Kinds.Count > 0 && !query.Kinds.Any(kind => KindMatches(item.Kind, kind)))
        {
            return false;
        }

        if (query.Extensions.Count > 0
            && (item.Extension is not { Length: > 0 } ext || !query.Extensions.Contains(ext)))
        {
            return false;
        }

        if (query.Modified is { } modified
            && (item.Timestamp is not { } timestamp || !modified.Contains(timestamp)))
        {
            return false;
        }

        if (query.Sizes.Count > 0
            && (item.SizeBytes is not { } size || query.Sizes.Any(filter => !filter.Matches(size))))
        {
            return false;
        }

        foreach (var fragment in query.PathFragments)
        {
            if (!item.SearchText.Contains(TextNormalizer.Normalize(fragment), StringComparison.Ordinal))
            {
                return false;
            }
        }

        foreach (var token in query.NegatedTokens)
        {
            if (item.SearchText.Contains(token.Normalized, StringComparison.Ordinal))
            {
                return false;
            }
        }

        foreach (var token in query.PositiveTokens)
        {
            var matched = token.Match switch
            {
                TokenMatch.Phrase => item.SearchText.Contains(token.Normalized, StringComparison.Ordinal),
                TokenMatch.Wildcard => FuzzyMatcher.WildcardMatch(token.Normalized, TextNormalizer.Normalize(item.Title))
                    || FuzzyMatcher.WildcardMatch(token.Normalized, TextNormalizer.Normalize(item.Location)),
                _ => item.SearchText.Contains(token.Normalized, StringComparison.Ordinal)
                    || TextNormalizer.Tokenize(item.Title).Any(t => t.StartsWith(token.Normalized, StringComparison.Ordinal)),
            };

            if (!matched)
            {
                return false;
            }
        }

        return true;
    }

    private static SearchResult ToResult(BrowserItem item, SearchQuery query)
    {
        var isUrl = item.Kind is ResultKind.BrowserHistory or ResultKind.BrowserBookmark;
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ResultMetadataKeys.Browser] = item.Profile.Family.DisplayName,
            [ResultMetadataKeys.BrowserProfile] = item.Profile.Name,
        };

        if (item.VisitCount is { } visits)
        {
            metadata[ResultMetadataKeys.VisitCount] = visits.ToString("N0", CultureInfo.InvariantCulture);
        }

        if (item.SourceUrl is { Length: > 0 } sourceUrl)
        {
            metadata["sourceUrl"] = sourceUrl;
        }

        var capabilities = ResultCapabilities.Open | ResultCapabilities.Pin;
        if (isUrl)
        {
            capabilities |= ResultCapabilities.CopyUrl;
        }
        else
        {
            capabilities |= ResultCapabilities.CopyPath | ResultCapabilities.RevealInExplorer | ResultCapabilities.OpenContainingFolder;
            if (item.SourceUrl is { Length: > 0 })
            {
                capabilities |= ResultCapabilities.CopyUrl;
            }
        }

        return new SearchResult
        {
            Id = "browser:" + StableId(item.Kind + "|" + item.Profile.Id + "|" + item.Location),
            SourceId = ProviderId,
            SourceName = "Browser",
            Title = string.IsNullOrWhiteSpace(item.Title) ? item.Location : System.Net.WebUtility.HtmlDecode(item.Title),
            Subtitle = item.Subtitle,
            Kind = item.Kind,
            Location = item.Location,
            Extension = item.Extension,
            SizeBytes = item.SizeBytes,
            ModifiedUtc = item.Timestamp,
            ProviderScore = Score(item, query),
            RelevanceScore = Score(item, query),
            Metadata = metadata,
            Capabilities = capabilities,
            Preview = isUrl ? PreviewKind.Remote : PreviewKind.None,
            Availability = ResolveAvailability(item),
        };
    }

    private static double SortScore(SearchResult result, SearchQuery query) => query.Sort switch
    {
        SearchSort.DateAscending => -(result.ModifiedUtc?.ToUnixTimeMilliseconds() ?? long.MaxValue),
        SearchSort.SizeDescending => result.SizeBytes ?? 0,
        SearchSort.SizeAscending => -(result.SizeBytes ?? long.MaxValue),
        SearchSort.NameAscending => -string.GetHashCode(result.Title, StringComparison.OrdinalIgnoreCase),
        _ => result.ProviderScore,
    };

    private static double Score(BrowserItem item, SearchQuery query)
    {
        var score = item.Kind switch
        {
            ResultKind.BrowserBookmark => 0.74,
            ResultKind.BrowserDownload => 0.62,
            _ => 0.55,
        };

        foreach (var token in query.PositiveTokens)
        {
            if (TextNormalizer.Normalize(item.Title).Contains(token.Normalized, StringComparison.Ordinal))
            {
                score += 0.12;
            }
            else if (item.SearchText.Contains(token.Normalized, StringComparison.Ordinal))
            {
                score += 0.05;
            }
        }

        if (item.VisitCount is { } visits && visits > 1)
        {
            score += Math.Min(0.12, Math.Log10(visits + 1) * 0.04);
        }

        return Math.Clamp(score, 0, 1);
    }

    private static bool KindsAreCompatible(SearchQuery query) =>
        query.Kinds.Count == 0 || query.Kinds.Any(k => Supported.Contains(k));

    private static bool KindMatches(ResultKind itemKind, ResultKind requested) =>
        itemKind == requested
        || (requested == ResultKind.WebPage
            && itemKind is ResultKind.BrowserHistory or ResultKind.BrowserBookmark);

    private static ResultAvailability ResolveAvailability(BrowserItem item)
    {
        if (item.Kind is ResultKind.BrowserHistory or ResultKind.BrowserBookmark)
        {
            return ResultAvailability.Unverified;
        }

        try
        {
            return File.Exists(item.Location) ? ResultAvailability.Available : ResultAvailability.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ResultAvailability.Missing;
        }
    }

    private static T WithSnapshot<T>(string sourcePath, Func<SqliteConnection, T> read)
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), "nexus-browser-snapshots");
        Directory.CreateDirectory(tempDirectory);
        var temp = Path.Combine(tempDirectory, Guid.NewGuid().ToString("N") + ".sqlite");

        try
        {
            using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                source.CopyTo(destination);
            }

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = temp,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
            }.ToString();

            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            return read(connection);
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static IReadOnlySet<string> ReadColumns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(" + table + ");";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static string? GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static long? ReadDownloadSize(SqliteDataReader reader, int receivedOrdinal, int totalOrdinal)
    {
        var total = reader.IsDBNull(totalOrdinal) ? 0 : reader.GetInt64(totalOrdinal);
        var received = reader.IsDBNull(receivedOrdinal) ? 0 : reader.GetInt64(receivedOrdinal);
        var value = total > 0 ? total : received;
        return value > 0 ? value : null;
    }

    private static bool IsHttpUrl(string? value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out uri!)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return true;
        }

        uri = null!;
        return false;
    }

    private static Uri? FirstHttp(params string?[] values)
    {
        foreach (var value in values)
        {
            if (IsHttpUrl(value, out var uri))
            {
                return uri;
            }
        }

        return null;
    }

    private static string? FilePathFromUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            return uri.LocalPath;
        }

        return value;
    }

    private static DateTimeOffset? ChromeTime(long microsSince1601)
    {
        if (microsSince1601 <= 0)
        {
            return null;
        }

        try
        {
            return new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero)
                .AddMilliseconds(microsSince1601 / 1000.0);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateTimeOffset? ChromeTimeString(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros)
            ? ChromeTime(micros)
            : null;

    private static DateTimeOffset? FirefoxTime(long microsSinceUnix)
    {
        if (microsSinceUnix <= 0)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(microsSinceUnix / 1000);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? GetJsonString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadBool(ProviderSettings settings, string key, bool defaultValue)
    {
        if (!settings.Options.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        var trimmed = value.Trim();
        if (trimmed == "1")
        {
            return true;
        }

        if (trimmed == "0")
        {
            return false;
        }

        return bool.TryParse(trimmed, out var parsed) ? parsed : defaultValue;
    }

    private static int ReadInt(ProviderSettings settings, string key, int defaultValue, int min, int max)
    {
        if (settings.Options.TryGetValue(key, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return Math.Clamp(parsed, min, max);
        }

        return defaultValue;
    }

    private static HashSet<string> ReadSet(ProviderSettings settings, string key) =>
        settings.Options.TryGetValue(key, out var value)
            ? [.. value.Split([';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static string StableId(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
    }

    private sealed record BrowserItem(
        ResultKind Kind,
        string Title,
        string Location,
        string? Subtitle,
        string? Extension,
        DateTimeOffset? Timestamp,
        long? VisitCount,
        long? SizeBytes,
        BrowserProfile Profile,
        string? SourceUrl = null)
    {
        public string SearchText { get; } = TextNormalizer.Normalize(
            string.Join(' ', Title, Location, Subtitle, Extension, Profile.Family.DisplayName, Profile.Name, SourceUrl));
    }
}

internal sealed record BrowserFamily(string Id, string DisplayName, string OptionKey, bool IsChromium)
{
    public static BrowserFamily Chrome { get; } = new("chrome", "Chrome", "chrome", IsChromium: true);

    public static BrowserFamily Edge { get; } = new("edge", "Edge", "edge", IsChromium: true);

    public static BrowserFamily Firefox { get; } = new("firefox", "Firefox", "firefox", IsChromium: false);
}

internal sealed record BrowserProfile(
    BrowserFamily Family,
    string Name,
    string ProfilePath,
    string? HistoryPath,
    string? BookmarksPath,
    string? PlacesPath)
{
    public string Id => Family.Id + ":" + Name;
}

internal sealed class BrowserProfileLocator
{
    public IEnumerable<BrowserProfile> Discover(NexusSettings settings)
    {
        var provider = settings.Providers.Browser;
        foreach (var profile in DiscoverChromium(BrowserFamily.Chrome, ReadRoot(provider, "chromeRoot", ChromeRoot())))
        {
            yield return profile;
        }

        foreach (var profile in DiscoverChromium(BrowserFamily.Edge, ReadRoot(provider, "edgeRoot", EdgeRoot())))
        {
            yield return profile;
        }

        foreach (var profile in DiscoverFirefox(ReadRoot(provider, "firefoxRoot", FirefoxRoot())))
        {
            yield return profile;
        }
    }

    private static IEnumerable<BrowserProfile> DiscoverChromium(BrowserFamily family, string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            yield break;
        }

        foreach (var directory in CandidateProfileDirectories(root))
        {
            var history = Path.Combine(directory, "History");
            var bookmarks = Path.Combine(directory, "Bookmarks");
            if (!File.Exists(history) && !File.Exists(bookmarks))
            {
                continue;
            }

            var name = Path.GetFileName(directory);
            if (name.Equals("System Profile", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            yield return new BrowserProfile(
                family,
                name,
                directory,
                File.Exists(history) ? history : null,
                File.Exists(bookmarks) ? bookmarks : null,
                null);
        }
    }

    private static IEnumerable<BrowserProfile> DiscoverFirefox(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            yield break;
        }

        foreach (var directory in CandidateProfileDirectories(root))
        {
            var places = Path.Combine(directory, "places.sqlite");
            if (!File.Exists(places))
            {
                continue;
            }

            yield return new BrowserProfile(
                BrowserFamily.Firefox,
                Path.GetFileName(directory),
                directory,
                null,
                null,
                places);
        }
    }

    private static IEnumerable<string> CandidateProfileDirectories(string root)
    {
        if (DirectoryContainsProfile(root))
        {
            yield return root;
        }

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            yield break;
        }

        foreach (var directory in directories)
        {
            if (DirectoryContainsProfile(directory))
            {
                yield return directory;
            }
        }
    }

    private static bool DirectoryContainsProfile(string directory)
    {
        try
        {
            return File.Exists(Path.Combine(directory, "History"))
                || File.Exists(Path.Combine(directory, "Bookmarks"))
                || File.Exists(Path.Combine(directory, "places.sqlite"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string? ReadRoot(ProviderSettings settings, string key, string? defaultValue) =>
        settings.Options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? Environment.ExpandEnvironmentVariables(value.Trim())
            : defaultValue;

    private static string? ChromeRoot() =>
        CombineSpecial(Environment.SpecialFolder.LocalApplicationData, @"Google\Chrome\User Data");

    private static string? EdgeRoot() =>
        CombineSpecial(Environment.SpecialFolder.LocalApplicationData, @"Microsoft\Edge\User Data");

    private static string? FirefoxRoot() =>
        CombineSpecial(Environment.SpecialFolder.ApplicationData, @"Mozilla\Firefox\Profiles");

    private static string? CombineSpecial(Environment.SpecialFolder folder, string relative)
    {
        var root = Environment.GetFolderPath(folder);
        return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, relative);
    }
}
