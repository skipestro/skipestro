using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Messaging.Tests;
using Dapper;

namespace AgentSwarm.Master.Tests;

public sealed class MessageUsageMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Usage_rows_survive_the_migration_that_frees_them_from_their_task()
    {
        await using var db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations.Where(m => m.Version < 24)]);
        await using (var connection = await db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO tasks (id, repository, title, description, status, created_at, updated_at)
                VALUES ('t1', 'app', 'Fix', '', 'Done', '2026-12-05T10:00:00Z', '2026-12-05T10:00:00Z');
                INSERT INTO message_usage (task_id, message_id, at, worker_id, model, input_tokens, cache_creation_tokens,
                                           cache_read_tokens, output_tokens, cost_micro_usd)
                VALUES ('t1', 'm1', '2026-12-05T10:00:00Z', NULL, 'claude-haiku-5-5', 1, 2, 3, 4, 5);
                """);
        }

        await SchemaMigrator.MigrateAsync(db.Database, [MessagingSchema.Migration, .. MasterSchema.Migrations], Ct);

        await using var migrated = await db.Database.OpenAsync(Ct);
        Assert.Equal(1, await migrated.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM message_usage WHERE task_id = 't1' AND output_tokens = 4"));

        // The task can go while its usage stays.
        await migrated.ExecuteAsync("DELETE FROM tasks WHERE id = 't1'");
        Assert.Equal(1, await migrated.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM message_usage"));
    }
}
