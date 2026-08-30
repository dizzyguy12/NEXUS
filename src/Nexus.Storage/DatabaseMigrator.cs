namespace Nexus.Storage;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

/// <summary>
/// Versioned, forward-only schema migration. Each step runs inside a transaction and the
/// recorded version only advances after the step commits, so an interrupted upgrade is
/// retried rather than leaving a half-migrated database. Existing user data is never
/// dropped to accommodate a schema change.
/// </summary>
public static class DatabaseMigrator
{
    /// <summary>Schema version this build expects.</summary>
    public const int TargetVersion = 8;

    private delegate Task MigrationStep(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct);

    private static readonly IReadOnlyDictionary<int, MigrationStep> Steps = new Dictionary<int, MigrationStep>
    {
        [1] = MigrateToV1,
        [2] = MigrateToV2,
        [3] = MigrateToV3,
        [4] = MigrateToV4,
        [5] = MigrateToV5,
        [6] = MigrateToV6,
        [7] = MigrateToV7,
        [8] = MigrateToV8,
    };

    /// <summary>Brings the database up to <see cref="TargetVersion"/> and returns the resulting version.</summary>
    public static async Task<int> MigrateAsync(
        SqliteConnection connection,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var current = await GetVersionAsync(connection, cancellationToken);

        if (current > TargetVersion)
        {
            // A newer build wrote this file. Refuse to downgrade rather than corrupt it.
            throw new NexusStorageException(
                $"The index database was created by a newer version of NEXUS (schema v{current}); this build supports v{TargetVersion}.");
        }

        while (current < TargetVersion)
        {
            var next = current + 1;
            if (!Steps.TryGetValue(next, out var step))
            {
                throw new NexusStorageException($"No migration defined for schema version {next}.");
            }

            logger.LogInformation("Migrating index database schema {From} -> {To}.", current, next);

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await step(connection, transaction, cancellationToken);
            await SetVersionAsync(connection, transaction, next, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            current = next;
        }

        return current;
    }

    /// <summary>Reads the recorded schema version; 0 for a brand-new file.</summary>
    public static async Task<int> GetVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is long v ? (int)v : 0;
    }

