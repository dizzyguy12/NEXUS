namespace Nexus.Storage;

using System.Globalization;
using System.Text;
using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Core.Text;

/// <summary>The SQL text and parameters for one index query.</summary>
/// <param name="Sql">Parameterized statement.</param>
/// <param name="Parameters">Parameter values keyed by name, including the leading <c>$</c>.</param>
/// <param name="UsesFullText">True when the statement joins the FTS table.</param>
public sealed record IndexQuery(string Sql, IReadOnlyDictionary<string, object?> Parameters, bool UsesFullText);

/// <summary>
/// Translates a parsed <see cref="SearchQuery"/> into SQL. Every user-supplied value is
/// bound as a parameter — no query text is ever concatenated into the statement — and
/// FTS terms are quoted so that operator characters typed by the user are treated as
/// literal text rather than as MATCH syntax.
/// </summary>
public static class IndexQueryBuilder
{
    /// <summary>Column weights for BM25: a name hit outweighs a path hit, which outweighs content.</summary>
    private const string Bm25Weights = "10.0, 4.0, 1.0";

    /// <summary>Shortest fragment the trigram index can answer.</summary>
    private const int TrigramMinimumLength = 3;


    /// <summary>The full projection of an index row, shared by every read path.</summary>
    internal const string FileColumns = """
        f.id, f.location_id, f.path, f.directory, f.name, f.name_norm, f.stem_norm,
        f.extension, f.kind, f.is_directory, f.size_bytes, f.created_utc,
        f.modified_utc, f.indexed_utc, f.project_id, f.state, f.fingerprint,
        f.file_identity, f.volume_serial
        """;

    /// <summary>Search-only projection that appends OCR state after the base file columns.</summary>
    internal const string SearchColumns = FileColumns + """
        ,
        (SELECT o.status FROM ocr_results o WHERE o.file_id = f.id) AS ocr_status,
        (SELECT o.engine FROM ocr_results o WHERE o.file_id = f.id) AS ocr_engine,
        (SELECT o.mean_confidence FROM ocr_results o WHERE o.file_id = f.id) AS ocr_confidence
        """;

    /// <summary>Column index of the normalized text score in search result projections.</summary>
    internal const int SearchScoreColumn = 22;

    /// <summary>Column index of snippet/archive text in search result projections.</summary>
    internal const int SearchSnippetColumn = 23;

    /// <summary>Builds the statement that answers <paramref name="query"/>.</summary>
    public static IndexQuery Build(SearchQuery query, SearchMode mode, int limit)
    {
        ArgumentNullException.ThrowIfNull(query);

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        var where = new List<string>();
        var positive = query.PositiveTokens
            .Where(t => t.Match != TokenMatch.Wildcard)
            .ToList();

        AppendKindFilter(query, mode, where, parameters);
        AppendExtensionFilter(query, where, parameters);
        AppendPathFilter(query, where, parameters);
        AppendWildcardFilter(query, where, parameters);
        AppendDateFilters(query, where, parameters);
        AppendSizeFilters(query, where, parameters);
        AppendMetadataFilters(query, where, parameters);
        AppendResourceFileFilters(query, where, parameters);
        AppendProjectFilter(query, where, parameters);
        AppendNegationFilter(query, where, parameters);

        parameters["$limit"] = limit;

        // Filter-only queries (for example `*.blend` or `modified:today`) are answered by
        // enumerating the index in sort order. There is no text to score.
        if (positive.Count == 0)
        {
            var sql = $"""
                SELECT {SearchColumns}, 0.0 AS text_score, NULL AS snippet
                FROM files f
                {BuildWhereClause(where)}
                ORDER BY {BuildOrderBy(query.Sort)}
                LIMIT $limit;
                """;
            return new IndexQuery(sql, parameters, UsesFullText: false);
        }

        parameters["$match"] = BuildMatchExpression(positive, query.NegatedTokens);

        // FTS5 scores by `rank`, and its weights are set per query through `rank MATCH`.
        // Scoring once and reading the value back beats calling bm25() four times per row
        // (three in the projection, one in the sort), which is what this used to do.
        //
        // Filters stay in the same statement rather than being applied to a pre-limited
        // slice: a selective filter over a common term has to be able to reach matches
        // that a top-N-by-score cut would have discarded.
        parameters["$rank"] = $"bm25({Bm25Weights})";

        var fullText = $"""
            SELECT {SearchColumns},
                   -- BM25 is negative and more negative is better. Negating gives a
                   -- positive magnitude; s/(s+k) folds it monotonically into 0..1 so the
                   -- ranking layer can blend it with scores from other providers.
                   (-files_fts.rank) / ((-files_fts.rank) + 8.0) AS text_score,
                   snippet(files_fts, 2, '<<', '>>', '…', 18) AS snippet
            FROM files_fts
            JOIN files f ON f.id = files_fts.rowid
            WHERE files_fts MATCH $match
            AND rank MATCH $rank
            {(where.Count > 0 ? "AND " + string.Join(" AND ", where) : string.Empty)}
            ORDER BY {(query.Sort == SearchSort.Relevance ? "files_fts.rank" : BuildOrderBy(query.Sort))}
            LIMIT $limit;
            """;

        return new IndexQuery(fullText, parameters, UsesFullText: true);
    }

