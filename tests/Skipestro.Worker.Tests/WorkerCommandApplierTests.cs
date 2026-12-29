using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Messaging;
using Skipestro.Messaging.Tests;
using Skipestro.Worker.Execution;

namespace Skipestro.Worker.Tests;

public sealed class WorkerCommandApplierTests
{
    private readonly WorkerCommandApplier _applier = new(
        new Outbox("worker-1", TimeProvider.System),
        Options.Create(new WorkerOptions { Id = "worker-1" }),
        TimeProvider.System,
        NullLogger<WorkerCommandApplier>.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Task_started_again_while_its_working_copy_is_released_starts_over()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var assign = new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", "", ResumeSessionId: null);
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
        var assign = new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", "", ResumeSessionId: null);
        await ApplyAsync(db, MessageTypes.AssignTask, assign);
        await SetStatusAsync(db, LocalTaskStatus.Running);

        await ApplyAsync(db, MessageTypes.AssignTask, assign);

        Assert.Equal(LocalTaskStatus.Running, await StatusAsync(db));
    }

    [Fact]
    public async Task Running_task_that_is_stopped_is_left_to_the_executor_to_cancel()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await AssignAsync(db);
        await SetStatusAsync(db, LocalTaskStatus.Running);

        await ApplyAsync(db, MessageTypes.CancelTask, new CancelTask("t1"));

