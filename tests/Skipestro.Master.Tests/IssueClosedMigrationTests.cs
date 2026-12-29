using Dapper;
using Skipestro.Messaging;
using Skipestro.Messaging.Sqlite;
using Skipestro.Messaging.Tests;

namespace Skipestro.Master.Tests;

public sealed class IssueClosedMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Issues_closed_before_are_not_closed_again()
    {
        await using var db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations.Where(m => m.Version < 51)]);
        await using (var connection = await db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO tasks (id, repository, title, description, status, issue_reported, created_at, updated_at)
                VALUES ('t1', 'shop', 'One', '', 'Done', 'done', '', ''), ('t2', 'shop', 'Two', '', 'Done', 'review', '', ''),
                       ('t3', 'shop', 'Three', '', 'Queued', NULL, '', '');
                """);
        }

        await SchemaMigrator.MigrateAsync(db.Database, [MessagingSchema.Migration, .. MasterSchema.Migrations], Ct);

        await using var migrated = await db.Database.OpenAsync(Ct);
        Assert.Equal([1, 0, 0], await migrated.QueryAsync<long>("SELECT issue_closed FROM tasks ORDER BY id"));
    }
}
