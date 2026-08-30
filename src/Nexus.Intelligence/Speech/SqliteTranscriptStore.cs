namespace Nexus.Intelligence.Speech;

using System.Globalization;
using Microsoft.Data.Sqlite;
using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Intelligence.Models;
using Nexus.Storage;

/// <summary>SQLite-backed transcript store over the NEXUS intelligence schema.</summary>
public sealed class SqliteTranscriptStore : ITranscriptStore
{
    private readonly NexusDatabase _database;

    /// <summary>Creates the transcript store.</summary>
    public SqliteTranscriptStore(NexusDatabase database) => _database = database;

    /// <inheritdoc />
    public async Task<bool> HasCurrentTranscriptAsync(
        string sourcePath,
        string sourceFingerprint,
        string modelId,
        string modelVersion,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1
            FROM intelligence_transcripts
            WHERE source_path = $path
              AND source_fingerprint = $fingerprint
              AND model_id = $modelId
              AND model_version = $modelVersion
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$path", sourcePath);
        command.Parameters.AddWithValue("$fingerprint", sourceFingerprint);
        command.Parameters.AddWithValue("$modelId", modelId);
        command.Parameters.AddWithValue("$modelVersion", modelVersion);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <inheritdoc />
    public async Task UpsertAsync(
        IReadOnlyList<TranscriptSegment> segments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0)
        {
            return;
        }

        var first = segments[0];
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            await using (var deleteFts = connection.CreateCommand())
            {
                deleteFts.Transaction = transaction;
                deleteFts.CommandText = """
                    DELETE FROM intelligence_transcripts_fts
                    WHERE rowid IN (
                        SELECT id
                        FROM intelligence_transcripts
                        WHERE source_path = $path
                          AND model_id = $modelId
                          AND model_version = $modelVersion
                    );
                    """;
                deleteFts.Parameters.AddWithValue("$path", first.SourcePath);
                deleteFts.Parameters.AddWithValue("$modelId", first.ModelId);
                deleteFts.Parameters.AddWithValue("$modelVersion", first.ModelVersion);
                await deleteFts.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = """
                    DELETE FROM intelligence_transcripts
                    WHERE source_path = $path
                      AND model_id = $modelId
                      AND model_version = $modelVersion;
                    """;
                delete.Parameters.AddWithValue("$path", first.SourcePath);
                delete.Parameters.AddWithValue("$modelId", first.ModelId);
                delete.Parameters.AddWithValue("$modelVersion", first.ModelVersion);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO intelligence_transcripts
                    (source_path, source_fingerprint, segment_id, start_ms, end_ms, text,
                     language, model_id, model_version, created_utc, updated_utc)
                VALUES
                    ($path, $fingerprint, $segment, $start, $end, $text,
                     $language, $modelId, $modelVersion, $now, $now);
                SELECT last_insert_rowid();
                """;
            var path = insert.Parameters.Add("$path", SqliteType.Text);
            var fingerprint = insert.Parameters.Add("$fingerprint", SqliteType.Text);
            var segmentId = insert.Parameters.Add("$segment", SqliteType.Integer);
            var start = insert.Parameters.Add("$start", SqliteType.Integer);
            var end = insert.Parameters.Add("$end", SqliteType.Integer);
            var text = insert.Parameters.Add("$text", SqliteType.Text);
            var language = insert.Parameters.Add("$language", SqliteType.Text);
            var modelId = insert.Parameters.Add("$modelId", SqliteType.Text);
            var modelVersion = insert.Parameters.Add("$modelVersion", SqliteType.Text);
            var nowParam = insert.Parameters.Add("$now", SqliteType.Integer);

            await using var fts = connection.CreateCommand();
            fts.Transaction = transaction;
            fts.CommandText = """
                INSERT INTO intelligence_transcripts_fts(rowid, text, source_path)
                VALUES ($rowid, $text, $path);
                """;
            var rowid = fts.Parameters.Add("$rowid", SqliteType.Integer);
            var ftsText = fts.Parameters.Add("$text", SqliteType.Text);
            var ftsPath = fts.Parameters.Add("$path", SqliteType.Text);

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var segment in segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                path.Value = segment.SourcePath;
                fingerprint.Value = segment.SourceFingerprint;
                segmentId.Value = segment.SegmentId;
                start.Value = (long)segment.Start.TotalMilliseconds;
                end.Value = (long)segment.End.TotalMilliseconds;
                text.Value = segment.Text;
                language.Value = (object?)segment.Language ?? DBNull.Value;
                modelId.Value = segment.ModelId;
                modelVersion.Value = segment.ModelVersion;
                nowParam.Value = now;

                var id = (long)(await insert.ExecuteScalarAsync(cancellationToken)
                    ?? throw new InvalidOperationException("Could not insert transcript row."));
                rowid.Value = id;
                ftsText.Value = segment.Text;
                ftsPath.Value = segment.SourcePath;
                await fts.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TranscriptSearchHit>> SearchAsync(
        SearchQuery query,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var match = BuildFtsQuery(query);
        if (match.Length == 0)
        {
            return [];
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var where = new List<string> { "intelligence_transcripts_fts MATCH $match" };
        command.Parameters.AddWithValue("$match", match);
        AddFilters(command, where, query);

        command.CommandText = """
            SELECT t.id, t.source_path, t.source_fingerprint, t.segment_id,
                   t.start_ms, t.end_ms, t.text,
                   snippet(intelligence_transcripts_fts, 0, '<<', '>>', '...', 18) AS snippet,
                   t.language, t.model_id, t.model_version,
                   f.id, COALESCE(f.name, t.source_path), COALESCE(f.kind, $fileKind),
                   COALESCE(f.extension, ''), f.modified_utc, f.size_bytes,
                   bm25(intelligence_transcripts_fts) AS rank
            FROM intelligence_transcripts_fts
            JOIN intelligence_transcripts t ON t.id = intelligence_transcripts_fts.rowid
            LEFT JOIN files f ON f.path = t.source_path
            WHERE 
            """ + string.Join(" AND ", where) + """

            ORDER BY rank ASC, t.start_ms ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$fileKind", (int)ResultKind.File);
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));

