namespace Nexus.Storage;

using Microsoft.Data.Sqlite;
using Nexus.Core.Model;
using Nexus.Core.Query;

/// <summary>Persistence for the user's library: pinned results, saved searches and history.</summary>
public interface ILibraryStore
{
    /// <summary>Pinned results, most recently saved first.</summary>
    Task<IReadOnlyList<SavedResult>> GetSavedResultsAsync(CancellationToken cancellationToken = default);

    /// <summary>Pins a result. Re-pinning an existing location refreshes its captured metadata.</summary>
    Task SaveResultAsync(SavedResult result, CancellationToken cancellationToken = default);

    /// <summary>Unpins by location.</summary>
    Task RemoveSavedResultAsync(string location, CancellationToken cancellationToken = default);

    /// <summary>Every pinned location, for marking results in the list.</summary>
    Task<IReadOnlySet<string>> GetPinnedLocationsAsync(CancellationToken cancellationToken = default);

    /// <summary>Saved searches, most recently saved first.</summary>
    Task<IReadOnlyList<SavedSearch>> GetSavedSearchesAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a saved search by name.</summary>
    Task SaveSearchAsync(SavedSearch search, CancellationToken cancellationToken = default);

    /// <summary>Deletes a saved search.</summary>
    Task RemoveSavedSearchAsync(long id, CancellationToken cancellationToken = default);

    /// <summary>Records that a saved search was re-run.</summary>
    Task TouchSavedSearchAsync(long id, CancellationToken cancellationToken = default);

    /// <summary>Recent queries, most recent first.</summary>
    Task<IReadOnlyList<SearchHistoryEntry>> GetHistoryAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Records a query run, collapsing repeats of the same text and mode.</summary>
    Task RecordHistoryAsync(string queryText, SearchMode mode, int resultCount, int limit, CancellationToken cancellationToken = default);

    /// <summary>Deletes one history entry.</summary>
    Task RemoveHistoryAsync(long id, CancellationToken cancellationToken = default);

    /// <summary>Deletes all history.</summary>
    Task ClearHistoryAsync(CancellationToken cancellationToken = default);
}

/// <summary>SQLite implementation of <see cref="ILibraryStore"/>.</summary>
public sealed class SqliteLibraryStore : ILibraryStore
{
    private readonly NexusDatabase _database;

