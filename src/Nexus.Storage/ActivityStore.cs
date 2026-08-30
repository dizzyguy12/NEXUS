namespace Nexus.Storage;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Nexus.Core.Activity;

/// <summary>
/// Durable activity log. Writes are queued and flushed on a background drain so that
/// recording an event never blocks the operation that produced it, and a storage failure
/// degrades to "the event was not persisted" rather than breaking the feature.
/// </summary>
public sealed class SqliteActivityLog : IActivityLog, IAsyncDisposable
{
    private const int RetentionLimit = 2_000;

    private readonly NexusDatabase _database;
    private readonly ILogger<SqliteActivityLog> _logger;
    private readonly ConcurrentQueue<ActivityEvent> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _drain;

    /// <summary>Creates the log and starts its background drain.</summary>
    public SqliteActivityLog(NexusDatabase database, ILogger<SqliteActivityLog> logger)
    {
        _database = database;
        _logger = logger;
        _drain = Task.Run(DrainLoopAsync);
    }

    /// <inheritdoc />
    public event EventHandler<ActivityEvent>? EventRecorded;

    /// <inheritdoc />
    public void Record(ActivityCategory category, ActivitySeverity severity, string message, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var entry = new ActivityEvent
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Category = category,
            Severity = severity,
            Message = message,
            Detail = detail,
        };

        _pending.Enqueue(entry);
        _signal.Release();
        EventRecorded?.Invoke(this, entry);
    }

    private async Task DrainLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(_shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // Coalesce whatever else arrived while we were waiting into one transaction.
            var batch = new List<ActivityEvent>();
            while (_pending.TryDequeue(out var item))
            {
                batch.Add(item);
                _signal.Wait(0);
            }

            if (batch.Count > 0)
            {
                await FlushAsync(batch, CancellationToken.None);
            }
        }

        var remaining = new List<ActivityEvent>();
        while (_pending.TryDequeue(out var item))
        {
            remaining.Add(item);
        }

        if (remaining.Count > 0)
        {
            await FlushAsync(remaining, CancellationToken.None);
        }
    }

    private async Task FlushAsync(IReadOnlyList<ActivityEvent> batch, CancellationToken cancellationToken)
    {
        if (!_database.IsInitialized)
        {
            return;
        }

        try
        {
            await _database.WriteGate.WaitAsync(cancellationToken);
            try
            {
                await using var connection = await _database.OpenConnectionAsync(cancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction as Microsoft.Data.Sqlite.SqliteTransaction;
                    command.CommandText = """
                        INSERT INTO activity (timestamp_utc, category, severity, message, detail)
                        VALUES ($ts, $cat, $sev, $msg, $detail);
                        """;
                    var pTs = command.Parameters.Add("$ts", Microsoft.Data.Sqlite.SqliteType.Integer);
                    var pCat = command.Parameters.Add("$cat", Microsoft.Data.Sqlite.SqliteType.Integer);
                    var pSev = command.Parameters.Add("$sev", Microsoft.Data.Sqlite.SqliteType.Integer);
                    var pMsg = command.Parameters.Add("$msg", Microsoft.Data.Sqlite.SqliteType.Text);
                    var pDetail = command.Parameters.Add("$detail", Microsoft.Data.Sqlite.SqliteType.Text);

                    foreach (var entry in batch)
                    {
                        pTs.Value = entry.TimestampUtc.ToUnixTimeMilliseconds();
                        pCat.Value = (int)entry.Category;
                        pSev.Value = (int)entry.Severity;
                        pMsg.Value = entry.Message;
                        pDetail.Value = (object?)entry.Detail ?? DBNull.Value;
                        await command.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                await using (var trim = connection.CreateCommand())
                {
                    trim.Transaction = transaction as Microsoft.Data.Sqlite.SqliteTransaction;
                    trim.CommandText = """
                        DELETE FROM activity WHERE id NOT IN (
                            SELECT id FROM activity ORDER BY timestamp_utc DESC LIMIT $limit
                        );
                        """;
                    trim.Parameters.AddWithValue("$limit", RetentionLimit);
                    await trim.ExecuteNonQueryAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
            }
            finally
            {
                _database.WriteGate.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist {Count} activity events.", batch.Count);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ActivityEvent>> GetRecentAsync(int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, timestamp_utc, category, severity, message, detail
            FROM activity ORDER BY timestamp_utc DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);

        var results = new List<ActivityEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new ActivityEvent
            {
                Id = reader.GetInt64(0),
                TimestampUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                Category = (ActivityCategory)reader.GetInt64(2),
                Severity = (ActivitySeverity)reader.GetInt64(3),
                Message = reader.GetString(4),
                Detail = reader.IsDBNull(5) ? null : reader.GetString(5),
            });
        }

        return results;
    }

    /// <inheritdoc />
    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await NexusDatabase.ExecuteAsync(connection, "DELETE FROM activity;", cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <summary>Stops the drain and flushes anything still queued.</summary>
    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        _signal.Release();

        try
        {
            await _drain.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _logger.LogDebug("Activity drain did not stop within the shutdown budget.");
        }

        _shutdown.Dispose();
        _signal.Dispose();
    }
}
