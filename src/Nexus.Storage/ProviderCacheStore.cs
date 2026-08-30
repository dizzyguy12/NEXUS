namespace Nexus.Storage;

using Microsoft.Extensions.Logging;

/// <summary>
/// Short-lived cache of remote provider responses. It exists to avoid burning API quota
/// on repeated identical queries, not to build a durable copy of the internet: entries
/// expire, are clearable from the Privacy screen, and never contain credentials.
/// </summary>
public interface IProviderCache
{
    /// <summary>Returns a cached payload when one exists and has not expired.</summary>
    Task<string?> GetAsync(string sourceId, string cacheKey, CancellationToken cancellationToken = default);

    /// <summary>Stores a payload with a lifetime.</summary>
    Task SetAsync(string sourceId, string cacheKey, string payload, TimeSpan lifetime, CancellationToken cancellationToken = default);

    /// <summary>Removes expired entries. Called opportunistically, not on a timer.</summary>
    Task PurgeExpiredAsync(CancellationToken cancellationToken = default);

    /// <summary>Removes every cached response, optionally for a single provider.</summary>
    Task ClearAsync(string? sourceId = null, CancellationToken cancellationToken = default);

    /// <summary>Number of entries currently held.</summary>
    Task<long> CountAsync(CancellationToken cancellationToken = default);
}

/// <summary>SQLite implementation of <see cref="IProviderCache"/>.</summary>
public sealed class SqliteProviderCache : IProviderCache
{
    private readonly NexusDatabase _database;
    private readonly ILogger<SqliteProviderCache> _logger;

    /// <summary>Creates a cache over the given database.</summary>
    public SqliteProviderCache(NexusDatabase database, ILogger<SqliteProviderCache> logger)
    {
        _database = database;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<string?> GetAsync(string sourceId, string cacheKey, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT payload FROM provider_cache WHERE cache_key = $key AND expires_utc > $now;";
            command.Parameters.AddWithValue("$key", Compose(sourceId, cacheKey));
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return await command.ExecuteScalarAsync(cancellationToken) as string;
        }
        catch (Exception ex)
        {
            // A cache miss and a cache failure are the same thing to the caller.
            _logger.LogDebug(ex, "Provider cache read failed for {Source}.", sourceId);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task SetAsync(
        string sourceId, string cacheKey, string payload, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        if (lifetime <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            await _database.WriteGate.WaitAsync(cancellationToken);
            try
            {
                await using var connection = await _database.OpenConnectionAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO provider_cache (cache_key, source_id, payload, created_utc, expires_utc)
                    VALUES ($key, $source, $payload, $created, $expires)
                    ON CONFLICT(cache_key) DO UPDATE SET
                        payload     = excluded.payload,
                        created_utc = excluded.created_utc,
                        expires_utc = excluded.expires_utc;
                    """;
                var now = DateTimeOffset.UtcNow;
                command.Parameters.AddWithValue("$key", Compose(sourceId, cacheKey));
                command.Parameters.AddWithValue("$source", sourceId);
                command.Parameters.AddWithValue("$payload", payload);
                command.Parameters.AddWithValue("$created", now.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("$expires", now.Add(lifetime).ToUnixTimeMilliseconds());
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            finally
            {
                _database.WriteGate.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Provider cache write failed for {Source}.", sourceId);
        }
    }

    /// <inheritdoc />
    public async Task PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM provider_cache WHERE expires_utc <= $now;";
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task ClearAsync(string? sourceId = null, CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            if (sourceId is null)
            {
                command.CommandText = "DELETE FROM provider_cache;";
            }
            else
            {
                command.CommandText = "DELETE FROM provider_cache WHERE source_id = $source;";
                command.Parameters.AddWithValue("$source", sourceId);
            }

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<long> CountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM provider_cache;";
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    private static string Compose(string sourceId, string cacheKey) => sourceId + "::" + cacheKey;
}

/// <summary>A cache that stores nothing, used when the user disables provider caching.</summary>
public sealed class NullProviderCache : IProviderCache
{
    /// <inheritdoc />
    public Task<string?> GetAsync(string sourceId, string cacheKey, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task SetAsync(string sourceId, string cacheKey, string payload, TimeSpan lifetime, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <inheritdoc />
    public Task PurgeExpiredAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task ClearAsync(string? sourceId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task<long> CountAsync(CancellationToken cancellationToken = default) => Task.FromResult(0L);
}