        var hits = new List<TranscriptSearchHit>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var sourcePath = reader.GetString(1);
            hits.Add(new TranscriptSearchHit(
                reader.GetInt64(0),
                sourcePath,
                reader.GetString(2),
                reader.GetInt32(3),
                TimeSpan.FromMilliseconds(reader.GetInt64(4)),
                TimeSpan.FromMilliseconds(reader.GetInt64(5)),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetInt64(11),
                reader.IsDBNull(12) ? Path.GetFileName(sourcePath) : reader.GetString(12),
                reader.IsDBNull(13) ? FileKindMap.FromFileName(sourcePath) : (ResultKind)reader.GetInt64(13),
                reader.IsDBNull(14) ? FileKindMap.NormalizeExtension(sourcePath) : reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetInt64(15),
                reader.IsDBNull(16) ? null : reader.GetInt64(16),
                reader.IsDBNull(17) ? 0 : -reader.GetDouble(17)));
        }

        return hits;
    }

    private static string BuildFtsQuery(SearchQuery query)
    {
        var parts = new List<string>();
        foreach (var token in query.PositiveTokens)
        {
            var text = token.Match == TokenMatch.Phrase ? token.Text : token.Normalized;
            text = text.Replace("\"", string.Empty, StringComparison.Ordinal).Trim();
            if (text.Length > 0)
            {
                parts.Add("\"" + text + "\"");
            }
        }

        return string.Join(" AND ", parts);
    }

    private static void AddFilters(SqliteCommand command, List<string> where, SearchQuery query)
    {
        if (query.Kinds.Count > 0)
        {
            var names = AddList(command, "$kind", query.Kinds.Select(k => (object)(int)k));
            where.Add("f.kind IN (" + string.Join(", ", names) + ")");
        }

        if (query.Extensions.Count > 0)
        {
            var names = AddList(command, "$ext", query.Extensions.Select(e => (object)e.TrimStart('.').ToLowerInvariant()));
            where.Add("f.extension IN (" + string.Join(", ", names) + ")");
        }

        if (query.Modified is { IsUnbounded: false } modified)
        {
            if (modified.FromUtc is { } from)
            {
                where.Add("f.modified_utc >= $modifiedFrom");
                command.Parameters.AddWithValue("$modifiedFrom", from.ToUnixTimeMilliseconds());
            }

            if (modified.ToUtc is { } to)
            {
                where.Add("f.modified_utc < $modifiedTo");
                command.Parameters.AddWithValue("$modifiedTo", to.ToUnixTimeMilliseconds());
            }
        }

        var pathIndex = 0;
        foreach (var fragment in query.PathFragments.Where(f => !string.IsNullOrWhiteSpace(f)))
        {
            var name = "$path" + pathIndex.ToString(CultureInfo.InvariantCulture);
            where.Add("t.source_path LIKE " + name + " ESCAPE '\\'");
            command.Parameters.AddWithValue(name, "%" + EscapeLike(fragment) + "%");
            pathIndex++;
        }
    }

    private static IReadOnlyList<string> AddList(SqliteCommand command, string prefix, IEnumerable<object> values)
    {
        var names = new List<string>();
        var index = 0;
        foreach (var value in values)
        {
            var name = prefix + index.ToString(CultureInfo.InvariantCulture);
            names.Add(name);
            command.Parameters.AddWithValue(name, value);
            index++;
        }

        return names;
    }

    private static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);
}
