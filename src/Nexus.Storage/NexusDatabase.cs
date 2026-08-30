namespace Nexus.Storage;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

/// <summary>
/// Owns the physical database: connection configuration, pragmas, migration and repair.
/// Connections are short-lived and drawn from the ADO.NET pool rather than shared, which
/// keeps concurrent readers off the indexer's write connection.
/// </summary>
public sealed class NexusDatabase : IDisposable
{
    private readonly ILogger<NexusDatabase> _logger;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _initialized;
    private bool _disposed;

    /// <summary>Creates a database over an explicit file path.</summary>
    public NexusDatabase(ILogger<NexusDatabase> logger, string databasePath)
    {
        _logger = logger;
        DatabasePath = databasePath;
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            ForeignKeys = true,
        }.ToString();
    }

    /// <summary>Absolute path of the database file.</summary>
    public string DatabasePath { get; }

    /// <summary>Connection string used for every connection.</summary>
    public string ConnectionString { get; }

    /// <summary>
    /// Serializes write transactions. SQLite permits one writer; taking this gate in
    /// process turns lock contention into an orderly queue instead of BUSY retries.
    /// </summary>
    public SemaphoreSlim WriteGate => _writeGate;

    /// <summary>Opens and configures a connection. The caller disposes it.</summary>
    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(ConnectionString);
        try
        {
            connection.Open();
            ApplyConnectionPragmas(connection);
            return connection;
        }
        catch
        {
            // A damaged file fails at the first pragma. Releasing the handle here is what
            // makes the file movable afterwards, so recovery can quarantine and rebuild.
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Opens and configures a connection asynchronously.</summary>
    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection(ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            ApplyConnectionPragmas(connection);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Creates the file if needed, applies durable pragmas, runs migrations and verifies
    /// integrity. Returns the schema version now in effect.
    /// </summary>
    public async Task<int> InitializeAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);

        // Durable, once-per-database settings.
        await ExecuteAsync(connection, "PRAGMA journal_mode=WAL;", cancellationToken);
        await ExecuteAsync(connection, "PRAGMA auto_vacuum=INCREMENTAL;", cancellationToken);

        var version = await DatabaseMigrator.MigrateAsync(connection, _logger, cancellationToken);
        _initialized = true;
        _logger.LogInformation("Index database ready at {Path} (schema v{Version}).", DatabasePath, version);
        return version;
    }

    /// <summary>True once <see cref="InitializeAsync"/> has completed.</summary>
    public bool IsInitialized => _initialized;

    /// <summary>
    /// Runs SQLite's integrity check. Returns null when healthy, otherwise the first
    /// reported problem.
    /// </summary>
    public async Task<string?> CheckIntegrityAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        var result = await command.ExecuteScalarAsync(cancellationToken) as string;
        return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase) ? null : result ?? "unknown";
    }

    /// <summary>Reclaims space and rebuilds the FTS index. Safe to run while the app is open.</summary>
    public async Task OptimizeAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteAsync(connection, "INSERT INTO files_fts(files_fts) VALUES('optimize');", cancellationToken);
            await ExecuteAsync(connection, "PRAGMA incremental_vacuum;", cancellationToken);
            await ExecuteAsync(connection, "PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken);
            await ExecuteAsync(connection, "ANALYZE;", cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Total size on disk of the database and its journals, in bytes.</summary>
    public long GetFileSizeBytes()
    {
        long total = 0;
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            try
            {
                var info = new FileInfo(DatabasePath + suffix);
                if (info.Exists)
                {
                    total += info.Length;
                }
            }
            catch (IOException)
            {
                // Size is informational; a locked journal must not break the Index screen.
            }
        }

        return total;
    }

    /// <summary>
    /// Drops every indexed row while preserving user configuration: locations, saved
    /// items, history and activity survive a rebuild.
    /// </summary>
    public async Task ClearIndexAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await ExecuteAsync(connection, "DELETE FROM files_fts;", cancellationToken, transaction);
            await ExecuteAsync(connection, "DELETE FROM file_metadata;", cancellationToken, transaction);
            await ExecuteAsync(connection, "DELETE FROM files;", cancellationToken, transaction);
            await ExecuteAsync(connection, "DELETE FROM projects;", cancellationToken, transaction);
            await ExecuteAsync(connection, "UPDATE locations SET last_scan_utc = NULL;", cancellationToken, transaction);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }

        await OptimizeAsync(cancellationToken);
    }

    /// <summary>
    /// Moves a database that failed integrity checking aside so a fresh one can be built,
    /// and returns the path the damaged file was moved to.
    /// </summary>
    public string QuarantineDamagedFile()
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var target = $"{DatabasePath}.damaged-{stamp}";
        try
        {
            SqliteConnection.ClearAllPools();
            File.Move(DatabasePath, target);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                if (File.Exists(DatabasePath + suffix))
                {
                    File.Move(DatabasePath + suffix, target + suffix);
                }
            }

            _logger.LogWarning("Damaged index database quarantined at {Target}.", target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not quarantine the damaged index database.");
        }

        return target;
    }

    private static void ApplyConnectionPragmas(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        // NORMAL is the correct durability level under WAL: it survives application
        // crashes, and the index is rebuildable if the machine loses power mid-write.
        command.CommandText = """
            PRAGMA synchronous=NORMAL;
            PRAGMA temp_store=MEMORY;
            PRAGMA cache_size=-32000;
            PRAGMA busy_timeout=10000;
            PRAGMA foreign_keys=ON;
            """;
        command.ExecuteNonQuery();
    }

    internal static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken,
        System.Data.Common.DbTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (transaction is not null)
        {
            command.Transaction = transaction as SqliteTransaction;
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writeGate.Dispose();
        SqliteConnection.ClearAllPools();
    }
}
