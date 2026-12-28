using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Messaging.Tests;
using Dapper;

namespace AgentSwarm.Master.Tests;

public sealed class ReviewCursorMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reviews_read_so_far_stay_read_on_every_pull_request_of_the_task()
    {
        await using var db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations.Where(m => m.Version < 41)]);
        await using (var connection = await db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO tasks (id, repository, title, description, status, review_cursor, created_at, updated_at)
                VALUES ('t1', 'shop', 'One', '', 'InReview', 41, '', ''), ('t2', 'shop', 'Two', '', 'InReview', 0, '', '');
                INSERT INTO task_changes (task_id, repository, branch, commit_sha, updated_at)
                VALUES ('t1', 'api', 'b', 'c', ''), ('t1', 'shop', 'b', 'c', ''), ('t2', 'shop', 'b2', 'c', '');
                """);
        }

        await SchemaMigrator.MigrateAsync(db.Database, [MessagingSchema.Migration, .. MasterSchema.Migrations.Where(m => m.Version <= 41)], Ct);

        await using var migrated = await db.Database.OpenAsync(Ct);
        Assert.Equal([41, 41, 0], await migrated.QueryAsync<long>("SELECT review_cursor FROM task_changes ORDER BY task_id, repository"));
    }
}