    /// <summary>Creates a store over the given database.</summary>
    public SqliteLibraryStore(NexusDatabase database) => _database = database;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SavedResult>> GetSavedResultsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, source_id, location, title, subtitle, kind, saved_utc
            FROM saved_results ORDER BY saved_utc DESC;
            """;

        var results = new List<SavedResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new SavedResult
            {
                Id = reader.GetInt64(0),
                SourceId = reader.GetString(1),
                Location = reader.GetString(2),
                Title = reader.GetString(3),
                Subtitle = reader.IsDBNull(4) ? null : reader.GetString(4),
                Kind = (ResultKind)reader.GetInt64(5),
                SavedUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
            });
        }

        return results;
    }

    /// <inheritdoc />
    public async Task SaveResultAsync(SavedResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO saved_results (source_id, location, title, subtitle, kind, saved_utc)
                VALUES ($source, $location, $title, $subtitle, $kind, $saved)
                ON CONFLICT(location) DO UPDATE SET
                    source_id = excluded.source_id,
                    title     = excluded.title,
                    subtitle  = excluded.subtitle,
                    kind      = excluded.kind,
                    saved_utc = excluded.saved_utc;
                """;
            command.Parameters.AddWithValue("$source", result.SourceId);
            command.Parameters.AddWithValue("$location", result.Location);
            command.Parameters.AddWithValue("$title", result.Title);
            command.Parameters.AddWithValue("$subtitle", (object?)result.Subtitle ?? DBNull.Value);
            command.Parameters.AddWithValue("$kind", (int)result.Kind);
            command.Parameters.AddWithValue("$saved", result.SavedUtc.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RemoveSavedResultAsync(string location, CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM saved_results WHERE location = $location;";
            command.Parameters.AddWithValue("$location", location);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetPinnedLocationsAsync(CancellationToken cancellationToken = default)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT location FROM saved_results;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            set.Add(reader.GetString(0));
        }

        return set;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SavedSearch>> GetSavedSearchesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, name, query_text, mode, sort, saved_utc, last_run_utc
            FROM saved_searches ORDER BY saved_utc DESC;
            """;

        var results = new List<SavedSearch>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new SavedSearch
            {
                Id = reader.GetInt64(0),
                Name = reader.GetString(1),
                QueryText = reader.GetString(2),
                Mode = (SearchMode)reader.GetInt64(3),
                Sort = (SearchSort)reader.GetInt64(4),
                SavedUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)),
                LastRunUtc = reader.IsDBNull(6) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
            });
        }

        return results;
    }

    /// <inheritdoc />
    public async Task SaveSearchAsync(SavedSearch search, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO saved_searches (name, query_text, mode, sort, saved_utc, last_run_utc)
                VALUES ($name, $query, $mode, $sort, $saved, $lastRun)
                ON CONFLICT(name) DO UPDATE SET
                    query_text = excluded.query_text,
                    mode       = excluded.mode,
                    sort       = excluded.sort,
                    saved_utc  = excluded.saved_utc
                RETURNING id;
                """;
            command.Parameters.AddWithValue("$name", search.Name);
            command.Parameters.AddWithValue("$query", search.QueryText);
            command.Parameters.AddWithValue("$mode", (int)search.Mode);
            command.Parameters.AddWithValue("$sort", (int)search.Sort);
            command.Parameters.AddWithValue("$saved", search.SavedUtc.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$lastRun",
                (object?)search.LastRunUtc?.ToUnixTimeMilliseconds() ?? DBNull.Value);
            search.Id = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RemoveSavedSearchAsync(long id, CancellationToken cancellationToken = default) =>
        await ExecuteWriteAsync("DELETE FROM saved_searches WHERE id = $id;", ("$id", id), cancellationToken);

    /// <inheritdoc />
    public async Task TouchSavedSearchAsync(long id, CancellationToken cancellationToken = default) =>
        await ExecuteWriteAsync(
            "UPDATE saved_searches SET last_run_utc = $now WHERE id = $id;",
            [("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$id", id)],
            cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SearchHistoryEntry>> GetHistoryAsync(int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, query_text, mode, last_run_utc, run_count, result_count
            FROM search_history ORDER BY last_run_utc DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);

        var results = new List<SearchHistoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new SearchHistoryEntry
            {
                Id = reader.GetInt64(0),
                QueryText = reader.GetString(1),
                Mode = (SearchMode)reader.GetInt64(2),
                LastRunUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
                RunCount = (int)reader.GetInt64(4),
                ResultCount = (int)reader.GetInt64(5),
            });
        }

        return results;
    }

    /// <inheritdoc />
    public async Task RecordHistoryAsync(
        string queryText, SearchMode mode, int resultCount, int limit, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queryText))
        {
            return;
        }

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO search_history (query_text, mode, last_run_utc, run_count, result_count)
                    VALUES ($query, $mode, $now, 1, $count)
                    ON CONFLICT(query_text, mode) DO UPDATE SET
                        last_run_utc = excluded.last_run_utc,
                        run_count    = run_count + 1,
                        result_count = excluded.result_count;
                    """;
                command.Parameters.AddWithValue("$query", queryText.Trim());
                command.Parameters.AddWithValue("$mode", (int)mode);
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("$count", resultCount);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            // Keep history bounded so it cannot grow without limit over years of use.
            await using (var trim = connection.CreateCommand())
            {
                trim.Transaction = transaction;
                trim.CommandText = """
                    DELETE FROM search_history WHERE id NOT IN (
                        SELECT id FROM search_history ORDER BY last_run_utc DESC LIMIT $limit
                    );
                    """;
                trim.Parameters.AddWithValue("$limit", Math.Max(1, limit));
                await trim.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RemoveHistoryAsync(long id, CancellationToken cancellationToken = default) =>
        await ExecuteWriteAsync("DELETE FROM search_history WHERE id = $id;", ("$id", id), cancellationToken);

    /// <inheritdoc />
    public async Task ClearHistoryAsync(CancellationToken cancellationToken = default) =>
        await ExecuteWriteAsync("DELETE FROM search_history;", [], cancellationToken);

    private Task ExecuteWriteAsync(string sql, (string Name, object Value) parameter, CancellationToken cancellationToken) =>
        ExecuteWriteAsync(sql, [parameter], cancellationToken);

    private async Task ExecuteWriteAsync(
        string sql, IReadOnlyList<(string Name, object Value)> parameters, CancellationToken cancellationToken)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }
}