    /// <summary>
    /// Builds a substring fallback over file names and paths.
    ///
    /// The main index tokenises on word boundaries, so a fragment that sits inside a word
    /// ("wing" in "WebSwing") needs a different index. This runs against the trigram index
    /// added in schema v8, which answers a substring match by seeking rather than by
    /// reading every row. It runs only when the full-text pass under-delivers.
    /// </summary>
    public static IndexQuery BuildSubstringFallback(SearchQuery query, SearchMode mode, int limit)
    {
        ArgumentNullException.ThrowIfNull(query);

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        var where = new List<string>();

        AppendKindFilter(query, mode, where, parameters);
        AppendExtensionFilter(query, where, parameters);
        AppendPathFilter(query, where, parameters);
        AppendDateFilters(query, where, parameters);
        AppendSizeFilters(query, where, parameters);
        AppendMetadataFilters(query, where, parameters);
        AppendResourceFileFilters(query, where, parameters);
        AppendProjectFilter(query, where, parameters);
        AppendNegationFilter(query, where, parameters);

        // The trigram tokeniser cannot answer a fragment shorter than three characters,
        // which is also the point below which a substring search stops being useful.
        var fragments = query.PositiveTokens
            .Where(t => t.Normalized.Length >= TrigramMinimumLength)
            .Select(t => t.Normalized)
            .Distinct(StringComparer.Ordinal)
            .Take(6)
            .ToList();

        if (fragments.Count == 0)
        {
            return new IndexQuery(string.Empty, parameters, UsesFullText: false);
        }

        // Every fragment must appear somewhere in the name, stem or path. Quoting makes
        // each one a literal substring rather than an FTS expression, so a query
        // containing AND, OR, NEAR or a quote character cannot change the query's shape.
        parameters["$trigram"] = string.Join(
            " AND ",
            fragments.Select(f => "\"" + f.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));
        parameters["$limit"] = limit;

        // No ORDER BY when the caller wants relevance: this pass exists to find candidates
        // the full-text index missed, and RelevanceRanker decides the order afterwards.
        // An explicit user sort is still honoured, because then the order is the answer.
        var ordering = query.Sort == SearchSort.Relevance
            ? string.Empty
            : $"ORDER BY {BuildOrderBy(query.Sort)}" + Environment.NewLine;

        var sql = $"""
            SELECT {SearchColumns}, 0.0 AS text_score, NULL AS snippet
            FROM files_trigram
            JOIN files f ON f.id = files_trigram.rowid
            WHERE files_trigram MATCH $trigram
            {(where.Count > 0 ? "AND " + string.Join(" AND ", where) : string.Empty)}
            {ordering}LIMIT $limit;
            """;

        return new IndexQuery(sql, parameters, UsesFullText: false);
    }

