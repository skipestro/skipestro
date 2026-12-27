using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Messaging.Tests;
using Dapper;

namespace AgentSwarm.Master.Tests;

public sealed class IssueRepositoryMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Issue_of_a_task_from_before_is_in_the_repository_the_task_was_on()
    {
        await using var db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations.Where(m => m.Version < 42)]);
        await using (var connection = await db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO tasks (id, repository, title, description, status, issue_number, created_at, updated_at)
                VALUES ('t1', 'api', 'One', '', 'Done', 7, '', ''), ('t2', 'api', 'Two', '', 'Done', NULL, '', '');
                """);
        }

        await SchemaMigrator.MigrateAsync(db.Database, [MessagingSchema.Migration, .. MasterSchema.Migrations], Ct);

        await using var migrated = await db.Database.OpenAsync(Ct);
        Assert.Equal(["api", null], await migrated.QueryAsync<string?>("SELECT issue_repository FROM tasks ORDER BY id"));
    }
}
