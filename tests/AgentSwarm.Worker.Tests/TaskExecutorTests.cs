using System.Runtime.CompilerServices;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Tests;
using AgentSwarm.Tests.Shared;
using AgentSwarm.Worker.Agents;
using AgentSwarm.Worker.Execution;
using AgentSwarm.Worker.Workspaces;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Tests;

public sealed class TaskExecutorTests : IDisposable
{
    private readonly TempGitRepository _repo = new();

    [Fact]
    public async Task Successful_run_commits_and_reports_the_result()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(
            new AgentEvent(AgentEvent.SessionStarted, SessionId: "s-1"),
            new AgentEvent(AgentEvent.AgentMessage, Text: new string('x', 5000)),
            new AgentEvent(AgentEvent.Result, SessionId: "s-1", IsError: false, NumTurns: 4, CostUsd: 1.5m, InputTokens: 10, OutputTokens: 20));
        var executor = Executor(db, runtime);
        await InsertTaskAsync(db, "t1");

        await executor.RunAsync(Task("t1"), TestContext.Current.CancellationToken);

        var messages = await OutboxAsync(db);
        Assert.Equal(
            [MessageTypes.TaskProgress, MessageTypes.TaskProgress, MessageTypes.TaskProgress, MessageTypes.TaskResult],
            messages.Select(m => m.Type));
        Assert.Equal([1L, 2L, 3L, 4L], messages.Select(m => m.Seq));

        var message = messages[2].PayloadAs<TaskProgress>();
        Assert.Equal(TaskExecutor.MaxSummaryLength, message.Summary!.Length);

        var result = messages[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Equal("agent/t1", result.Branch);
        Assert.Equal(_repo.Git("rev-parse", "agent/t1"), result.CommitSha);
        Assert.Equal("s-1", result.SessionId);
        Assert.Equal(1.5m, result.CostUsd);
        Assert.Equal("agent: Task t1", _repo.Git("log", "-1", "--format=%s", "agent/t1"));
        Assert.Equal(LocalTaskStatus.Finished, await StatusAsync(db, "t1"));
    }

    [Fact]
    public async Task Agent_error_is_reported_as_a_failure_without_a_commit()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var executor = Executor(db, new ScriptedRuntime(new AgentEvent(AgentEvent.Error, Message: "CLI not found")));
        await InsertTaskAsync(db, "t1");

        await executor.RunAsync(Task("t1"), TestContext.Current.CancellationToken);

        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal("CLI not found", result.Error);
        Assert.Null(result.CommitSha);
    }

    [Fact]
    public async Task Workspace_failure_is_reported_as_a_failure()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var executor = Executor(db, new ScriptedRuntime());
        await InsertTaskAsync(db, "t1", repository: "unknown");

        await executor.RunAsync(Task("t1", repository: "unknown"), TestContext.Current.CancellationToken);

        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Contains("not configured", result.Error, StringComparison.Ordinal);
    }

    public void Dispose() => _repo.Dispose();

    private TaskExecutor Executor(TestDatabase db, IAgentRuntime runtime)
    {
        var options = Options.Create(new WorkerOptions
        {
            Id = "worker-1",
            WorkspaceRoot = _repo.WorkspaceRoot,
            Repositories = { ["app"] = _repo.RepositoryPath },
        });
        return new TaskExecutor(
            db.Database,
            new Outbox("worker-1", TimeProvider.System),
            new GitWorkspaceManager(options),
            runtime,
            options,
            TimeProvider.System,
            NullLogger<TaskExecutor>.Instance);
    }

    private static LocalTask Task(string id, string repository = "app") =>
        new() { TaskId = id, Repository = repository, Title = $"Task {id}", Description = "" };

    private static async Task InsertTaskAsync(TestDatabase db, string id, string repository = "app")
    {
        await using var connection = await db.Database.OpenAsync();
        await connection.ExecuteAsync(
            """
            INSERT INTO local_tasks (task_id, repository, title, description, status, created_at, updated_at)
            VALUES (@id, @repository, @title, '', 'Pending', '2026-01-01', '2026-01-01')
            """,
            new { id, repository, title = $"Task {id}" });
    }

    private static async Task<List<Envelope>> OutboxAsync(TestDatabase db)
    {
        await using var connection = await db.Database.OpenAsync();
        var bodies = await connection.QueryAsync<byte[]>("SELECT body FROM outbox ORDER BY rowid");
        return bodies.Select(b => ProtocolJson.Deserialize<Envelope>(b)).ToList();
    }

    private static async Task<string> StatusAsync(TestDatabase db, string id)
    {
        await using var connection = await db.Database.OpenAsync();
        return await connection.ExecuteScalarAsync<string>("SELECT status FROM local_tasks WHERE task_id = @id", new { id }) ?? "";
    }

    /// <summary>Replays fixed events; the success path writes a file like a real agent would.</summary>
    private sealed class ScriptedRuntime(params AgentEvent[] events) : IAgentRuntime
    {
        public async IAsyncEnumerable<AgentEvent> RunAsync(
            AgentRunRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var agentEvent in events)
            {
                if (agentEvent.Type == AgentEvent.Result)
                {
                    await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "out.txt"), request.Prompt, cancellationToken);
                }

                yield return agentEvent;
            }
        }
    }
}