        Assert.Equal(LocalTaskStatus.Stopping, await StatusAsync(db));
        Assert.Empty(await OutboxAsync(db));
    }

    [Fact]
    public async Task Pending_task_that_is_stopped_never_starts_but_keeps_what_it_was_to_work_on_and_says_so()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await AssignAsync(db);
        await ApplyAsync(db, MessageTypes.ContinueTask, new ContinueTask("t1", "Address the review."));
        await SetStatusAsync(db, LocalTaskStatus.Finished);
        await ApplyAsync(db, MessageTypes.ContinueTask, new ContinueTask("t1", "Address the review."));
        Assert.Equal(LocalTaskStatus.Pending, await StatusAsync(db));

        await ApplyAsync(db, MessageTypes.CancelTask, new CancelTask("t1"));

        Assert.Equal(LocalTaskStatus.Finished, await StatusAsync(db));
        var result = Assert.Single(await OutboxAsync(db)).PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Cancelled, result.Outcome);

        // Continued after the stop, the session gets the review and the request to go on.
        await ApplyAsync(db, MessageTypes.ContinueTask, new ContinueTask("t1", "Go on."));
        await using var connection = await db.Database.OpenAsync(Ct);
        Assert.Equal("Address the review.\n\nGo on.", await connection.ExecuteScalarAsync<string>("SELECT next_message FROM local_tasks"));
    }

    [Fact]
    public async Task Task_that_is_not_running_confirms_a_stop_so_that_the_master_is_not_left_waiting()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await AssignAsync(db);
        await SetStatusAsync(db, LocalTaskStatus.Finished);

        await ApplyAsync(db, MessageTypes.CancelTask, new CancelTask("t1"));

        Assert.Equal(LocalTaskStatus.Finished, await StatusAsync(db));
        var result = Assert.Single(await OutboxAsync(db)).PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Cancelled, result.Outcome);
        Assert.Equal(TaskExecutor.StoppedMessage, result.Error);
    }

    [Fact]
    public async Task Assignment_number_is_kept_and_put_on_the_confirmation_of_a_stop()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await ApplyAsync(db, MessageTypes.AssignTask, new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", "", Assignment: 4));
        await SetStatusAsync(db, LocalTaskStatus.Finished);

        await ApplyAsync(db, MessageTypes.CancelTask, new CancelTask("t1", 4));

        Assert.Equal(4, Assert.Single(await OutboxAsync(db)).PayloadAs<TaskResult>().Assignment);
    }

    [Fact]
    public async Task Newer_assignment_replaces_a_task_that_has_not_started()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var assign = new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", "", Assignment: 1);
        await ApplyAsync(db, MessageTypes.AssignTask, assign);

        await ApplyAsync(db, MessageTypes.AssignTask, assign with { Assignment = 2, Title = "Fix again" });

        await using var connection = await db.Database.OpenAsync(Ct);
        Assert.Equal((2, "Fix again"), await connection.QuerySingleAsync<(int, string)>("SELECT assignment, title FROM local_tasks"));
    }

    [Fact]
    public async Task Commands_for_another_assignment_than_the_one_held_are_ignored()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await ApplyAsync(db, MessageTypes.AssignTask, new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", "", Assignment: 2));
        await SetStatusAsync(db, LocalTaskStatus.Running);

        await ApplyAsync(db, MessageTypes.CancelTask, new CancelTask("t1", 1));
        await ApplyAsync(db, MessageTypes.ReleaseTask, new ReleaseTask("t1", 1));

        Assert.Equal(LocalTaskStatus.Running, await StatusAsync(db));
        Assert.Empty(await OutboxAsync(db));
    }

    [Fact]
    public async Task Running_task_that_is_cancelled_and_released_is_stopped_and_dropped_when_the_run_ends()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await ApplyAsync(db, MessageTypes.AssignTask, new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", "", Assignment: 2));
        await SetStatusAsync(db, LocalTaskStatus.Running);

        await ApplyAsync(db, MessageTypes.CancelTask, new CancelTask("t1", 2));
        await ApplyAsync(db, MessageTypes.ReleaseTask, new ReleaseTask("t1", 2));

        Assert.Equal(LocalTaskStatus.Stopping, await StatusAsync(db));
        await using var connection = await db.Database.OpenAsync(Ct);
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>("SELECT release_pending FROM local_tasks"));
    }

    [Fact]
    public async Task Pending_task_that_is_cancelled_and_released_is_dropped_at_once()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await AssignAsync(db);

        await ApplyAsync(db, MessageTypes.CancelTask, new CancelTask("t1"));
        await ApplyAsync(db, MessageTypes.ReleaseTask, new ReleaseTask("t1"));

        Assert.Equal(LocalTaskStatus.Releasing, await StatusAsync(db));
    }

    [Theory]
    [InlineData(LocalTaskStatus.Running)]
    [InlineData(LocalTaskStatus.Stopping)]
    public async Task Newer_assignment_arriving_during_a_run_stops_it_and_is_kept_for_when_it_ends(string status)
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var assign = new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", "", Assignment: 1);
        await ApplyAsync(db, MessageTypes.AssignTask, assign);
        await SetStatusAsync(db, status);

        await ApplyAsync(db, MessageTypes.AssignTask, assign with { Assignment = 2, Title = "Fix again" });

        Assert.Equal(LocalTaskStatus.Stopping, await StatusAsync(db));
        await using var connection = await db.Database.OpenAsync(Ct);
        Assert.Equal((1, "Fix"), await connection.QuerySingleAsync<(int, string)>("SELECT assignment, title FROM local_tasks"));
        Assert.Contains("Fix again", await connection.ExecuteScalarAsync<string>("SELECT replacement FROM local_tasks"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Assignment_that_is_not_newer_than_a_run_is_not_kept()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var assign = new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", "", Assignment: 2);
        await ApplyAsync(db, MessageTypes.AssignTask, assign);
        await SetStatusAsync(db, LocalTaskStatus.Running);

        await ApplyAsync(db, MessageTypes.AssignTask, assign);

        Assert.Equal(LocalTaskStatus.Running, await StatusAsync(db));
        await using var connection = await db.Database.OpenAsync(Ct);
        Assert.Null(await connection.ExecuteScalarAsync<string?>("SELECT replacement FROM local_tasks"));
    }

    [Theory]
    [InlineData(LocalTaskStatus.Pending, 1, 1)]
    [InlineData(LocalTaskStatus.Running, 1, 1)]
    [InlineData(LocalTaskStatus.Running, 2, 0)]
    [InlineData(LocalTaskStatus.Stopping, 1, 0)]
    [InlineData(LocalTaskStatus.Finished, 1, 0)]
    public async Task Message_is_kept_only_for_a_run_that_can_still_give_it_to_its_agent(string status, int assignment, int kept)
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await ApplyAsync(db, MessageTypes.AssignTask, new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", "", Assignment: 1));
        await SetStatusAsync(db, status);

        await ApplyAsync(db, MessageTypes.TellAgent, new TellAgent("t1", "p-1", "Rename it.", assignment));

        Assert.Equal(kept, await MessagesAsync(db));
    }

    [Fact]
    public async Task Message_goes_with_the_stop_of_a_task_not_yet_started_or_with_a_newer_assignment()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var assign = new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", "", Assignment: 1);
        await ApplyAsync(db, MessageTypes.AssignTask, assign);
        await ApplyAsync(db, MessageTypes.TellAgent, new TellAgent("t1", "p-1", "Rename it.", 1));
        await ApplyAsync(db, MessageTypes.CancelTask, new CancelTask("t1"));
        Assert.Equal(0, await MessagesAsync(db));

        await ApplyAsync(db, MessageTypes.AssignTask, assign with { Assignment = 2 });
        await ApplyAsync(db, MessageTypes.TellAgent, new TellAgent("t1", "p-2", "Rename it.", 2));
        await ApplyAsync(db, MessageTypes.AssignTask, assign with { Assignment = 3 });
        Assert.Equal(0, await MessagesAsync(db));
    }

    private static async Task<long> MessagesAsync(TestDatabase db)
    {
        await using var connection = await db.Database.OpenAsync(Ct);
        return await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM local_messages");
    }

    private Task AssignAsync(TestDatabase db) =>
        ApplyAsync(db, MessageTypes.AssignTask, new AssignTask("t1", [new TaskRepository("app", "ssh://forge/app.git", "main", "agent/t1")], "Fix", ""));

    private static async Task<List<Envelope>> OutboxAsync(TestDatabase db)
    {
        await using var connection = await db.Database.OpenAsync();
        var bodies = await connection.QueryAsync<byte[]>("SELECT body FROM outbox ORDER BY rowid");
        return bodies.Select(b => ProtocolJson.Deserialize<Envelope>(b)).ToList();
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
