namespace Nexus.Tests.Integration;

using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Storage;

/// <summary>
/// An isolated database in a temporary directory. Every integration test gets its own
/// file so tests never share state and a failure cannot poison the next run.
/// </summary>
public sealed class TempDatabase : IAsyncDisposable
{
    private readonly string _directory;

    private TempDatabase(string directory, NexusDatabase database, SqliteIndexStore store)
    {
        _directory = directory;
        Database = database;
        Store = store;
    }

    /// <summary>The underlying database.</summary>
    public NexusDatabase Database { get; }

    /// <summary>An initialized index store over <see cref="Database"/>.</summary>
    public SqliteIndexStore Store { get; }

    /// <summary>Directory containing the database file.</summary>
    public string Directory => _directory;

    /// <summary>Creates and initializes a fresh database.</summary>
    public static async Task<TempDatabase> CreateAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nexus-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);

        var database = new NexusDatabase(NullLogger<NexusDatabase>.Instance, Path.Combine(directory, "index.db"));
        var store = new SqliteIndexStore(database, NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        return new TempDatabase(directory, database, store);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Database.Dispose();
        try
        {
            System.IO.Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Windows can still hold the file briefly after the pool is cleared; a leftover
            // temp directory is harmless and the OS reclaims it.
        }

        return ValueTask.CompletedTask;
    }
}
