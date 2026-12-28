using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Messaging.Tests;
using Dapper;

namespace AgentSwarm.Master.Tests;

public sealed class TaskSessionsMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Task_with_a_worker_gets_a_session_of_its_assignment_and_keeps_its_runs()
    {
        await using var db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations.Where(m => m.Version < 45)]);
        await using (var connection = await db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO workers (id, protocol_version, repositories, registered_at) VALUES ('w1', 1, '[]', '');
                INSERT INTO tasks (id, repository, title, description, status, worker_id, session_id, stop_pending, assignment, created_at, updated_at)
                VALUES ('done', 'app', '', '', 'Done', 'w1', 's-1', 0, 2, '', '2026-12-02'), ('queued', 'app', '', '', 'Queued', NULL, NULL, 0, 1, '', ''),
                       ('stopping', 'app', '', '', 'Stopped', 'w1', 's-2', 1, 1, '', '2026-12-03');
                INSERT INTO task_events (task_id, message_id, kind, occurred_at) VALUES ('stopping', 'a', 'Assigned', '2026-12-01');
                INSERT INTO task_runs (task_id, number, outcome, changes, finished_at) VALUES ('done', 1, 'Succeeded', '[]', '');
                """);
        }

        await SchemaMigrator.MigrateAsync(db.Database, [MessagingSchema.Migration, .. MasterSchema.Migrations], Ct);

        await using var migrated = await db.Database.OpenAsync(Ct);
        Assert.Equal(
            [("done", 2L, "w1", "s-1", 0L, "2026-12-02", "2026-12-02", "Done"), ("stopping", 1L, "w1", "s-2", 1L, "2026-12-01", null, null)],
            await migrated.QueryAsync<(string, long, string, string, long, string, string?, string?)>(
                "SELECT task_id, number, worker_id, agent_session_id, stop_pending, started_at, ended_at, end_reason FROM task_sessions ORDER BY task_id"));
        Assert.Equal([("done", null)], await migrated.QueryAsync<(string, long?)>("SELECT task_id, session FROM session_runs"));
    }
}
