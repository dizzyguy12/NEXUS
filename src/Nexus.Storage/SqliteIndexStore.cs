namespace Nexus.Storage;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Core.Projects;
using Nexus.Core.Query;
using Nexus.Core.Release;
using Nexus.Core.Text;

/// <summary>SQLite implementation of the local index.</summary>
public sealed class SqliteIndexStore : IIndexStore
{
    /// <summary>
    /// How few direct matches count as the index having under-delivered. Below this the
    /// store widens with substring, typo and archive passes; at or above it the direct
    /// matches are already a good answer and the extra scans are not worth their cost.
    /// </summary>
    private const int WideningThreshold = 24;

    private readonly NexusDatabase _database;
    private readonly ILogger<SqliteIndexStore> _logger;

    /// <summary>Creates a store over the given database.</summary>
    public SqliteIndexStore(NexusDatabase database, ILogger<SqliteIndexStore> logger)
    {
        _database = database;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _database.InitializeAsync(cancellationToken);
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            // A damaged index is recoverable: it is derived data. Preserve the file for
            // diagnostics and rebuild, rather than leaving the user unable to start.
            _logger.LogError(ex, "Index database is corrupt; rebuilding from scratch.");
            _database.QuarantineDamagedFile();
            await _database.InitializeAsync(cancellationToken);
        }
    }

    private static bool IsCorruption(SqliteException ex) =>
        ex.SqliteErrorCode is 11 /* SQLITE_CORRUPT */ or 26 /* SQLITE_NOTADB */;

    // ---- Locations -------------------------------------------------------

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexedLocation>> GetLocationsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT l.id, l.path, l.display_name, l.is_enabled, l.index_content, l.last_scan_utc,
                   (SELECT COUNT(*) FROM files f WHERE f.location_id = l.id) AS item_count
            FROM locations l
            ORDER BY l.display_name COLLATE NOCASE;
            """;

        var results = new List<IndexedLocation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var path = reader.GetString(1);
            results.Add(new IndexedLocation
            {
                Id = reader.GetInt64(0),
                Path = path,
                DisplayName = reader.GetString(2),
                IsEnabled = reader.GetInt64(3) != 0,
                IndexContent = reader.GetInt64(4) != 0,
                LastScanUtc = reader.IsDBNull(5) ? null : FromUnixMs(reader.GetInt64(5)),
                ItemCount = reader.GetInt64(6),
                IsAvailable = SafeDirectoryExists(path),
            });
        }

        return results;
    }

    private static bool SafeDirectoryExists(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A disconnected network share throws rather than returning false.
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<long> UpsertLocationAsync(IndexedLocation location, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(location);

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO locations (path, display_name, is_enabled, index_content, last_scan_utc)
                VALUES ($path, $name, $enabled, $content, $scan)
                ON CONFLICT(path) DO UPDATE SET
                    display_name  = excluded.display_name,
                    is_enabled    = excluded.is_enabled,
                    index_content = excluded.index_content
                RETURNING id;
                """;
            command.Parameters.AddWithValue("$path", location.Path);
            command.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(location.DisplayName)
                ? DeriveDisplayName(location.Path)
                : location.DisplayName);
            command.Parameters.AddWithValue("$enabled", location.IsEnabled ? 1 : 0);
            command.Parameters.AddWithValue("$content", location.IndexContent ? 1 : 0);
            command.Parameters.AddWithValue("$scan", (object?)location.LastScanUtc?.ToUnixTimeMilliseconds() ?? DBNull.Value);

            var id = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
            location.Id = id;
            return id;
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    private static string DeriveDisplayName(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        // A drive root has no file name component; show "C:\" rather than an empty label.
        return string.IsNullOrEmpty(name) ? trimmed + Path.DirectorySeparatorChar : name;
    }

    /// <inheritdoc />
    public async Task RemoveLocationAsync(long locationId, CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            // Remove FTS rows first: they key off files.id, which the cascade is about to delete.
            await using (var fts = connection.CreateCommand())
            {
                fts.Transaction = transaction;
                fts.CommandText = "DELETE FROM files_fts WHERE rowid IN (SELECT id FROM files WHERE location_id = $id);";
                fts.Parameters.AddWithValue("$id", locationId);
                await fts.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM locations WHERE id = $id;";
                command.Parameters.AddWithValue("$id", locationId);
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
    public async Task SetLocationScannedAsync(long locationId, DateTimeOffset when, CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE locations SET last_scan_utc = $when WHERE id = $id;";
            command.Parameters.AddWithValue("$when", when.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$id", locationId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    // ---- Files -----------------------------------------------------------

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> GetDirectoryFingerprintsAsync(
        string directory, CancellationToken cancellationToken = default)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT path, fingerprint, state FROM files WHERE directory = $dir;";
        command.Parameters.AddWithValue("$dir", directory);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            // A file whose content extraction previously failed is not "unchanged" in a
            // useful sense, but retrying it on every scan would repeat the same failure.
            // Its fingerprint is stored as-is; the crawler decides whether to retry.
            map[reader.GetString(0)] = reader.GetString(1);
        }

        return map;
    }

    /// <inheritdoc />
    public async Task<int> UpsertFilesAsync(IReadOnlyList<IndexedFileWrite> batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Count == 0)
        {
            return 0;
        }

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            // One prepared statement reused across the whole batch. Doing a transaction
            // per file would make a first index of 100k files take minutes instead of seconds.
            await using var upsert = connection.CreateCommand();
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO files (location_id, path, directory, name, name_norm, stem_norm, extension,
                                   kind, is_directory, size_bytes, created_utc, modified_utc, indexed_utc,
                                   project_id, state, fingerprint, file_identity, volume_serial)
                VALUES ($loc, $path, $dir, $name, $nameNorm, $stemNorm, $ext,
                        $kind, $isDir, $size, $created, $modified, $indexed,
                        $project, $state, $fingerprint, $fileIdentity, $volumeSerial)
                ON CONFLICT(path) DO UPDATE SET
                    location_id  = excluded.location_id,
                    directory    = excluded.directory,
                    name         = excluded.name,
                    name_norm    = excluded.name_norm,
                    stem_norm    = excluded.stem_norm,
                    extension    = excluded.extension,
                    kind         = excluded.kind,
                    is_directory = excluded.is_directory,
                    size_bytes   = excluded.size_bytes,
                    created_utc  = excluded.created_utc,
                    modified_utc = excluded.modified_utc,
                    indexed_utc  = excluded.indexed_utc,
                    project_id   = excluded.project_id,
                    state        = excluded.state,
                    fingerprint  = excluded.fingerprint,
                    file_identity = excluded.file_identity,
                    volume_serial = excluded.volume_serial
                RETURNING id;
                """;

            var pLoc = upsert.Parameters.Add("$loc", SqliteType.Integer);
            var pPath = upsert.Parameters.Add("$path", SqliteType.Text);
            var pDir = upsert.Parameters.Add("$dir", SqliteType.Text);
            var pName = upsert.Parameters.Add("$name", SqliteType.Text);
            var pNameNorm = upsert.Parameters.Add("$nameNorm", SqliteType.Text);
            var pStemNorm = upsert.Parameters.Add("$stemNorm", SqliteType.Text);
            var pExt = upsert.Parameters.Add("$ext", SqliteType.Text);
            var pKind = upsert.Parameters.Add("$kind", SqliteType.Integer);
            var pIsDir = upsert.Parameters.Add("$isDir", SqliteType.Integer);
            var pSize = upsert.Parameters.Add("$size", SqliteType.Integer);
            var pCreated = upsert.Parameters.Add("$created", SqliteType.Integer);
            var pModified = upsert.Parameters.Add("$modified", SqliteType.Integer);
            var pIndexed = upsert.Parameters.Add("$indexed", SqliteType.Integer);
            var pProject = upsert.Parameters.Add("$project", SqliteType.Integer);
            var pState = upsert.Parameters.Add("$state", SqliteType.Integer);
            var pFingerprint = upsert.Parameters.Add("$fingerprint", SqliteType.Text);
            var pFileIdentity = upsert.Parameters.Add("$fileIdentity", SqliteType.Text);
            var pVolumeSerial = upsert.Parameters.Add("$volumeSerial", SqliteType.Text);

            await using var identityMove = connection.CreateCommand();
            identityMove.Transaction = transaction;
            identityMove.CommandText = """
                UPDATE files
                SET path = $pathMove
                WHERE path <> $pathMove
                  AND volume_serial = $volumeSerialMove
                  AND file_identity = $fileIdentityMove
                  AND NOT EXISTS (SELECT 1 FROM files WHERE path = $pathMove)
                  AND id = (
                      SELECT id
                      FROM files
                      WHERE volume_serial = $volumeSerialMove
                        AND file_identity = $fileIdentityMove
                        AND path <> $pathMove
                      ORDER BY indexed_utc DESC
                      LIMIT 1
                  );
                """;
            var pMovePath = identityMove.Parameters.Add("$pathMove", SqliteType.Text);
            var pMoveFileIdentity = identityMove.Parameters.Add("$fileIdentityMove", SqliteType.Text);
            var pMoveVolumeSerial = identityMove.Parameters.Add("$volumeSerialMove", SqliteType.Text);

            await using var ftsDelete = connection.CreateCommand();
            ftsDelete.Transaction = transaction;
            ftsDelete.CommandText = "DELETE FROM files_fts WHERE rowid = $id;";
            var pDeleteId = ftsDelete.Parameters.Add("$id", SqliteType.Integer);

            await using var ftsInsert = connection.CreateCommand();
            ftsInsert.Transaction = transaction;
            ftsInsert.CommandText =
                "INSERT INTO files_fts (rowid, name, path, content) VALUES ($id, $name, $path, $content);";
            var pFtsId = ftsInsert.Parameters.Add("$id", SqliteType.Integer);
            var pFtsName = ftsInsert.Parameters.Add("$name", SqliteType.Text);
            var pFtsPath = ftsInsert.Parameters.Add("$path", SqliteType.Text);
            var pFtsContent = ftsInsert.Parameters.Add("$content", SqliteType.Text);

            await using var metadataDelete = connection.CreateCommand();
            metadataDelete.Transaction = transaction;
            metadataDelete.CommandText = "DELETE FROM file_metadata WHERE file_id = $id;";
            var pMetadataDeleteId = metadataDelete.Parameters.Add("$id", SqliteType.Integer);

            await using var metadataInsert = connection.CreateCommand();
            metadataInsert.Transaction = transaction;
            metadataInsert.CommandText = """
                INSERT INTO file_metadata (file_id, key, text_value, number_value)
                VALUES ($id, $key, $text, $number);
                """;
            var pMetadataId = metadataInsert.Parameters.Add("$id", SqliteType.Integer);
            var pMetadataKey = metadataInsert.Parameters.Add("$key", SqliteType.Text);
            var pMetadataText = metadataInsert.Parameters.Add("$text", SqliteType.Text);
            var pMetadataNumber = metadataInsert.Parameters.Add("$number", SqliteType.Real);

            var written = 0;
            foreach (var item in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = item.File;

                pLoc.Value = file.LocationId;
                pPath.Value = file.Path;
                pDir.Value = file.Directory;
                pName.Value = file.Name;
                // Folded forms backing the LIKE substring fallback; they must be produced by
                // the same normalizer the query pipeline uses or the two can never agree.
                pNameNorm.Value = Nexus.Core.Text.TextNormalizer.Normalize(file.Name);
                pStemNorm.Value = Nexus.Core.Text.TextNormalizer.Normalize(file.NameWithoutExtension);
                pExt.Value = file.Extension;
                pKind.Value = (int)file.Kind;
                pIsDir.Value = file.IsDirectory ? 1 : 0;
                pSize.Value = file.SizeBytes;
                pCreated.Value = file.CreatedUtc.ToUnixTimeMilliseconds();
                pModified.Value = file.ModifiedUtc.ToUnixTimeMilliseconds();
                pIndexed.Value = file.IndexedUtc.ToUnixTimeMilliseconds();
                pProject.Value = (object?)file.ProjectId ?? DBNull.Value;
                pState.Value = (int)file.State;
                pFingerprint.Value = file.Fingerprint;
                pFileIdentity.Value = (object?)file.FileIdentity ?? DBNull.Value;
                pVolumeSerial.Value = (object?)file.VolumeSerial ?? DBNull.Value;

                if (!string.IsNullOrWhiteSpace(file.FileIdentity)
                    && !string.IsNullOrWhiteSpace(file.VolumeSerial))
                {
                    pMovePath.Value = file.Path;
                    pMoveFileIdentity.Value = file.FileIdentity;
                    pMoveVolumeSerial.Value = file.VolumeSerial;
                    await identityMove.ExecuteNonQueryAsync(cancellationToken);
                }

                var id = (long)(await upsert.ExecuteScalarAsync(cancellationToken))!;
                file.Id = id;

                pDeleteId.Value = id;
                await ftsDelete.ExecuteNonQueryAsync(cancellationToken);

                pFtsId.Value = id;
                pFtsName.Value = item.SearchableName;
                pFtsPath.Value = item.SearchablePath;
                pFtsContent.Value = (object?)item.SearchableContent ?? string.Empty;
                await ftsInsert.ExecuteNonQueryAsync(cancellationToken);

                pMetadataDeleteId.Value = id;
                await metadataDelete.ExecuteNonQueryAsync(cancellationToken);

                if (item.Metadata.Count > 0)
                {
                    pMetadataId.Value = id;
                    foreach (var metadata in item.Metadata)
                    {
                        if (string.IsNullOrWhiteSpace(metadata.Key))
                        {
                            continue;
                        }

                        pMetadataKey.Value = metadata.Key;
                        pMetadataText.Value = (object?)metadata.TextValue ?? DBNull.Value;
                        pMetadataNumber.Value = (object?)metadata.NumberValue ?? DBNull.Value;
                        await metadataInsert.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                written++;
            }

            await transaction.CommitAsync(cancellationToken);
            return written;
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<int> TouchFilesAsync(
        IReadOnlyList<string> paths, DateTimeOffset scannedUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return 0;
        }

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE files SET indexed_utc = $when WHERE path = $path;";
            var pWhen = command.Parameters.Add("$when", SqliteType.Integer);
            var pPath = command.Parameters.Add("$path", SqliteType.Text);
            pWhen.Value = scannedUtc.ToUnixTimeMilliseconds();

            var count = 0;
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pPath.Value = path;
                count += await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return count;
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<int> DeleteFilesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return 0;
        }

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            await using var fts = connection.CreateCommand();
            fts.Transaction = transaction;
            fts.CommandText = "DELETE FROM files_fts WHERE rowid IN (SELECT id FROM files WHERE path = $path);";
            var pFtsPath = fts.Parameters.Add("$path", SqliteType.Text);

            await using var del = connection.CreateCommand();
            del.Transaction = transaction;
            del.CommandText = "DELETE FROM files WHERE path = $path;";
            var pPath = del.Parameters.Add("$path", SqliteType.Text);

            var removed = 0;
            foreach (var path in paths)
            {
                pFtsPath.Value = path;
                await fts.ExecuteNonQueryAsync(cancellationToken);
                pPath.Value = path;
                removed += await del.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return removed;
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<int> DeleteSubtreeAsync(string rootPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return 0;
        }

        var prefix = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var like = IndexQueryBuilder.EscapeLike(prefix + Path.DirectorySeparatorChar) + "%";

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            await using (var fts = connection.CreateCommand())
            {
                fts.Transaction = transaction;
                fts.CommandText = """
                    DELETE FROM files_fts WHERE rowid IN (
                        SELECT id FROM files WHERE path = $exact OR path LIKE $like ESCAPE '\'
                    );
                    """;
                fts.Parameters.AddWithValue("$exact", prefix);
                fts.Parameters.AddWithValue("$like", like);
                await fts.ExecuteNonQueryAsync(cancellationToken);
            }

            int removed;
            await using (var del = connection.CreateCommand())
            {
                del.Transaction = transaction;
                del.CommandText = @"DELETE FROM files WHERE path = $exact OR path LIKE $like ESCAPE '\';";
                del.Parameters.AddWithValue("$exact", prefix);
                del.Parameters.AddWithValue("$like", like);
                removed = await del.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return removed;
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<int> SweepStaleAsync(long locationId, DateTimeOffset scanStartedUtc, CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var cutoff = scanStartedUtc.ToUnixTimeMilliseconds();

            await using (var fts = connection.CreateCommand())
            {
                fts.Transaction = transaction;
                fts.CommandText = """
                    DELETE FROM files_fts WHERE rowid IN (
                        SELECT id FROM files WHERE location_id = $loc AND indexed_utc < $cutoff
                    );
                    """;
                fts.Parameters.AddWithValue("$loc", locationId);
                fts.Parameters.AddWithValue("$cutoff", cutoff);
                await fts.ExecuteNonQueryAsync(cancellationToken);
            }

            int removed;
            await using (var del = connection.CreateCommand())
            {
                del.Transaction = transaction;
                del.CommandText = "DELETE FROM files WHERE location_id = $loc AND indexed_utc < $cutoff;";
                del.Parameters.AddWithValue("$loc", locationId);
                del.Parameters.AddWithValue("$cutoff", cutoff);
                removed = await del.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return removed;
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IndexedFile?> GetByPathAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {IndexQueryBuilder.FileColumns} FROM files f WHERE f.path = $path LIMIT 1;";
        command.Parameters.AddWithValue("$path", path);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadFile(reader) : null;
    }

    /// <inheritdoc />
    public async Task<string?> GetContentAsync(long fileId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT content FROM files_fts WHERE rowid = $id;";
        command.Parameters.AddWithValue("$id", fileId);
        var value = await command.ExecuteScalarAsync(cancellationToken) as string;
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <inheritdoc />
    public async Task ReplaceArchiveEntriesAsync(
        long fileId, IReadOnlyList<ArchiveEntryWrite> entries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            await using (var del = connection.CreateCommand())
            {
                del.Transaction = transaction;
                del.CommandText = "DELETE FROM archive_entries WHERE file_id = $id;";
                del.Parameters.AddWithValue("$id", fileId);
                await del.ExecuteNonQueryAsync(cancellationToken);
            }

            if (entries.Count > 0)
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText =
                    "INSERT INTO archive_entries (file_id, entry_name, entry_size) VALUES ($id, $name, $size);";
                var pId = insert.Parameters.Add("$id", SqliteType.Integer);
                var pName = insert.Parameters.Add("$name", SqliteType.Text);
                var pSize = insert.Parameters.Add("$size", SqliteType.Integer);
                pId.Value = fileId;

                foreach (var entry in entries)
                {
                    pName.Value = entry.Name;
                    pSize.Value = entry.SizeBytes;
                    await insert.ExecuteNonQueryAsync(cancellationToken);
                }
            }

            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ArchiveEntryWrite>> GetArchiveEntriesAsync(
        long fileId, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT entry_name, entry_size
            FROM archive_entries
            WHERE file_id = $id
            ORDER BY entry_name
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$id", fileId);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2_000));

        var entries = new List<ArchiveEntryWrite>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new ArchiveEntryWrite(
                reader.GetString(0),
                reader.IsDBNull(1) ? 0 : reader.GetInt64(1)));
        }

        return entries;
    }

    // ---- Projects --------------------------------------------------------

    /// <inheritdoc />
    public async Task<long> UpsertProjectAsync(DetectedProject project, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO projects (path, name, kind, marker_path, modified_utc, detected_utc,
                                      file_count, has_git, git_branch, is_favorite)
                VALUES ($path, $name, $kind, $marker, $modified, $detected, $count, $git, $branch, $fav)
                ON CONFLICT(path) DO UPDATE SET
                    name         = excluded.name,
                    kind         = excluded.kind,
                    marker_path  = excluded.marker_path,
                    modified_utc = excluded.modified_utc,
                    detected_utc = excluded.detected_utc,
                    has_git      = excluded.has_git,
                    git_branch   = excluded.git_branch
                RETURNING id;
                """;
            command.Parameters.AddWithValue("$path", project.Path);
            command.Parameters.AddWithValue("$name", project.Name);
            command.Parameters.AddWithValue("$kind", (int)project.Kind);
            command.Parameters.AddWithValue("$marker", (object?)project.MarkerPath ?? DBNull.Value);
            command.Parameters.AddWithValue("$modified", project.ModifiedUtc.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$detected", project.DetectedUtc.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$count", project.FileCount);
            command.Parameters.AddWithValue("$git", project.HasGit ? 1 : 0);
            command.Parameters.AddWithValue("$branch", (object?)project.GitBranch ?? DBNull.Value);
            command.Parameters.AddWithValue("$fav", project.IsFavorite ? 1 : 0);

            var id = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
            project.Id = id;
            return id;
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DetectedProject>> GetProjectsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, path, name, kind, marker_path, modified_utc, detected_utc,
                   file_count, has_git, git_branch, is_favorite
            FROM projects
            ORDER BY is_favorite DESC, modified_utc DESC;
            """;

        var results = new List<DetectedProject>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new DetectedProject
            {
                Id = reader.GetInt64(0),
                Path = reader.GetString(1),
                Name = reader.GetString(2),
                Kind = (ProjectKind)reader.GetInt64(3),
                MarkerPath = reader.IsDBNull(4) ? null : reader.GetString(4),
                ModifiedUtc = FromUnixMs(reader.GetInt64(5)),
                DetectedUtc = FromUnixMs(reader.GetInt64(6)),
                FileCount = reader.GetInt64(7),
                HasGit = reader.GetInt64(8) != 0,
                GitBranch = reader.IsDBNull(9) ? null : reader.GetString(9),
                IsFavorite = reader.GetInt64(10) != 0,
            });
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<int> RemoveMissingProjectsAsync(IReadOnlySet<string> livePaths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(livePaths);

        var existing = await GetProjectsAsync(cancellationToken);
        var doomed = existing.Where(p => !livePaths.Contains(p.Path)).Select(p => p.Id).ToList();
        if (doomed.Count == 0)
        {
            return 0;
        }

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM projects WHERE id = $id;";
            var pId = command.Parameters.Add("$id", SqliteType.Integer);

            var removed = 0;
            foreach (var id in doomed)
            {
                pId.Value = id;
                removed += await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return removed;
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task SetProjectFavoriteAsync(long projectId, bool isFavorite, CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE projects SET is_favorite = $fav WHERE id = $id;";
            command.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
            command.Parameters.AddWithValue("$id", projectId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RefreshProjectFileCountsAsync(CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE projects SET file_count =
                    (SELECT COUNT(*) FROM files WHERE files.project_id = projects.id);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    // ---- Search ----------------------------------------------------------

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexMatch>> SearchAsync(
        SearchQuery query, SearchMode mode, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.IsEmpty)
        {
            return [];
        }

        var matches = new List<IndexMatch>(limit);
        var seen = new HashSet<long>();

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);

        var primary = IndexQueryBuilder.Build(query, mode, limit);
        await RunAsync(primary, matches, seen, cancellationToken, connection);

        // The full-text pass matches whole tokens and prefixes. When it under-delivers,
        // widen with a substring scan so fragments inside compound names still resolve.
        //
        // "Under-delivers" deliberately means "found almost nothing", not "did not fill
        // the page". The widening passes below scan rather than seek, so running them for
        // a query that already returned a screenful of good matches costs the user real
        // latency and adds nothing they would have wanted to see.
        if (matches.Count < WideningThreshold && query.PositiveTokens.Count > 0)
        {
            var fallback = IndexQueryBuilder.BuildSubstringFallback(query, mode, limit - matches.Count);
            if (fallback.Sql.Length > 0)
            {
                await RunAsync(fallback, matches, seen, cancellationToken, connection);
            }
        }

        // Typo tolerance is a NEXUS 1.5 module. Exact, prefix and substring matching
        // above is complete on its own, so a 1.0 build simply stops widening here.
        //
        // It runs only when nothing was found at all. Guessing at a typo while the user
        // is already looking at real matches would push worse results into a good list,
        // and this is the most expensive pass in the store.
        if (matches.Count == 0 && query.PositiveTokens.Count > 0 && ReleaseFeatures.FuzzySearch)
        {
            var fuzzyLimit = Math.Clamp((limit - matches.Count) * 30, 120, 1_200);
            var fuzzy = IndexQueryBuilder.BuildFuzzyCandidateQuery(query, mode, fuzzyLimit);
            if (fuzzy.Sql.Length > 0)
            {
                await RunFuzzyAsync(fuzzy, query, matches, seen, limit - matches.Count, cancellationToken, connection);
            }
        }

        // Archive members are a separate table and are only consulted when there is room,
        // because an archive hit is weaker evidence than a direct file hit.
        if (matches.Count < WideningThreshold
            && (query.PositiveTokens.Count > 0 || query.ResourceFormats.Count > 0)
            && mode is not SearchMode.Code)
        {
            var archive = IndexQueryBuilder.BuildArchiveQuery(query, Math.Min(25, limit - matches.Count));
            if (archive.Sql.Length > 0)
            {
                await RunAsync(archive, matches, seen, cancellationToken, connection, isArchive: true);
            }
        }

        return matches;
    }

    private async Task RunAsync(
        IndexQuery query,
        List<IndexMatch> matches,
        HashSet<long> seen,
        CancellationToken cancellationToken,
        SqliteConnection connection,
        bool isArchive = false)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = query.Sql;
        foreach (var (name, value) in query.Parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var file = ReadFile(reader);
                if (!seen.Add(file.Id))
                {
                    if (isArchive && !string.IsNullOrWhiteSpace(reader.IsDBNull(IndexQueryBuilder.SearchSnippetColumn)
                            ? null
                            : reader.GetString(IndexQueryBuilder.SearchSnippetColumn)))
                    {
                        var archiveMatch = reader.GetString(IndexQueryBuilder.SearchSnippetColumn);
                        var existingIndex = matches.FindIndex(match => match.File.Id == file.Id);
                        if (existingIndex >= 0 && string.IsNullOrWhiteSpace(matches[existingIndex].ArchiveMatch))
                        {
                            matches[existingIndex] = matches[existingIndex] with { ArchiveMatch = archiveMatch };
                        }
                    }

                    continue;
                }

                var ocrStatus = reader.IsDBNull(19) ? null : (OcrIndexStatus?)(OcrIndexStatus)(int)reader.GetInt64(19);
                var ocrEngine = reader.IsDBNull(20) ? null : reader.GetString(20);
                var ocrConfidence = reader.IsDBNull(21) ? null : (double?)reader.GetDouble(21);
                var score = reader.GetDouble(IndexQueryBuilder.SearchScoreColumn);
                var snippet = reader.IsDBNull(IndexQueryBuilder.SearchSnippetColumn)
                    ? null
                    : reader.GetString(IndexQueryBuilder.SearchSnippetColumn);

                matches.Add(isArchive
                    ? new IndexMatch(file, score, Snippet: null, MatchLine: null, ArchiveMatch: snippet,
                        OcrStatus: ocrStatus, OcrEngine: ocrEngine, OcrConfidence: ocrConfidence)
                    : new IndexMatch(file, score, snippet,
                        OcrStatus: ocrStatus, OcrEngine: ocrEngine, OcrConfidence: ocrConfidence));
            }
        }
        catch (SqliteException ex)
        {
            // A malformed MATCH expression must degrade to "no full-text results", never
            // to a failed search. The raw error goes to the log only.
            _logger.LogWarning(ex, "Index query failed and was skipped: {Message}", ex.Message);
        }
    }

    private async Task RunFuzzyAsync(
        IndexQuery query,
        SearchQuery searchQuery,
        List<IndexMatch> matches,
        HashSet<long> seen,
        int limit,
        CancellationToken cancellationToken,
        SqliteConnection connection)
    {
        if (limit <= 0)
        {
            return;
        }

        var candidates = new List<IndexMatch>();
        await using var command = connection.CreateCommand();
        command.CommandText = query.Sql;
        foreach (var (name, value) in query.Parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var file = ReadFile(reader);
                if (seen.Contains(file.Id))
                {
                    continue;
                }

                var score = FuzzyFileScore(file, searchQuery);
                if (score < 0.58)
                {
                    continue;
                }

                var ocrStatus = reader.IsDBNull(19) ? null : (OcrIndexStatus?)(OcrIndexStatus)(int)reader.GetInt64(19);
                var ocrEngine = reader.IsDBNull(20) ? null : reader.GetString(20);
                var ocrConfidence = reader.IsDBNull(21) ? null : (double?)reader.GetDouble(21);
                candidates.Add(new IndexMatch(
                    file,
                    score * 0.55,
                    Snippet: "Typo-tolerant filename match",
                    OcrStatus: ocrStatus,
                    OcrEngine: ocrEngine,
                    OcrConfidence: ocrConfidence));
            }
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Fuzzy index query failed and was skipped: {Message}", ex.Message);
            return;
        }

        foreach (var candidate in candidates
                     .OrderByDescending(c => c.TextScore)
                     .ThenByDescending(c => c.File.ModifiedUtc)
                     .Take(limit))
        {
            if (seen.Add(candidate.File.Id))
            {
                matches.Add(candidate);
            }
        }
    }

    private static double FuzzyFileScore(IndexedFile file, SearchQuery query)
    {
        var queryTokens = query.PositiveTokens
            .Where(t => t.Match != TokenMatch.Wildcard && t.Normalized.Length >= 3)
            .Select(t => t.Normalized)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (queryTokens.Count == 0)
        {
            return 0;
        }

        var candidateTokens = new HashSet<string>(TextNormalizer.Tokenize(file.Name), StringComparer.Ordinal);
        candidateTokens.UnionWith(TextNormalizer.TokenizeIdentifier(file.Name));
        candidateTokens.UnionWith(TextNormalizer.Tokenize(file.NameWithoutExtension));
        candidateTokens.UnionWith(TextNormalizer.Tokenize(file.Directory));

        if (candidateTokens.Count == 0)
        {
            return 0;
        }

        double total = 0;
        foreach (var token in queryTokens)
        {
            var stem = TextNormalizer.Stem(token);
            var best = 0.0;
            foreach (var candidate in candidateTokens)
            {
                if (candidate.Length == 0)
                {
                    continue;
                }

                if (string.Equals(candidate, token, StringComparison.Ordinal)
                    || candidate.StartsWith(token, StringComparison.Ordinal)
                    || token.StartsWith(candidate, StringComparison.Ordinal)
                    || string.Equals(TextNormalizer.Stem(candidate), stem, StringComparison.Ordinal))
                {
                    best = 1.0;
                    break;
                }

                if (candidate.Length >= 3)
                {
                    best = Math.Max(best, FuzzyMatcher.Similarity(candidate, token));
                }
            }

            if (best < 0.62)
            {
                return 0;
            }

            total += best;
        }

        return total / queryTokens.Count;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexedFile>> GetRecentlyIndexedAsync(int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {IndexQueryBuilder.FileColumns} FROM files f
            WHERE f.is_directory = 0
            ORDER BY f.indexed_utc DESC, f.modified_utc DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadFilesAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexedFile>> GetFrequentlyOpenedAsync(int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {IndexQueryBuilder.FileColumns} FROM result_usage u
            JOIN files f ON f.path = u.location
            ORDER BY u.open_count DESC, u.last_open_utc DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadFilesAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexedFile>> GetDuplicateCandidatesAsync(
        long minSizeBytes, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {IndexQueryBuilder.FileColumns}
            FROM files f
            WHERE f.is_directory = 0
              AND f.size_bytes >= $minSize
              AND f.size_bytes IN (
                  SELECT size_bytes
                  FROM files
                  WHERE is_directory = 0
                    AND size_bytes >= $minSize
                  GROUP BY size_bytes
                  HAVING COUNT(*) > 1
              )
            ORDER BY f.size_bytes DESC, f.path ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$minSize", Math.Max(0, minSizeBytes));
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        return await ReadFilesAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexedFile>> GetRelatedFilesAsync(
        string path, int limit, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {IndexQueryBuilder.FileColumns}
            FROM files target
            JOIN files f ON f.id <> target.id
            WHERE target.path = $path
              AND (
                  f.directory = target.directory
                  OR (target.project_id IS NOT NULL AND f.project_id = target.project_id)
              )
            ORDER BY
                CASE WHEN f.directory = target.directory THEN 0 ELSE 1 END,
                CASE WHEN target.project_id IS NOT NULL AND f.project_id = target.project_id THEN 0 ELSE 1 END,
                CASE WHEN f.extension = target.extension THEN 0 ELSE 1 END,
                ABS(f.modified_utc - target.modified_utc),
                f.name ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        return await ReadFilesAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexedFile>> GetImageFilesAsync(
        int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {IndexQueryBuilder.FileColumns}
            FROM files f
            WHERE f.is_directory = 0
              AND f.kind = $imageKind
            ORDER BY f.modified_utc DESC, f.path ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$imageKind", (int)ResultKind.Image);
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        return await ReadFilesAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexedFile>> GetVideoFilesAsync(
        int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {IndexQueryBuilder.FileColumns}
            FROM files f
            WHERE f.is_directory = 0
              AND f.kind = $videoKind
            ORDER BY f.modified_utc DESC, f.path ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$videoKind", (int)ResultKind.Video);
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        return await ReadFilesAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexedFile>> GetAudioVideoFilesAsync(
        int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {IndexQueryBuilder.FileColumns}
            FROM files f
            WHERE f.is_directory = 0
              AND f.kind IN ($audioKind, $videoKind)
            ORDER BY f.modified_utc DESC, f.path ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$audioKind", (int)ResultKind.Audio);
        command.Parameters.AddWithValue("$videoKind", (int)ResultKind.Video);
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        return await ReadFilesAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async Task RecordOpenAsync(string location, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            return;
        }

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO result_usage (location, open_count, last_open_utc)
                VALUES ($loc, 1, $now)
                ON CONFLICT(location) DO UPDATE SET
                    open_count    = open_count + 1,
                    last_open_utc = excluded.last_open_utc;
                """;
            command.Parameters.AddWithValue("$loc", location);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    // ---- Change Journal --------------------------------------------------

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexedIdentityEntry>> GetIdentityMapAsync(
        string volumeSerial, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(volumeSerial))
        {
            return [];
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT file_identity, path, is_directory, location_id
            FROM files
            WHERE volume_serial = $volume
              AND file_identity IS NOT NULL
              AND file_identity <> '';
            """;
        command.Parameters.AddWithValue("$volume", volumeSerial);

        var results = new List<IndexedIdentityEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new IndexedIdentityEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2) != 0,
                reader.GetInt64(3)));
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<ChangeJournalState?> GetChangeJournalStateAsync(
        string volumeSerial, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(volumeSerial))
        {
            return null;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT volume_serial, volume_root, file_system, journal_id, last_processed_usn, updated_utc, status
            FROM change_journal_state
            WHERE volume_serial = $volume;
            """;
        command.Parameters.AddWithValue("$volume", volumeSerial);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJournalState(reader) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChangeJournalState>> GetChangeJournalStatesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT volume_serial, volume_root, file_system, journal_id, last_processed_usn, updated_utc, status
            FROM change_journal_state
            ORDER BY volume_root COLLATE NOCASE;
            """;

        var states = new List<ChangeJournalState>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            states.Add(ReadJournalState(reader));
        }

        return states;
    }

    /// <inheritdoc />
    public async Task UpsertChangeJournalStateAsync(
        ChangeJournalState state, CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO change_journal_state
                    (volume_serial, volume_root, file_system, journal_id, last_processed_usn, updated_utc, status)
                VALUES ($volume, $root, $fs, $journal, $usn, $updated, $status)
                ON CONFLICT(volume_serial) DO UPDATE SET
                    volume_root        = excluded.volume_root,
                    file_system        = excluded.file_system,
                    journal_id         = excluded.journal_id,
                    last_processed_usn = excluded.last_processed_usn,
                    updated_utc        = excluded.updated_utc,
                    status             = excluded.status;
                """;
            command.Parameters.AddWithValue("$volume", state.VolumeSerial);
            command.Parameters.AddWithValue("$root", state.VolumeRoot);
            command.Parameters.AddWithValue("$fs", state.FileSystem);
            command.Parameters.AddWithValue("$journal", state.JournalId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$usn", state.LastProcessedUsn);
            command.Parameters.AddWithValue("$updated", state.UpdatedUtc.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$status", state.Status);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    // ---- OCR -------------------------------------------------------------

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, OcrFingerprintEntry>> GetDirectoryOcrFingerprintsAsync(
        string directory, CancellationToken cancellationToken = default)
    {
        var map = new Dictionary<string, OcrFingerprintEntry>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return map;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.path, o.source_fingerprint, o.status
            FROM files f
            JOIN ocr_results o ON o.file_id = f.id
            WHERE f.directory = $dir;
            """;
        command.Parameters.AddWithValue("$dir", directory);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var path = reader.GetString(0);
            map[path] = new OcrFingerprintEntry(
                path,
                reader.GetString(1),
                (OcrIndexStatus)reader.GetInt64(2));
        }

        return map;
    }

    /// <inheritdoc />
    public async Task UpsertOcrResultsAsync(
        IReadOnlyList<OcrIndexEntry> results, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (results.Count == 0)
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
                INSERT INTO ocr_results
                    (file_id, source_path, source_fingerprint, status, engine, language,
                     page_count, mean_confidence, processed_utc, error_message)
                VALUES
                    ($file, $path, $fingerprint, $status, $engine, $language,
                     $pages, $confidence, $processed, $error)
                ON CONFLICT(file_id) DO UPDATE SET
                    source_path        = excluded.source_path,
                    source_fingerprint = excluded.source_fingerprint,
                    status             = excluded.status,
                    engine             = excluded.engine,
                    language           = excluded.language,
                    page_count         = excluded.page_count,
                    mean_confidence    = excluded.mean_confidence,
                    processed_utc      = excluded.processed_utc,
                    error_message      = excluded.error_message;
                """;

            var pFile = command.Parameters.Add("$file", SqliteType.Integer);
            var pPath = command.Parameters.Add("$path", SqliteType.Text);
            var pFingerprint = command.Parameters.Add("$fingerprint", SqliteType.Text);
            var pStatus = command.Parameters.Add("$status", SqliteType.Integer);
            var pEngine = command.Parameters.Add("$engine", SqliteType.Text);
            var pLanguage = command.Parameters.Add("$language", SqliteType.Text);
            var pPages = command.Parameters.Add("$pages", SqliteType.Integer);
            var pConfidence = command.Parameters.Add("$confidence", SqliteType.Real);
            var pProcessed = command.Parameters.Add("$processed", SqliteType.Integer);
            var pError = command.Parameters.Add("$error", SqliteType.Text);

            foreach (var result in results)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.FileId <= 0)
                {
                    continue;
                }

                pFile.Value = result.FileId;
                pPath.Value = result.SourcePath;
                pFingerprint.Value = result.SourceFingerprint;
                pStatus.Value = (int)result.Status;
                pEngine.Value = result.Engine;
                pLanguage.Value = result.Language;
                pPages.Value = result.PageCount;
                pConfidence.Value = (object?)result.MeanConfidence ?? DBNull.Value;
                pProcessed.Value = result.ProcessedUtc.ToUnixTimeMilliseconds();
                pError.Value = (object?)result.ErrorMessage ?? DBNull.Value;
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
    public async Task<OcrIndexSummary> GetOcrSummaryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                SUM(CASE WHEN status = $indexed THEN 1 ELSE 0 END),
                SUM(CASE WHEN status = $empty THEN 1 ELSE 0 END),
                SUM(CASE WHEN status = $failed THEN 1 ELSE 0 END),
                SUM(CASE WHEN status = $skipped THEN 1 ELSE 0 END),
                MAX(processed_utc)
            FROM ocr_results;
            """;
        command.Parameters.AddWithValue("$indexed", (int)OcrIndexStatus.Indexed);
        command.Parameters.AddWithValue("$empty", (int)OcrIndexStatus.Empty);
        command.Parameters.AddWithValue("$failed", (int)OcrIndexStatus.Failed);
        command.Parameters.AddWithValue("$skipped", (int)OcrIndexStatus.Skipped);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new OcrIndexSummary(0, 0, 0, 0, null);
        }

        return new OcrIndexSummary(
            reader.IsDBNull(0) ? 0 : reader.GetInt64(0),
            reader.IsDBNull(1) ? 0 : reader.GetInt64(1),
            reader.IsDBNull(2) ? 0 : reader.GetInt64(2),
            reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
            reader.IsDBNull(4) ? null : FromUnixMs(reader.GetInt64(4)));
    }

    // ---- Maintenance -----------------------------------------------------

    /// <inheritdoc />
    public async Task<IndexStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM files),
                (SELECT COUNT(*) FROM files WHERE is_directory = 0),
                (SELECT COUNT(*) FROM files WHERE is_directory = 1),
                (SELECT COUNT(*) FROM files WHERE kind = $codeKind),
                (SELECT COUNT(*) FROM files WHERE state = 1),
                (SELECT COUNT(*) FROM projects),
                (SELECT COUNT(*) FROM archive_entries),
                (SELECT COALESCE(SUM(size_bytes), 0) FROM files WHERE is_directory = 0),
                (SELECT MAX(last_scan_utc) FROM locations);
            """;
        command.Parameters.AddWithValue("$codeKind", (int)ResultKind.Code);

        long total = 0, files = 0, folders = 0, code = 0, content = 0, projects = 0, archives = 0, bytes = 0;
        DateTimeOffset? lastScan = null;

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                total = reader.GetInt64(0);
                files = reader.GetInt64(1);
                folders = reader.GetInt64(2);
                code = reader.GetInt64(3);
                content = reader.GetInt64(4);
                projects = reader.GetInt64(5);
                archives = reader.GetInt64(6);
                bytes = reader.GetInt64(7);
                lastScan = reader.IsDBNull(8) ? null : FromUnixMs(reader.GetInt64(8));
            }
        }

        var byKind = new Dictionary<ResultKind, long>();
        await using (var kindCommand = connection.CreateCommand())
        {
            kindCommand.CommandText = "SELECT kind, COUNT(*) FROM files GROUP BY kind;";
            await using var reader = await kindCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                byKind[(ResultKind)reader.GetInt64(0)] = reader.GetInt64(1);
            }
        }

        return new IndexStatistics
        {
            TotalItems = total,
            Files = files,
            Folders = folders,
            CodeFiles = code,
            ContentIndexed = content,
            Projects = projects,
            ArchiveEntries = archives,
            IndexedContentBytes = bytes,
            DatabaseBytes = _database.GetFileSizeBytes(),
            LastScanUtc = lastScan,
            ByKind = byKind,
        };
    }

    /// <inheritdoc />
    public Task ClearIndexAsync(CancellationToken cancellationToken = default) =>
        _database.ClearIndexAsync(cancellationToken);

    /// <inheritdoc />
    public Task OptimizeAsync(CancellationToken cancellationToken = default) =>
        _database.OptimizeAsync(cancellationToken);

    // ---- Mapping ---------------------------------------------------------

    private static async Task<IReadOnlyList<IndexedFile>> ReadFilesAsync(
        SqliteCommand command, CancellationToken cancellationToken)
    {
        var results = new List<IndexedFile>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadFile(reader));
        }

        return results;
    }

    private static IndexedFile ReadFile(System.Data.Common.DbDataReader reader)
    {
        var name = reader.GetString(4);
        return new IndexedFile
        {
            Id = reader.GetInt64(0),
            LocationId = reader.GetInt64(1),
            Path = reader.GetString(2),
            Directory = reader.GetString(3),
            Name = name,
            // Derived rather than read from stem_norm: that column is case-folded for
            // matching, and ranking needs the original casing to split identifiers.
            NameWithoutExtension = System.IO.Path.GetFileNameWithoutExtension(name),
            Extension = reader.GetString(7),
            Kind = (ResultKind)reader.GetInt64(8),
            IsDirectory = reader.GetInt64(9) != 0,
            SizeBytes = reader.GetInt64(10),
            CreatedUtc = FromUnixMs(reader.GetInt64(11)),
            ModifiedUtc = FromUnixMs(reader.GetInt64(12)),
            IndexedUtc = FromUnixMs(reader.GetInt64(13)),
            ProjectId = reader.IsDBNull(14) ? null : reader.GetInt64(14),
            State = (IndexEntryState)reader.GetInt64(15),
            Fingerprint = reader.GetString(16),
            FileIdentity = reader.IsDBNull(17) ? null : reader.GetString(17),
            VolumeSerial = reader.IsDBNull(18) ? null : reader.GetString(18),
        };
    }

    private static ChangeJournalState ReadJournalState(System.Data.Common.DbDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            ulong.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture),
            reader.GetInt64(4),
            FromUnixMs(reader.GetInt64(5)),
            reader.GetString(6));

    private static DateTimeOffset FromUnixMs(long value) => DateTimeOffset.FromUnixTimeMilliseconds(value);
}