    /// <summary>
    /// Builds a deliberately broad candidate query for bounded typo recovery. The final
    /// edit-distance check runs in managed code; this SQL only narrows the universe to
    /// rows that share a short prefix with at least one user token.
    ///
    /// It is deliberately unordered: every candidate is re-scored by edit distance anyway,
    /// so sorting here would only make SQLite do avoidable work before the limit applies.
    /// </summary>
    public static IndexQuery BuildFuzzyCandidateQuery(SearchQuery query, SearchMode mode, int limit)
    {
        ArgumentNullException.ThrowIfNull(query);

        var tokens = query.PositiveTokens
            .Where(t => t.Match != TokenMatch.Wildcard && t.Normalized.Length >= 3)
            .Select(t => t.Normalized)
            .Distinct(StringComparer.Ordinal)
            .Take(6)
            .ToList();
        if (tokens.Count == 0)
        {
            return new IndexQuery(string.Empty, new Dictionary<string, object?>(), UsesFullText: true);
        }

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        var where = new List<string>();

        AppendKindFilter(query, mode, where, parameters);
        AppendExtensionFilter(query, where, parameters);
        AppendPathFilter(query, where, parameters);
        AppendDateFilters(query, where, parameters);
        AppendSizeFilters(query, where, parameters);
        AppendMetadataFilters(query, where, parameters);
        AppendResourceFileFilters(query, where, parameters);
        AppendProjectFilter(query, where, parameters);
        AppendNegationFilter(query, where, parameters);

        parameters["$fuzzyMatch"] = BuildFuzzyPrefixExpression(tokens);
        parameters["$limit"] = limit;

        var sql = $"""
            SELECT {SearchColumns}, 0.0 AS text_score, NULL AS snippet
            FROM files_fts
            JOIN files f ON f.id = files_fts.rowid
            WHERE files_fts MATCH $fuzzyMatch
            {(where.Count > 0 ? "AND " + string.Join(" AND ", where) : string.Empty)}
            LIMIT $limit;
            """;

        return new IndexQuery(sql, parameters, UsesFullText: true);
    }

    /// <summary>
    /// Builds the query that finds archives whose member names match. This is what makes
    /// searching for "web swing" surface <c>ExpressiveAnimations.zip</c>.
    /// </summary>
    public static IndexQuery BuildArchiveQuery(SearchQuery query, int limit)
    {
        ArgumentNullException.ThrowIfNull(query);

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        var conditions = new List<string>();
        var filters = new List<string>();
        var index = 0;

        foreach (var token in query.PositiveTokens)
        {
            if (token.Normalized.Length < 3)
            {
                continue;
            }

            var name = $"$a{index++}";
            parameters[name] = "%" + EscapeLike(token.Normalized) + "%";
            conditions.Add($"a.entry_name LIKE {name} ESCAPE '\\'");
        }

        AppendArchiveResourceFilters(query, conditions, parameters, ref index);

        if (conditions.Count == 0)
        {
            return new IndexQuery(string.Empty, parameters, UsesFullText: false);
        }

        AppendKindFilter(query, SearchMode.All, filters, parameters);
        if (query.ResourceFormats.Count == 0)
        {
            AppendExtensionFilter(query, filters, parameters);
        }
        AppendPathFilter(query, filters, parameters);
        AppendWildcardFilter(query, filters, parameters);
        AppendDateFilters(query, filters, parameters);
        AppendSizeFilters(query, filters, parameters);
        AppendMetadataFilters(query, filters, parameters);
        AppendResourceFileFilters(query, filters, parameters);
        AppendProjectFilter(query, filters, parameters);
        AppendNegationFilter(query, filters, parameters);

        parameters["$limit"] = limit;
        var sql = $"""
            SELECT {SearchColumns}, 0.0 AS text_score, MIN(a.entry_name) AS snippet
            FROM archive_entries a
            JOIN files f ON f.id = a.file_id
            WHERE {string.Join(" AND ", conditions.Concat(filters))}
            GROUP BY f.id
            ORDER BY f.modified_utc DESC
            LIMIT $limit;
            """;

        return new IndexQuery(sql, parameters, UsesFullText: false);
    }

