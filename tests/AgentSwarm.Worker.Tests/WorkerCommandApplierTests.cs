using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Tests;
using AgentSwarm.Worker.Execution;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentSwarm.Worker.Tests;

public sealed class WorkerCommandApplierTests
{
    private readonly WorkerCommandApplier _applier = new(TimeProvider.System, NullLogger<WorkerCommandApplier>.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Task_started_again_while_its_working_copy_is_released_starts_over()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var assign = new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main")], "Fix", "", ResumeSessionId: null);
        await ApplyAsync(db, MessageTypes.AssignTask, assign);
        await SetStatusAsync(db, LocalTaskStatus.Finished);

        await ApplyAsync(db, MessageTypes.ReleaseTask, new ReleaseTask("t1"));
        Assert.Equal(LocalTaskStatus.Releasing, await StatusAsync(db));

        await ApplyAsync(db, MessageTypes.AssignTask, assign with { Title = "Fix again" });
        Assert.Equal(LocalTaskStatus.Pending, await StatusAsync(db));
    }

    [Fact]
    public async Task Task_assigned_again_while_it_runs_keeps_going()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var assign = new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main")], "Fix", "", ResumeSessionId: null);
        await ApplyAsync(db, MessageTypes.AssignTask, assign);
        await SetStatusAsync(db, LocalTaskStatus.Running);

        await ApplyAsync(db, MessageTypes.AssignTask, assign);

        Assert.Equal(LocalTaskStatus.Running, await StatusAsync(db));
    }

    private async Task ApplyAsync<T>(TestDatabase db, string type, T payload)
    {
        await using var connection = await db.Database.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var envelope = new Envelope(Guid.NewGuid(), "master", "t1", 1, type, Protocol.Version, DateTimeOffset.UtcNow, ProtocolJson.ToElement(payload));
        await _applier.HandleAsync(envelope, transaction, Ct);
        await transaction.CommitAsync(Ct);
    }

    private static async Task SetStatusAsync(TestDatabase db, string status)
    {
        await using var connection = await db.Database.OpenAsync();
        await connection.ExecuteAsync("UPDATE local_tasks SET status = @status", new { status });
    }

    private static async Task<string> StatusAsync(TestDatabase db)
    {
        await using var connection = await db.Database.OpenAsync();
        return await connection.ExecuteScalarAsync<string>("SELECT status FROM local_tasks WHERE task_id = 't1'") ?? "";
    }
}
