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
    private readonly TempGitRepository _remote = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Committed_work_is_pushed_and_reported()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.Committing(new AgentEvent(AgentEvent.AgentMessage, Text: new string('x', 5000))));
        await InsertTaskAsync(db, "t1");

        await Executor(db, runtime).RunAsync(Task("t1"), Ct);

        var messages = await OutboxAsync(db);
        Assert.Equal(
            [MessageTypes.TaskProgress, MessageTypes.TaskProgress, MessageTypes.TaskProgress, MessageTypes.TaskResult],
            messages.Select(m => m.Type));
        Assert.Equal([1L, 2L, 3L, 4L], messages.Select(m => m.Seq));
        Assert.Equal(TaskExecutor.MaxSummaryLength, messages[2].PayloadAs<TaskProgress>().Summary!.Length);

        var result = messages[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        var change = Assert.Single(result.Changes!);
        Assert.Equal(new RepositoryChange("app", "agent/t1", _remote.Git("rev-parse", "agent/t1")), change);
        Assert.Equal("s-1", result.SessionId);
        Assert.Equal(1.5m, result.CostUsd);
        Assert.Equal("feat: agent work", _remote.Git("log", "-1", "--format=%s", "agent/t1"));
        Assert.Equal(LocalTaskStatus.Finished, await StatusAsync(db, "t1"));
        Assert.Null(runtime.Requests[0].ResumeSessionId);
    }

    [Fact]
    public async Task Uncommitted_work_gets_one_more_turn_asking_for_the_commits()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.LeavingChanges(), Run.Committing());
        await InsertTaskAsync(db, "t1");

        await Executor(db, runtime).RunAsync(Task("t1"), Ct);

        Assert.Equal(2, runtime.Requests.Count);
        Assert.Equal("s-1", runtime.Requests[1].ResumeSessionId);
        Assert.Equal(TaskExecutor.CommitRequest(["app"]), runtime.Requests[1].Prompt);
        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Single(result.Changes!);
        Assert.Equal(3.0m, result.CostUsd);
        Assert.Equal(8, result.Turns);
    }

    [Fact]
    public async Task Changes_still_uncommitted_after_the_extra_turn_fail_the_task()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.LeavingChanges(), Run.LeavingChanges());
        await InsertTaskAsync(db, "t1");

        await Executor(db, runtime).RunAsync(Task("t1"), Ct);

        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal("Uncommitted changes left in: app.", result.Error);
        Assert.Empty(result.Changes!);
        Assert.Empty(_remote.Git("branch", "--list", "agent/t1"));
    }

    [Fact]
    public async Task Continued_task_resumes_its_session_with_the_next_message()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.Committing(), Run.Committing());
        var executor = Executor(db, runtime);
        await InsertTaskAsync(db, "t1");
        await executor.RunAsync(Task("t1"), Ct);

        await executor.RunAsync(Task("t1", sessionId: "s-1", nextMessage: "Rename the file."), Ct);

        Assert.Equal("s-1", runtime.Requests[1].ResumeSessionId);
        Assert.Equal("Rename the file.", runtime.Requests[1].Prompt);
        Assert.Equal("2", _remote.Git("rev-list", "--count", $"{_remote.DefaultBranch}..agent/t1"));
    }

    [Fact]
    public async Task Agent_error_is_reported_as_a_failure_without_a_push()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(new Run([new AgentEvent(AgentEvent.Error, Message: "CLI not found")], Commit: false, Write: true));
        await InsertTaskAsync(db, "t1");

        await Executor(db, runtime).RunAsync(Task("t1"), Ct);

        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal("CLI not found", result.Error);
        Assert.Empty(result.Changes!);
    }

    [Fact]
    public async Task Repository_the_worker_does_not_serve_fails_the_task()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await InsertTaskAsync(db, "t1");

        await Executor(db, new ScriptedRuntime()).RunAsync(Task("t1", repository: "unknown"), Ct);

        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Contains("not configured", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Workspace_member_goes_inside_the_root_and_each_repository_pushes_its_own_branch()
    {
        using var member = new TempGitRepository();
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.Committing());
        await InsertTaskAsync(db, "t1");
        var task = new LocalTask
        {
            TaskId = "t1",
            Repositories = [_remote.AsTaskRepository("root"), member.AsTaskRepository("backend") with { Path = "services/backend" }],
            Title = "Task t1",
            Description = "",
        };

        await Executor(db, runtime, "root", "backend").RunAsync(task, Ct);

        // The root's .gitignore does not list the member's folder; the worker keeps it out all the same.
        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Single(runtime.Requests);
        Assert.Equal(["backend", "root"], result.Changes!.Select(c => c.Repository).Order());
        Assert.Equal("out.txt", _remote.Git("show", "--name-only", "--format=", "agent/t1"));
        Assert.Equal("out.txt", member.Git("show", "--name-only", "--format=", "agent/t1"));
        Assert.True(File.Exists(Path.Combine(_remote.WorkspaceRoot, "tasks", "t1", "services", "backend", "out.txt")));
    }

    public void Dispose() => _remote.Dispose();

    private TaskExecutor Executor(TestDatabase db, IAgentRuntime runtime, params string[] repositories)
    {
        var options = Options.Create(new WorkerOptions
        {
            Id = "worker-1",
            WorkspaceRoot = _remote.WorkspaceRoot,
        });
        foreach (var repository in repositories.DefaultIfEmpty("app"))
        {
            options.Value.Repositories[repository] = new RepositoryAccess();
        }
        return new TaskExecutor(
            db.Database,
            new Outbox("worker-1", TimeProvider.System),
            new GitWorkspaceManager(options),
            runtime,
            options,
            TimeProvider.System,
            NullLogger<TaskExecutor>.Instance);
    }

    private LocalTask Task(string id, string repository = "app", string? sessionId = null, string? nextMessage = null) =>
        new()
        {
            TaskId = id,
            Repositories = [_remote.AsTaskRepository(repository)],
            Title = $"Task {id}",
            Description = "",
            SessionId = sessionId,
            NextMessage = nextMessage,
        };

    private static async Task InsertTaskAsync(TestDatabase db, string id)
    {
        await using var connection = await db.Database.OpenAsync();
        await connection.ExecuteAsync(
            """
            INSERT INTO local_tasks (task_id, repositories, title, description, status, created_at, updated_at)
            VALUES (@id, '[]', @title, '', 'Pending', '2026-01-01', '2026-01-01')
            """,
            new { id, title = $"Task {id}" });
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

    /// <summary>One scripted session: events before the result, and what it does to the working copy.</summary>
    private sealed record Run(AgentEvent[] Events, bool Commit, bool Write = true)
    {
        public static Run Committing(params AgentEvent[] events) => new(events, Commit: true);

        public static Run LeavingChanges() => new([], Commit: false);
    }

    /// <summary>Plays one scripted session per call, writing and committing like a real agent would.</summary>
    private sealed class ScriptedRuntime(params Run[] runs) : IAgentRuntime
    {
        public List<AgentRunRequest> Requests { get; } = [];

        public async IAsyncEnumerable<AgentEvent> RunAsync(
            AgentRunRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var run = runs[Requests.Count];
            Requests.Add(request);
            yield return new AgentEvent(AgentEvent.SessionStarted, SessionId: "s-1");
            foreach (var agentEvent in run.Events)
            {
                yield return agentEvent;
            }

            if (run.Events.Any(e => e.IsFinal))
            {
                yield break;
            }

            // Like an agent in a workspace: the same change in every repository of the working copy.
            foreach (var repository in WorkingTrees(request.WorkingDirectory))
            {
                if (run.Write)
                {
                    await File.AppendAllTextAsync(Path.Combine(repository, "out.txt"), request.Prompt + "\n", cancellationToken);
                }

                if (run.Commit)
                {
                    TempGitRepository.Run(repository, "add", "--all");
                    TempGitRepository.Run(repository, "-c", "user.name=Agent", "-c", "user.email=agent@localhost", "commit", "--quiet", "-m", "feat: agent work");
                }
            }

            yield return new AgentEvent(AgentEvent.Result, SessionId: "s-1", IsError: false, NumTurns: 4, CostUsd: 1.5m, InputTokens: 10, OutputTokens: 20);
        }

        private static IEnumerable<string> WorkingTrees(string folder) =>
            Directory.EnumerateFileSystemEntries(folder, ".git", SearchOption.AllDirectories)
                .Select(Path.GetDirectoryName)
                .OfType<string>()
                .Prepend(folder)
                .Distinct(StringComparer.Ordinal)
                .Where(d => File.Exists(Path.Combine(d, ".git")) || Directory.Exists(Path.Combine(d, ".git")));
    }
}