    /// <summary>
    /// Composes the FTS5 MATCH expression. Terms are quoted (making them literal phrases)
    /// and given a prefix marker, and each term is OR-ed with its stem so that
    /// <c>animations</c> also finds <c>animation</c>.
    /// </summary>
    internal static string BuildMatchExpression(
        IReadOnlyList<SearchToken> positive,
        IReadOnlyList<SearchToken> negated)
    {
        var builder = new StringBuilder();

        foreach (var token in positive)
        {
            if (builder.Length > 0)
            {
                builder.Append(" AND ");
            }

            if (token.Match == TokenMatch.Phrase)
            {
                builder.Append(TextNormalizer.EscapeFtsLiteral(token.Normalized));
                continue;
            }

            var stem = TextNormalizer.Stem(token.Normalized);
            builder.Append('(')
                   .Append(TextNormalizer.EscapeFtsLiteral(token.Normalized)).Append('*');

            if (!string.Equals(stem, token.Normalized, StringComparison.Ordinal) && stem.Length >= 3)
            {
                builder.Append(" OR ").Append(TextNormalizer.EscapeFtsLiteral(stem)).Append('*');
            }

            builder.Append(')');
        }

        foreach (var token in negated)
        {
            if (token.Normalized.Length == 0)
            {
                continue;
            }

            // FTS5 requires something on the left of NOT; positive.Count > 0 is
            // guaranteed by the caller before a MATCH expression is built at all.
            builder.Append(" NOT ").Append(TextNormalizer.EscapeFtsLiteral(token.Normalized));
        }

        return builder.ToString();
    }

    private static string BuildFuzzyPrefixExpression(IReadOnlyList<string> tokens)
    {
        var builder = new StringBuilder();
        foreach (var token in tokens)
        {
            if (builder.Length > 0)
            {
                builder.Append(" OR ");
            }

            var prefixLength = token.Length >= 5 ? 3 : 2;
            var prefix = token[..Math.Min(prefixLength, token.Length)];
            builder.Append(TextNormalizer.EscapeFtsLiteral(prefix)).Append('*');
        }

        return builder.ToString();
    }

    private static void AppendKindFilter(
        SearchQuery query, SearchMode mode, List<string> where, Dictionary<string, object?> parameters)
    {
        var kinds = new HashSet<ResultKind>(query.Kinds);
        var modeKinds = SearchModes.RestrictedKinds(mode);

        if (modeKinds is not null)
        {
            // A mode narrows the query; when the user also typed type:, intersect them so
            // `type:video` inside Code mode correctly yields nothing rather than ignoring one.
            kinds = kinds.Count == 0
                ? [.. modeKinds]
                : [.. kinds.Intersect(modeKinds)];

            if (kinds.Count == 0)
            {
                where.Add("1 = 0");
                return;
            }
        }

        if (kinds.Count == 0)
        {
            return;
        }

        var names = new List<string>(kinds.Count);
        var i = 0;
        foreach (var kind in kinds)
        {
            var name = $"$kind{i++}";
            parameters[name] = (int)kind;
            names.Add(name);
        }

        where.Add($"f.kind IN ({string.Join(", ", names)})");
    }

    private static void AppendExtensionFilter(
        SearchQuery query, List<string> where, Dictionary<string, object?> parameters)
    {
        if (query.Extensions.Count == 0)
        {
            return;
        }

        var names = new List<string>();
        var i = 0;
        foreach (var ext in query.Extensions)
        {
            var name = $"$ext{i++}";
            parameters[name] = FileKindMap.NormalizeExtension(ext);
            names.Add(name);
        }

        where.Add($"f.extension IN ({string.Join(", ", names)})");
    }

    private static void AppendPathFilter(
        SearchQuery query, List<string> where, Dictionary<string, object?> parameters)
    {
        var i = 0;
        foreach (var fragment in query.PathFragments)
        {
            if (string.IsNullOrWhiteSpace(fragment))
            {
                continue;
            }

            var name = $"$path{i++}";
            parameters[name] = "%" + EscapeLike(fragment.Trim()) + "%";
            where.Add($"f.path LIKE {name} ESCAPE '\\'");
        }
    }

    private static void AppendWildcardFilter(
        SearchQuery query, List<string> where, Dictionary<string, object?> parameters)
    {
        var i = 0;
        foreach (var token in query.Tokens.Where(t => t.Match == TokenMatch.Wildcard && !t.IsNegated))
        {
            var name = $"$wild{i++}";
            // SQL LIKE uses % and _ where the user typed * and ?; translate after escaping
            // the LIKE metacharacters that may legitimately appear in a file name.
            parameters[name] = EscapeLike(token.Normalized).Replace('*', '%').Replace('?', '_');
            where.Add($"f.name_norm LIKE {name} ESCAPE '\\'");
        }
    }

