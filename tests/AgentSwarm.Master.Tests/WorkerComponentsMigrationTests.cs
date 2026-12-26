using AgentSwarm.Contracts;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Messaging.Tests;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

public sealed class WorkerComponentsMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Agents_of_a_worker_that_is_off_become_components()
    {
        await using var db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations.Where(m => m.Version < 37)]);
        await using (var connection = await db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO workers (id, protocol_version, repositories, agents, registered_at)
                VALUES ('w1', 3, '["app"]', '[{"Name":"claude","SignIn":"API key","Problem":null,"Ready":true},{"Name":"qwen","SignIn":null,"Problem":"no model","Ready":false}]', '2026-12-05T10:00:00Z'),
                       ('w2', 3, '["app"]', '[]', '2026-12-05T10:00:00Z');
                """);
        }

        await SchemaMigrator.MigrateAsync(db.Database, [MessagingSchema.Migration, .. MasterSchema.Migrations], Ct);

        var workers = await new WorkerRegistry(db.Database, Options.Create(new MasterOptions()), TimeProvider.System).ListAsync(Ct);
        Assert.Equal([WorkerComponent.Agent("claude", "API key"), WorkerComponent.Agent("qwen", problem: "no model")], workers[0].Components);
        Assert.Empty(workers[1].Components);
    }
}