    private static async Task SetVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int version,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // PRAGMA does not accept parameters; the value is an int we produced ourselves.
        command.CommandText = $"PRAGMA user_version = {version};";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateToV1(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            -- ---------------------------------------------------------------
            -- Indexed roots the user granted NEXUS access to.
            -- ---------------------------------------------------------------
            CREATE TABLE locations (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                path            TEXT    NOT NULL COLLATE NOCASE,
                display_name    TEXT    NOT NULL,
                is_enabled      INTEGER NOT NULL DEFAULT 1,
                index_content   INTEGER NOT NULL DEFAULT 1,
                last_scan_utc   INTEGER NULL
            );
            CREATE UNIQUE INDEX ux_locations_path ON locations(path);

            -- ---------------------------------------------------------------
            -- Detected project roots.
            -- ---------------------------------------------------------------
            CREATE TABLE projects (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                path            TEXT    NOT NULL COLLATE NOCASE,
                name            TEXT    NOT NULL,
                kind            INTEGER NOT NULL,
                marker_path     TEXT    NULL,
                modified_utc    INTEGER NOT NULL,
                detected_utc    INTEGER NOT NULL,
                file_count      INTEGER NOT NULL DEFAULT 0,
                has_git         INTEGER NOT NULL DEFAULT 0,
                git_branch      TEXT    NULL,
                is_favorite     INTEGER NOT NULL DEFAULT 0
            );
            CREATE UNIQUE INDEX ux_projects_path ON projects(path);
            CREATE INDEX ix_projects_kind ON projects(kind);
            CREATE INDEX ix_projects_modified ON projects(modified_utc DESC);

            -- ---------------------------------------------------------------
            -- The index itself. `path` is unique and case-insensitive because
            -- Windows treats C:\A\B and c:\a\b as the same file.
            -- ---------------------------------------------------------------
            CREATE TABLE files (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                location_id     INTEGER NOT NULL REFERENCES locations(id) ON DELETE CASCADE,
                path            TEXT    NOT NULL COLLATE NOCASE,
                directory       TEXT    NOT NULL COLLATE NOCASE,
                name            TEXT    NOT NULL COLLATE NOCASE,
                name_norm       TEXT    NOT NULL,
                stem_norm       TEXT    NOT NULL,
                extension       TEXT    NOT NULL COLLATE NOCASE,
                kind            INTEGER NOT NULL,
                is_directory    INTEGER NOT NULL DEFAULT 0,
                size_bytes      INTEGER NOT NULL DEFAULT 0,
                created_utc     INTEGER NOT NULL,
                modified_utc    INTEGER NOT NULL,
                indexed_utc     INTEGER NOT NULL,
                project_id      INTEGER NULL REFERENCES projects(id) ON DELETE SET NULL,
                state           INTEGER NOT NULL DEFAULT 0,
                fingerprint     TEXT    NOT NULL DEFAULT ''
            );
            CREATE UNIQUE INDEX ux_files_path      ON files(path);
            CREATE INDEX ix_files_location         ON files(location_id);
            CREATE INDEX ix_files_directory        ON files(directory);
            CREATE INDEX ix_files_extension        ON files(extension);
            CREATE INDEX ix_files_kind             ON files(kind);
            CREATE INDEX ix_files_modified         ON files(modified_utc DESC);
            CREATE INDEX ix_files_size             ON files(size_bytes DESC);
            CREATE INDEX ix_files_project          ON files(project_id);
            CREATE INDEX ix_files_scan             ON files(location_id, indexed_utc);
            CREATE INDEX ix_files_name             ON files(name);

            -- ---------------------------------------------------------------
            -- Full-text index. Standalone rather than external-content so that
            -- extracted document text can live here without bloating `files`.
            -- rowid is always files.id, which makes updates a delete + insert
            -- by primary key.
            -- ---------------------------------------------------------------
            CREATE VIRTUAL TABLE files_fts USING fts5(
                name,
                path,
                content,
                tokenize = 'unicode61 remove_diacritics 2'
            );

            -- ---------------------------------------------------------------
            -- Names of members inside indexed archives.
            -- ---------------------------------------------------------------
            CREATE TABLE archive_entries (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                file_id     INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                entry_name  TEXT    NOT NULL COLLATE NOCASE,
                entry_size  INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX ix_archive_file ON archive_entries(file_id);
            CREATE INDEX ix_archive_name ON archive_entries(entry_name);

            -- ---------------------------------------------------------------
            -- Structured metadata used by advanced filters. Introduced in v2
            -- for upgraded databases; included here so a brand-new v1 step has
            -- the same base shape before v2's idempotent indexes run.
            -- ---------------------------------------------------------------
            CREATE TABLE file_metadata (
                file_id       INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                key           TEXT    NOT NULL COLLATE NOCASE,
                text_value    TEXT    NULL COLLATE NOCASE,
                number_value  REAL    NULL
            );
            CREATE INDEX ix_file_metadata_key_text ON file_metadata(key, text_value);
            CREATE INDEX ix_file_metadata_key_number ON file_metadata(key, number_value);
            CREATE INDEX ix_file_metadata_file ON file_metadata(file_id);

            -- ---------------------------------------------------------------
            -- User library: pinned results, saved searches, history.
            -- ---------------------------------------------------------------
            CREATE TABLE saved_results (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                source_id   TEXT    NOT NULL,
                location    TEXT    NOT NULL COLLATE NOCASE,
                title       TEXT    NOT NULL,
                subtitle    TEXT    NULL,
                kind        INTEGER NOT NULL,
                saved_utc   INTEGER NOT NULL
            );
            CREATE UNIQUE INDEX ux_saved_results_location ON saved_results(location);

            CREATE TABLE saved_searches (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                name          TEXT    NOT NULL,
                query_text    TEXT    NOT NULL,
                mode          INTEGER NOT NULL,
                sort          INTEGER NOT NULL DEFAULT 0,
                saved_utc     INTEGER NOT NULL,
                last_run_utc  INTEGER NULL
            );
            CREATE UNIQUE INDEX ux_saved_searches_name ON saved_searches(name COLLATE NOCASE);

            CREATE TABLE search_history (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                query_text    TEXT    NOT NULL COLLATE NOCASE,
                mode          INTEGER NOT NULL,
                last_run_utc  INTEGER NOT NULL,
                run_count     INTEGER NOT NULL DEFAULT 1,
                result_count  INTEGER NOT NULL DEFAULT 0
            );
            CREATE UNIQUE INDEX ux_history_query ON search_history(query_text, mode);
            CREATE INDEX ix_history_recent ON search_history(last_run_utc DESC);

            -- ---------------------------------------------------------------
            -- Real application events shown on the Activity screen.
            -- ---------------------------------------------------------------
            CREATE TABLE activity (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                timestamp_utc INTEGER NOT NULL,
                category      INTEGER NOT NULL,
                severity      INTEGER NOT NULL,
                message       TEXT    NOT NULL,
                detail        TEXT    NULL
            );
            CREATE INDEX ix_activity_time ON activity(timestamp_utc DESC);

            -- ---------------------------------------------------------------
            -- Cached remote provider responses. Never holds credentials.
            -- ---------------------------------------------------------------
            CREATE TABLE provider_cache (
                cache_key    TEXT    PRIMARY KEY,
                source_id    TEXT    NOT NULL,
                payload      TEXT    NOT NULL,
                created_utc  INTEGER NOT NULL,
                expires_utc  INTEGER NOT NULL
            );
            CREATE INDEX ix_cache_expiry ON provider_cache(expires_utc);
            CREATE INDEX ix_cache_source ON provider_cache(source_id);

            -- ---------------------------------------------------------------
            -- Access counters that power the Discover workspace. Local only.
            -- ---------------------------------------------------------------
            CREATE TABLE result_usage (
                location      TEXT    PRIMARY KEY COLLATE NOCASE,
                open_count    INTEGER NOT NULL DEFAULT 0,
                last_open_utc INTEGER NOT NULL
            );
            CREATE INDEX ix_usage_recent ON result_usage(last_open_utc DESC);
            """;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateToV2(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS file_metadata (
                file_id       INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                key           TEXT    NOT NULL COLLATE NOCASE,
                text_value    TEXT    NULL COLLATE NOCASE,
                number_value  REAL    NULL
            );
            CREATE INDEX IF NOT EXISTS ix_file_metadata_key_text ON file_metadata(key, text_value);
            CREATE INDEX IF NOT EXISTS ix_file_metadata_key_number ON file_metadata(key, number_value);
            CREATE INDEX IF NOT EXISTS ix_file_metadata_file ON file_metadata(file_id);
            """;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateToV3(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS resource_collections (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                name            TEXT    NOT NULL COLLATE NOCASE,
                description     TEXT    NOT NULL DEFAULT '',
                created_utc     INTEGER NOT NULL,
                updated_utc     INTEGER NOT NULL,
                sort_order      INTEGER NOT NULL DEFAULT 0,
                is_pinned       INTEGER NOT NULL DEFAULT 0,
                icon_key        TEXT    NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_resource_collections_name
                ON resource_collections(name COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS ix_resource_collections_order
                ON resource_collections(is_pinned DESC, sort_order ASC, name ASC);

            CREATE TABLE IF NOT EXISTS saved_resources (
                id                    INTEGER PRIMARY KEY AUTOINCREMENT,
                title                 TEXT    NOT NULL,
                url                   TEXT    NOT NULL,
                normalized_url        TEXT    NOT NULL COLLATE NOCASE,
                domain                TEXT    NOT NULL DEFAULT '',
                description           TEXT    NOT NULL DEFAULT '',
                resource_type         INTEGER NOT NULL DEFAULT 0,
                format                INTEGER NOT NULL DEFAULT 0,
                access                INTEGER NOT NULL DEFAULT 0,
                original_source       TEXT    NULL,
                original_provider_id  TEXT    NULL,
                original_result_id    TEXT    NULL,
                created_utc           INTEGER NOT NULL,
                updated_utc           INTEGER NOT NULL,
                last_opened_utc       INTEGER NULL,
                is_favorite           INTEGER NOT NULL DEFAULT 0,
                custom_icon           TEXT    NULL,
                thumbnail_ref         TEXT    NULL
            );
            CREATE INDEX IF NOT EXISTS ix_saved_resources_normalized
                ON saved_resources(normalized_url);
            CREATE INDEX IF NOT EXISTS ix_saved_resources_domain
                ON saved_resources(domain);
            CREATE INDEX IF NOT EXISTS ix_saved_resources_type_format
                ON saved_resources(resource_type, format);
            CREATE INDEX IF NOT EXISTS ix_saved_resources_recent
                ON saved_resources(created_utc DESC);

            CREATE TABLE IF NOT EXISTS resource_collection_items (
                collection_id   INTEGER NOT NULL REFERENCES resource_collections(id) ON DELETE CASCADE,
                resource_id     INTEGER NOT NULL REFERENCES saved_resources(id) ON DELETE CASCADE,
                sort_order      INTEGER NOT NULL DEFAULT 0,
                created_utc     INTEGER NOT NULL,
                PRIMARY KEY(collection_id, resource_id)
            );
            CREATE INDEX IF NOT EXISTS ix_resource_items_resource
                ON resource_collection_items(resource_id);
            CREATE INDEX IF NOT EXISTS ix_resource_items_order
                ON resource_collection_items(collection_id, sort_order);

            CREATE TABLE IF NOT EXISTS resource_tags (
                resource_id INTEGER NOT NULL REFERENCES saved_resources(id) ON DELETE CASCADE,
                tag         TEXT    NOT NULL COLLATE NOCASE,
                PRIMARY KEY(resource_id, tag)
            );
            CREATE INDEX IF NOT EXISTS ix_resource_tags_tag ON resource_tags(tag);

            CREATE TABLE IF NOT EXISTS resource_metadata (
                resource_id INTEGER NOT NULL REFERENCES saved_resources(id) ON DELETE CASCADE,
                key         TEXT    NOT NULL COLLATE NOCASE,
                value       TEXT    NOT NULL,
                PRIMARY KEY(resource_id, key)
            );
            CREATE INDEX IF NOT EXISTS ix_resource_metadata_key
                ON resource_metadata(key);
            """;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateToV4(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE files ADD COLUMN file_identity TEXT NULL;
            ALTER TABLE files ADD COLUMN volume_serial TEXT NULL;
            CREATE INDEX IF NOT EXISTS ix_files_identity ON files(volume_serial, file_identity);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateToV5(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS change_journal_state (
                volume_serial       TEXT PRIMARY KEY COLLATE NOCASE,
                volume_root         TEXT NOT NULL,
                file_system         TEXT NOT NULL,
                journal_id          TEXT NOT NULL,
                last_processed_usn  INTEGER NOT NULL,
                updated_utc         INTEGER NOT NULL,
                status              TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_change_journal_updated
                ON change_journal_state(updated_utc DESC);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateToV6(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS ocr_results (
                file_id             INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
                source_path         TEXT    NOT NULL COLLATE NOCASE,
                source_fingerprint  TEXT    NOT NULL,
                status              INTEGER NOT NULL,
                engine              TEXT    NOT NULL,
                language            TEXT    NOT NULL,
                page_count          INTEGER NOT NULL DEFAULT 1,
                mean_confidence     REAL    NULL,
                processed_utc       INTEGER NOT NULL,
                error_message       TEXT    NULL
            );
            CREATE INDEX IF NOT EXISTS ix_ocr_source
                ON ocr_results(source_path);
            CREATE INDEX IF NOT EXISTS ix_ocr_status
                ON ocr_results(status, processed_utc DESC);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateToV7(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS intelligence_embeddings (
                id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                module              TEXT    NOT NULL COLLATE NOCASE,
                source_kind         TEXT    NOT NULL COLLATE NOCASE,
                source_id           TEXT    NOT NULL COLLATE NOCASE,
                file_id             INTEGER NULL REFERENCES files(id) ON DELETE CASCADE,
                path                TEXT    NOT NULL COLLATE NOCASE,
                title               TEXT    NOT NULL,
                result_kind         INTEGER NOT NULL,
                extension           TEXT    NOT NULL COLLATE NOCASE DEFAULT '',
                project_id          INTEGER NULL,
                project_name        TEXT    NULL COLLATE NOCASE,
                modified_utc        INTEGER NULL,
                size_bytes          INTEGER NULL,
                content_type        TEXT    NOT NULL,
                chunk_id            INTEGER NOT NULL,
                chunk_text          TEXT    NULL,
                start_line          INTEGER NULL,
                end_line            INTEGER NULL,
                page_number         INTEGER NULL,
                timestamp_start_ms  INTEGER NULL,
                timestamp_end_ms    INTEGER NULL,
                model_id            TEXT    NOT NULL COLLATE NOCASE,
                model_version       TEXT    NOT NULL,
                dimension           INTEGER NOT NULL,
                embedding           BLOB    NOT NULL,
                source_fingerprint  TEXT    NOT NULL,
                extraction_version  TEXT    NOT NULL,
                created_utc         INTEGER NOT NULL,
                updated_utc         INTEGER NOT NULL,
                UNIQUE(module, source_kind, source_id, chunk_id, model_id, model_version)
            );
            CREATE INDEX IF NOT EXISTS ix_int_embeddings_module_model
                ON intelligence_embeddings(module, model_id, model_version, dimension);
            CREATE INDEX IF NOT EXISTS ix_int_embeddings_file
                ON intelligence_embeddings(file_id);
            CREATE INDEX IF NOT EXISTS ix_int_embeddings_path
                ON intelligence_embeddings(path);
            CREATE INDEX IF NOT EXISTS ix_int_embeddings_fingerprint
                ON intelligence_embeddings(module, source_kind, source_id, model_id, model_version, source_fingerprint);
            CREATE INDEX IF NOT EXISTS ix_int_embeddings_filters
                ON intelligence_embeddings(result_kind, extension, project_name, modified_utc);

            CREATE TABLE IF NOT EXISTS intelligence_transcripts (
                id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                source_path         TEXT    NOT NULL COLLATE NOCASE,
                source_fingerprint  TEXT    NOT NULL,
                segment_id          INTEGER NOT NULL,
                start_ms            INTEGER NOT NULL,
                end_ms              INTEGER NOT NULL,
                text                TEXT    NOT NULL,
                language            TEXT    NULL,
                model_id            TEXT    NOT NULL,
                model_version       TEXT    NOT NULL,
                created_utc         INTEGER NOT NULL,
                updated_utc         INTEGER NOT NULL,
                UNIQUE(source_path, segment_id, model_id, model_version)
            );
            CREATE INDEX IF NOT EXISTS ix_int_transcripts_source
                ON intelligence_transcripts(source_path);
            CREATE INDEX IF NOT EXISTS ix_int_transcripts_fingerprint
                ON intelligence_transcripts(source_path, source_fingerprint, model_id, model_version);
            CREATE VIRTUAL TABLE IF NOT EXISTS intelligence_transcripts_fts USING fts5(
                text,
                source_path,
                tokenize = 'unicode61 remove_diacritics 2'
            );

            CREATE TABLE IF NOT EXISTS intelligence_jobs (
                id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                job_type            TEXT    NOT NULL COLLATE NOCASE,
                source_path         TEXT    NOT NULL COLLATE NOCASE,
                source_fingerprint  TEXT    NOT NULL,
                status              TEXT    NOT NULL COLLATE NOCASE,
                attempts            INTEGER NOT NULL DEFAULT 0,
                priority            INTEGER NOT NULL DEFAULT 0,
                created_utc         INTEGER NOT NULL,
                updated_utc         INTEGER NOT NULL,
                error_message       TEXT    NULL
            );
            CREATE INDEX IF NOT EXISTS ix_int_jobs_status
                ON intelligence_jobs(status, priority DESC, updated_utc ASC);
            CREATE INDEX IF NOT EXISTS ix_int_jobs_source
                ON intelligence_jobs(source_path);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// v8 adds a trigram index over file names and paths.
    ///
    /// The main full-text index tokenises on word boundaries, so it can answer "swing" but
    /// not "wing" inside "WebSwing". That fragment case used to fall back to
    /// <c>LIKE '%wing%'</c>, which SQLite can only answer by reading every row: around a
    /// tenth of a second on a quarter-million-file index, on the exact queries people type
    /// most. A trigram FTS5 index makes the same query a seek.
    ///
    /// It is kept current by triggers rather than by the write path, so no future code
    /// path can forget to update it and leave the two views of the index disagreeing.
    /// </summary>
    private static async Task MigrateToV8(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE VIRTUAL TABLE files_trigram USING fts5(
                name_norm,
                stem_norm,
                path,
                tokenize = 'trigram'
            );

            CREATE TRIGGER files_trigram_after_insert AFTER INSERT ON files BEGIN
                INSERT INTO files_trigram(rowid, name_norm, stem_norm, path)
                VALUES (new.id, new.name_norm, new.stem_norm, new.path);
            END;

            CREATE TRIGGER files_trigram_after_delete AFTER DELETE ON files BEGIN
                DELETE FROM files_trigram WHERE rowid = old.id;
            END;

            -- Restricted to the indexed columns, and guarded on a real change. A scan
            -- that finds a file unchanged still stamps indexed_utc on it, and rebuilding
            -- the trigram rows for every such touch would make re-scans far slower than
            -- they need to be.
            CREATE TRIGGER files_trigram_after_update
            AFTER UPDATE OF name_norm, stem_norm, path ON files
            WHEN old.name_norm IS NOT new.name_norm
              OR old.stem_norm IS NOT new.stem_norm
              OR old.path IS NOT new.path
            BEGIN
                DELETE FROM files_trigram WHERE rowid = old.id;
                INSERT INTO files_trigram(rowid, name_norm, stem_norm, path)
                VALUES (new.id, new.name_norm, new.stem_norm, new.path);
            END;

            -- Backfill whatever the user has already indexed, so the upgrade does not
            -- silently degrade fragment search until the next full scan.
            INSERT INTO files_trigram(rowid, name_norm, stem_norm, path)
            SELECT id, name_norm, stem_norm, path FROM files;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Raised for storage problems that callers are expected to handle explicitly.</summary>
public sealed class NexusStorageException : Exception
{
    /// <summary>Creates the exception with a message.</summary>
    public NexusStorageException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner cause.</summary>
    public NexusStorageException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>Creates the exception with no message.</summary>
    public NexusStorageException()
    {
    }
}