    private static void AppendDateFilters(
        SearchQuery query, List<string> where, Dictionary<string, object?> parameters)
    {
        AppendRange(query.Modified, "modified_utc", "mod");
        AppendRange(query.Created, "created_utc", "cre");

        void AppendRange(DateRange? range, string column, string prefix)
        {
            if (range is null || range.IsUnbounded)
            {
                return;
            }

            if (range.FromUtc is { } from)
            {
                parameters[$"${prefix}From"] = from.ToUnixTimeMilliseconds();
                where.Add($"f.{column} >= ${prefix}From");
            }

            if (range.ToUtc is { } to)
            {
                parameters[$"${prefix}To"] = to.ToUnixTimeMilliseconds();
                where.Add($"f.{column} < ${prefix}To");
            }
        }
    }

    private static void AppendSizeFilters(
        SearchQuery query, List<string> where, Dictionary<string, object?> parameters)
    {
        var i = 0;
        foreach (var filter in query.Sizes)
        {
            var name = $"$size{i++}";
            parameters[name] = filter.Bytes;
            var op = filter.Comparison switch
            {
                FilterComparison.GreaterThan => ">",
                FilterComparison.LessThan => "<",
                FilterComparison.GreaterOrEqual => ">=",
                FilterComparison.LessOrEqual => "<=",
                _ => "=",
            };
            where.Add($"f.size_bytes {op} {name}");
        }
    }

    private static void AppendMetadataFilters(
        SearchQuery query, List<string> where, Dictionary<string, object?> parameters)
    {
        var i = 0;

        if (query.Languages.Count > 0)
        {
            var names = new List<string>();
            foreach (var language in query.Languages)
            {
                var name = $"$lang{i++}";
                parameters[name] = FileMetadataMap.NormalizeLanguage(language);
                names.Add(name);
            }

            where.Add($"""
                EXISTS (
                    SELECT 1 FROM file_metadata m
                    WHERE m.file_id = f.id AND m.key = '{FileMetadataKeys.Language}'
                      AND m.text_value IN ({string.Join(", ", names)})
                )
                """);
        }

        foreach (var filter in query.Durations)
        {
            var name = $"$duration{i++}";
            parameters[name] = filter.Value;
            where.Add($"""
                EXISTS (
                    SELECT 1 FROM file_metadata m
                    WHERE m.file_id = f.id AND m.key = '{FileMetadataKeys.DurationSeconds}'
                      AND m.number_value {SqlOperator(filter.Comparison)} {name}
                )
                """);
        }

        foreach (var filter in query.FrameRates)
        {
            var name = $"$fps{i++}";
            parameters[name] = filter.Value;
            where.Add($"""
                EXISTS (
                    SELECT 1 FROM file_metadata m
                    WHERE m.file_id = f.id AND m.key = '{FileMetadataKeys.FrameRate}'
                      AND m.number_value {SqlOperator(filter.Comparison)} {name}
                )
                """);
        }

        if (query.Codecs.Count > 0)
        {
            var parts = new List<string>();
            foreach (var codec in query.Codecs)
            {
                var name = $"$codec{i++}";
                parameters[name] = "%" + EscapeLike(codec) + "%";
                parts.Add($"m.text_value LIKE {name} ESCAPE '\\'");
            }

            where.Add($"""
                EXISTS (
                    SELECT 1 FROM file_metadata m
                    WHERE m.file_id = f.id AND m.key = '{FileMetadataKeys.Codec}'
                      AND ({string.Join(" OR ", parts)})
                )
                """);
        }

        foreach (var artist in query.Artists)
        {
            if (string.IsNullOrWhiteSpace(artist))
            {
                continue;
            }

            var name = $"$artist{i++}";
            parameters[name] = "%" + EscapeLike(artist.Trim()) + "%";
            where.Add($"""
                EXISTS (
                    SELECT 1 FROM file_metadata m
                    WHERE m.file_id = f.id AND m.key = '{FileMetadataKeys.Artist}'
                      AND m.text_value LIKE {name} ESCAPE '\'
                )
                """);
        }
    }

