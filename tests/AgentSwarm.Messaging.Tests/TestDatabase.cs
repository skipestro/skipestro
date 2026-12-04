using AgentSwarm.Messaging.Sqlite;

namespace AgentSwarm.Messaging.Tests;

/// <summary>A migrated SQLite file in a temporary folder, deleted on dispose.</summary>
internal sealed class TestDatabase : IAsyncDisposable
{
    private readonly string _directory;

    private TestDatabase(string directory, SqliteDatabase database)
    {
        _directory = directory;
        Database = database;
    }

    public SqliteDatabase Database { get; }

    public static async Task<TestDatabase> CreateAsync(params Migration[] extra)
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentswarm-tests", Guid.NewGuid().ToString("N"));
        var database = new SqliteDatabase(Path.Combine(directory, "test.db"));
        await SchemaMigrator.MigrateAsync(database, [MessagingSchema.Migration, .. extra]);
        return new TestDatabase(directory, database);
    }

    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp file does not fail a test.
        }

        return ValueTask.CompletedTask;
    }
}
