namespace Nexus.Intelligence.VectorSearch;

using System.Globalization;
using Microsoft.Data.Sqlite;
using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Intelligence.Models;
using Nexus.Storage;

/// <summary>SQLite-backed persistent vector store. Vectors are normalized float32 blobs.</summary>
public sealed class SqliteIntelligenceVectorStore : IIntelligenceVectorStore
{
    private readonly NexusDatabase _database;

    /// <summary>Creates the vector store over the NEXUS database.</summary>
    public SqliteIntelligenceVectorStore(NexusDatabase database) => _database = database;

    /// <inheritdoc />
    public async Task UpsertAsync(
        string module,
        string modelId,
        string modelVersion,
        IReadOnlyList<(SemanticChunk Chunk, float[] Embedding)> embeddings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        if (embeddings.Count == 0)
        {
            return;
        }

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO intelligence_embeddings
                    (module, source_kind, source_id, file_id, path, title, result_kind, extension,
                     project_id, project_name, modified_utc, size_bytes, content_type, chunk_id,
                     chunk_text, start_line, end_line, page_number, timestamp_start_ms, timestamp_end_ms,
                     model_id, model_version, dimension, embedding, source_fingerprint, extraction_version,
                     created_utc, updated_utc)
                VALUES
                    ($module, $sourceKind, $sourceId, $fileId, $path, $title, $kind, $extension,
                     $projectId, $projectName, $modified, $size, $contentType, $chunkId,
                     $text, $startLine, $endLine, $page, $timestampStart, $timestampEnd,
                     $modelId, $modelVersion, $dimension, $embedding, $fingerprint, $extraction,
                     $now, $now)
                ON CONFLICT(module, source_kind, source_id, chunk_id, model_id, model_version)
                DO UPDATE SET
                    file_id            = excluded.file_id,
                    path               = excluded.path,
                    title              = excluded.title,
                    result_kind        = excluded.result_kind,
                    extension          = excluded.extension,
                    project_id         = excluded.project_id,
                    project_name       = excluded.project_name,
                    modified_utc       = excluded.modified_utc,
                    size_bytes         = excluded.size_bytes,
                    content_type       = excluded.content_type,
                    chunk_text         = excluded.chunk_text,
                    start_line         = excluded.start_line,
                    end_line           = excluded.end_line,
                    page_number        = excluded.page_number,
                    timestamp_start_ms = excluded.timestamp_start_ms,
                    timestamp_end_ms   = excluded.timestamp_end_ms,
                    dimension          = excluded.dimension,
                    embedding          = excluded.embedding,
                    source_fingerprint = excluded.source_fingerprint,
                    extraction_version = excluded.extraction_version,
                    updated_utc        = excluded.updated_utc;
                """;

            var parameters = new UpsertParameters(command);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var (chunk, embedding) in embeddings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var normalized = VectorMath.Normalize((float[])embedding.Clone());
                parameters.Set(module, modelId, modelVersion, chunk, normalized, now);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<int> ClearAsync(
        string? module = null,
        string? modelId = null,
        CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            var where = new List<string>();
            if (!string.IsNullOrWhiteSpace(module))
            {
                where.Add("module = $module");
                command.Parameters.AddWithValue("$module", module);
            }

            if (!string.IsNullOrWhiteSpace(modelId))
            {
                where.Add("model_id = $modelId");
                command.Parameters.AddWithValue("$modelId", modelId);
            }

            command.CommandText = "DELETE FROM intelligence_embeddings"
                + (where.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", where))
                + ";";
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> HasCurrentChunkAsync(
        string module,
        string sourceKind,
        string sourceId,
        int chunkId,
        string modelId,
        string modelVersion,
        string sourceFingerprint,
        string extractionVersion,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1
            FROM intelligence_embeddings
            WHERE module = $module
              AND source_kind = $sourceKind
              AND source_id = $sourceId
              AND chunk_id = $chunkId
              AND model_id = $modelId
              AND model_version = $modelVersion
              AND source_fingerprint = $fingerprint
              AND extraction_version = $extraction
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$module", module);
        command.Parameters.AddWithValue("$sourceKind", sourceKind);
        command.Parameters.AddWithValue("$sourceId", sourceId);
        command.Parameters.AddWithValue("$chunkId", chunkId);
        command.Parameters.AddWithValue("$modelId", modelId);
        command.Parameters.AddWithValue("$modelVersion", modelVersion);
        command.Parameters.AddWithValue("$fingerprint", sourceFingerprint);
        command.Parameters.AddWithValue("$extraction", extractionVersion);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IntelligenceVectorHit>> SearchAsync(
        string module,
        string modelId,
        string modelVersion,
        float[] queryEmbedding,
        SearchQuery query,
        int limit,
        double minimumSimilarity,
        CancellationToken cancellationToken = default)
    {
        var normalizedQuery = VectorMath.Normalize((float[])queryEmbedding.Clone());
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();

        var where = new List<string>
        {
            "module = $module",
            "model_id = $modelId",
            "model_version = $modelVersion",
            "dimension = $dimension",
        };
        command.Parameters.AddWithValue("$module", module);
        command.Parameters.AddWithValue("$modelId", modelId);
        command.Parameters.AddWithValue("$modelVersion", modelVersion);
        command.Parameters.AddWithValue("$dimension", normalizedQuery.Length);

        AddFilters(command, where, query);
        command.CommandText = """
            SELECT id, module, source_kind, source_id, file_id, path, title, result_kind, extension,
                   project_id, project_name, modified_utc, size_bytes, content_type, chunk_id,
                   chunk_text, start_line, end_line, page_number, timestamp_start_ms, timestamp_end_ms,
                   model_id, model_version, dimension, embedding
            FROM intelligence_embeddings
            WHERE 
            """ + string.Join(" AND ", where) + ";";

        var hits = new List<IntelligenceVectorHit>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var vector = VectorMath.FromBytes((byte[])reader["embedding"]);
            var similarity = VectorMath.Dot(normalizedQuery, vector);
            if (similarity < minimumSimilarity)
            {
                continue;
            }

            hits.Add(ReadHit(reader, similarity));
        }

        return [.. hits
            .OrderByDescending(h => h.Similarity)
            .ThenByDescending(h => h.ModifiedUtcMs ?? long.MinValue)
            .Take(Math.Max(1, limit))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, double>> ScorePathsAsync(
        string module,
        string modelId,
        string modelVersion,
        float[] queryEmbedding,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queryEmbedding);
        ArgumentNullException.ThrowIfNull(paths);

        var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0 || queryEmbedding.Length == 0)
        {
            return scores;
        }

        var normalizedQuery = VectorMath.Normalize([.. queryEmbedding]);

        // SQLite has a hard cap on bound parameters, so long candidate lists are scored
        // in batches rather than assembled into one enormous IN clause.
        const int BatchSize = 400;
        var distinct = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);

        for (var offset = 0; offset < distinct.Count; offset += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = distinct.Skip(offset).Take(BatchSize).ToList();

            await using var command = connection.CreateCommand();
            var placeholders = new List<string>(batch.Count);
            for (var i = 0; i < batch.Count; i++)
            {
                var name = "$p" + i.ToString(CultureInfo.InvariantCulture);
                placeholders.Add(name);
                command.Parameters.AddWithValue(name, batch[i]);
            }

            command.Parameters.AddWithValue("$module", module);
            command.Parameters.AddWithValue("$modelId", modelId);
            command.Parameters.AddWithValue("$modelVersion", modelVersion);
            command.Parameters.AddWithValue("$dimension", normalizedQuery.Length);
            command.CommandText = """
                SELECT path, embedding
                FROM intelligence_embeddings
                WHERE module = $module
                  AND model_id = $modelId
                  AND model_version = $modelVersion
                  AND dimension = $dimension
                  AND path IN (
                """ + string.Join(", ", placeholders) + ");";

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = reader.GetString(0);
                var similarity = VectorMath.Dot(normalizedQuery, VectorMath.FromBytes((byte[])reader["embedding"]));
                if (!scores.TryGetValue(path, out var best) || similarity > best)
                {
                    scores[path] = similarity;
                }
            }
        }

        return scores;
    }

    /// <inheritdoc />
    public async Task<IntelligenceIndexStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM intelligence_embeddings WHERE module = 'semantic'),
                (SELECT COUNT(DISTINCT path) FROM intelligence_embeddings WHERE module = 'visual' AND source_kind = 'image'),
                (SELECT COUNT(*) FROM intelligence_embeddings WHERE module = 'visual' AND source_kind = 'video-frame'),
                (SELECT COUNT(*) FROM intelligence_transcripts),
                (SELECT COUNT(*) FROM intelligence_jobs WHERE status IN ('pending', 'running')),
                (SELECT MAX(updated_utc) FROM intelligence_embeddings)
            ;
            """;

        long semantic = 0, images = 0, frames = 0, transcripts = 0, jobs = 0;
        DateTimeOffset? lastUpdated = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                semantic = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
                images = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                frames = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                transcripts = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);
                jobs = reader.IsDBNull(4) ? 0 : reader.GetInt64(4);
                lastUpdated = reader.IsDBNull(5)
                    ? null
                    : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5));
            }
        }

        return new IntelligenceIndexStatistics(
            semantic,
            images,
            frames,
            transcripts,
            jobs,
            _database.GetFileSizeBytes(),
            lastUpdated);
    }

    private static void AddFilters(SqliteCommand command, List<string> where, SearchQuery query)
    {
        if (query.Kinds.Count > 0)
        {
            var names = AddList(command, "$kind", query.Kinds.Select(k => (object)(int)k));
            where.Add("result_kind IN (" + string.Join(", ", names) + ")");
        }

        if (query.Extensions.Count > 0)
        {
            var names = AddList(command, "$ext", query.Extensions.Select(e => (object)e.TrimStart('.').ToLowerInvariant()));
            where.Add("extension IN (" + string.Join(", ", names) + ")");
        }

        if (query.Project is { Length: > 0 } project)
        {
            where.Add("(project_name LIKE $project ESCAPE '\\' OR path LIKE $project ESCAPE '\\')");
            command.Parameters.AddWithValue("$project", "%" + EscapeLike(project) + "%");
        }

        if (query.Modified is { IsUnbounded: false } modified)
        {
            if (modified.FromUtc is { } from)
            {
                where.Add("modified_utc >= $modifiedFrom");
                command.Parameters.AddWithValue("$modifiedFrom", from.ToUnixTimeMilliseconds());
            }

            if (modified.ToUtc is { } to)
            {
                where.Add("modified_utc < $modifiedTo");
                command.Parameters.AddWithValue("$modifiedTo", to.ToUnixTimeMilliseconds());
            }
        }

        var pathIndex = 0;
        foreach (var fragment in query.PathFragments.Where(f => !string.IsNullOrWhiteSpace(f)))
        {
            var name = "$path" + pathIndex.ToString(CultureInfo.InvariantCulture);
            where.Add("path LIKE " + name + " ESCAPE '\\'");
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

    private static IntelligenceVectorHit ReadHit(System.Data.Common.DbDataReader reader, double similarity) =>
        new(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.GetString(5),
            reader.GetString(6),
            (ResultKind)reader.GetInt64(7),
            reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetInt64(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetInt64(11),
            reader.IsDBNull(12) ? null : reader.GetInt64(12),
            reader.GetString(13),
            reader.GetInt32(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetInt32(16),
            reader.IsDBNull(17) ? null : reader.GetInt32(17),
            reader.IsDBNull(18) ? null : reader.GetInt32(18),
            reader.IsDBNull(19) ? null : reader.GetInt64(19),
            reader.IsDBNull(20) ? null : reader.GetInt64(20),
            reader.GetString(21),
            reader.GetString(22),
            reader.GetInt32(23),
            similarity);

    private sealed class UpsertParameters
    {
        private readonly SqliteParameter _module;
        private readonly SqliteParameter _sourceKind;
        private readonly SqliteParameter _sourceId;
        private readonly SqliteParameter _fileId;
        private readonly SqliteParameter _path;
        private readonly SqliteParameter _title;
        private readonly SqliteParameter _kind;
        private readonly SqliteParameter _extension;
        private readonly SqliteParameter _projectId;
        private readonly SqliteParameter _projectName;
        private readonly SqliteParameter _modified;
        private readonly SqliteParameter _size;
        private readonly SqliteParameter _contentType;
        private readonly SqliteParameter _chunkId;
        private readonly SqliteParameter _text;
        private readonly SqliteParameter _startLine;
        private readonly SqliteParameter _endLine;
        private readonly SqliteParameter _page;
        private readonly SqliteParameter _timestampStart;
        private readonly SqliteParameter _timestampEnd;
        private readonly SqliteParameter _modelId;
        private readonly SqliteParameter _modelVersion;
        private readonly SqliteParameter _dimension;
        private readonly SqliteParameter _embedding;
        private readonly SqliteParameter _fingerprint;
        private readonly SqliteParameter _extraction;
        private readonly SqliteParameter _now;

        public UpsertParameters(SqliteCommand command)
        {
            _module = command.Parameters.Add("$module", SqliteType.Text);
            _sourceKind = command.Parameters.Add("$sourceKind", SqliteType.Text);
            _sourceId = command.Parameters.Add("$sourceId", SqliteType.Text);
            _fileId = command.Parameters.Add("$fileId", SqliteType.Integer);
            _path = command.Parameters.Add("$path", SqliteType.Text);
            _title = command.Parameters.Add("$title", SqliteType.Text);
            _kind = command.Parameters.Add("$kind", SqliteType.Integer);
            _extension = command.Parameters.Add("$extension", SqliteType.Text);
            _projectId = command.Parameters.Add("$projectId", SqliteType.Integer);
            _projectName = command.Parameters.Add("$projectName", SqliteType.Text);
            _modified = command.Parameters.Add("$modified", SqliteType.Integer);
            _size = command.Parameters.Add("$size", SqliteType.Integer);
            _contentType = command.Parameters.Add("$contentType", SqliteType.Text);
            _chunkId = command.Parameters.Add("$chunkId", SqliteType.Integer);
            _text = command.Parameters.Add("$text", SqliteType.Text);
            _startLine = command.Parameters.Add("$startLine", SqliteType.Integer);
            _endLine = command.Parameters.Add("$endLine", SqliteType.Integer);
            _page = command.Parameters.Add("$page", SqliteType.Integer);
            _timestampStart = command.Parameters.Add("$timestampStart", SqliteType.Integer);
            _timestampEnd = command.Parameters.Add("$timestampEnd", SqliteType.Integer);
            _modelId = command.Parameters.Add("$modelId", SqliteType.Text);
            _modelVersion = command.Parameters.Add("$modelVersion", SqliteType.Text);
            _dimension = command.Parameters.Add("$dimension", SqliteType.Integer);
            _embedding = command.Parameters.Add("$embedding", SqliteType.Blob);
            _fingerprint = command.Parameters.Add("$fingerprint", SqliteType.Text);
            _extraction = command.Parameters.Add("$extraction", SqliteType.Text);
            _now = command.Parameters.Add("$now", SqliteType.Integer);
        }

        public void Set(string module, string modelId, string modelVersion, SemanticChunk chunk, float[] embedding, long now)
        {
            _module.Value = module;
            _sourceKind.Value = chunk.SourceKind;
            _sourceId.Value = chunk.SourceId;
            _fileId.Value = (object?)chunk.FileId ?? DBNull.Value;
            _path.Value = chunk.Path;
            _title.Value = chunk.Title;
            _kind.Value = (int)chunk.ResultKind;
            _extension.Value = chunk.Extension;
            _projectId.Value = (object?)chunk.ProjectId ?? DBNull.Value;
            _projectName.Value = (object?)chunk.ProjectName ?? DBNull.Value;
            _modified.Value = (object?)chunk.ModifiedUtcMs ?? DBNull.Value;
            _size.Value = (object?)chunk.SizeBytes ?? DBNull.Value;
            _contentType.Value = chunk.ContentType;
            _chunkId.Value = chunk.ChunkId;
            _text.Value = TrimStoredText(chunk.Text);
            _startLine.Value = (object?)chunk.StartLine ?? DBNull.Value;
            _endLine.Value = (object?)chunk.EndLine ?? DBNull.Value;
            _page.Value = (object?)chunk.Page ?? DBNull.Value;
            _timestampStart.Value = (object?)chunk.TimestampStartMs ?? DBNull.Value;
            _timestampEnd.Value = (object?)chunk.TimestampEndMs ?? DBNull.Value;
            _modelId.Value = modelId;
            _modelVersion.Value = modelVersion;
            _dimension.Value = embedding.Length;
            _embedding.Value = VectorMath.ToBytes(embedding);
            _fingerprint.Value = chunk.SourceFingerprint;
            _extraction.Value = chunk.ExtractionVersion;
            _now.Value = now;
        }

        private static string TrimStoredText(string text) =>
            text.Length <= 1200 ? text : text[..1200];
    }
}