    private static void AppendResourceFileFilters(
        SearchQuery query, List<string> where, Dictionary<string, object?> parameters)
    {
        if (query.ResourceTypes.Count == 0)
        {
            return;
        }

        var kinds = new HashSet<ResultKind>();
        foreach (var type in query.ResourceTypes)
        {
            switch (type)
            {
                case ResourceType.Asset:
                    kinds.Add(ResultKind.Model3D);
                    break;
                case ResourceType.AssetPack:
                case ResourceType.Download:
                    kinds.Add(ResultKind.Archive);
                    kinds.Add(ResultKind.Model3D);
                    break;
                case ResourceType.Repository:
                    kinds.Add(ResultKind.Repository);
                    break;
                case ResourceType.Project:
                    kinds.Add(ResultKind.Project);
                    break;
                case ResourceType.Video:
                case ResourceType.Tutorial:
                    kinds.Add(ResultKind.Video);
                    break;
                case ResourceType.Documentation:
                case ResourceType.Reference:
                case ResourceType.Article:
                    kinds.Add(ResultKind.Document);
                    kinds.Add(ResultKind.Code);
                    break;
                case ResourceType.LocalFile:
                    kinds.Add(ResultKind.File);
                    kinds.Add(ResultKind.Folder);
                    break;
            }
        }

        if (kinds.Count == 0)
        {
            return;
        }

        var names = new List<string>(kinds.Count);
        var i = parameters.Count;
        foreach (var kind in kinds)
        {
            var name = $"$resKind{i++}";
            parameters[name] = (int)kind;
            names.Add(name);
        }

        where.Add($"f.kind IN ({string.Join(", ", names)})");
    }

    private static void AppendArchiveResourceFilters(
        SearchQuery query,
        List<string> conditions,
        Dictionary<string, object?> parameters,
        ref int index)
    {
        if (query.ResourceFormats.Count == 0)
        {
            return;
        }

        var parts = new List<string>();
        foreach (var format in query.ResourceFormats)
        {
            foreach (var ext in ResourceClassifier.ExtensionsFor(format))
            {
                var name = $"$afmt{index++}";
                parameters[name] = "%." + EscapeLike(ext);
                parts.Add($"a.entry_name LIKE {name} ESCAPE '\\'");
            }
        }

        if (parts.Count > 0)
        {
            conditions.Add("(" + string.Join(" OR ", parts) + ")");
        }
    }

    private static string SqlOperator(FilterComparison comparison) => comparison switch
    {
        FilterComparison.GreaterThan => ">",
        FilterComparison.LessThan => "<",
        FilterComparison.GreaterOrEqual => ">=",
        FilterComparison.LessOrEqual => "<=",
        _ => "=",
    };

    private static void AppendProjectFilter(
        SearchQuery query, List<string> where, Dictionary<string, object?> parameters)
    {
        if (string.IsNullOrWhiteSpace(query.Project))
        {
            return;
        }

        var kind = Nexus.Core.Projects.ProjectKinds.Resolve(query.Project);
        if (kind is not null)
        {
            parameters["$projKind"] = (int)kind.Value;
            where.Add("f.project_id IN (SELECT id FROM projects WHERE kind = $projKind)");
        }
        else
        {
            parameters["$projName"] = "%" + EscapeLike(query.Project.Trim()) + "%";
            where.Add("f.project_id IN (SELECT id FROM projects WHERE name LIKE $projName ESCAPE '\\')");
        }
    }

    private static void AppendNegationFilter(
        SearchQuery query, List<string> where, Dictionary<string, object?> parameters)
    {
        // Negations are enforced in SQL as well as in FTS so that they still apply on the
        // filter-only and substring-fallback paths, which never touch the MATCH expression.
        var i = 0;
        foreach (var token in query.NegatedTokens)
        {
            if (token.Normalized.Length == 0)
            {
                continue;
            }

            var name = $"$not{i++}";
            parameters[name] = "%" + EscapeLike(token.Normalized) + "%";
            where.Add($"f.path NOT LIKE {name} ESCAPE '\\'");
        }
    }

    private static string BuildWhereClause(List<string> where) =>
        where.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", where);

    private static string BuildOrderBy(SearchSort sort) => sort switch
    {
        SearchSort.DateAscending => "f.modified_utc ASC",
        SearchSort.SizeDescending => "f.size_bytes DESC",
        SearchSort.SizeAscending => "f.size_bytes ASC",
        SearchSort.NameAscending => "f.name ASC",
        _ => "f.modified_utc DESC",
    };

    /// <summary>Escapes the LIKE metacharacters so a literal <c>%</c> or <c>_</c> cannot widen a filter.</summary>
    internal static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>Formats a byte count for log and diagnostic messages.</summary>
    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString("0.#", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}
