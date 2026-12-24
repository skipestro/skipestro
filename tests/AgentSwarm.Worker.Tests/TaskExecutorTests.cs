using System.Runtime.CompilerServices;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Tests;
using AgentSwarm.Tests.Shared;
using AgentSwarm.Worker.Agents;
using AgentSwarm.Worker.Execution;
using AgentSwarm.Worker.Hooks;
using AgentSwarm.Worker.Workspaces;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Tests;

public sealed class TaskExecutorTests : IDisposable
{
    private readonly TempGitRepository _remote = new();
    private TimeSpan _hookTimeout = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Committed_work_is_pushed_and_reported()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.Committing(
            new AgentEvent(AgentEvent.AgentMessage, Text: new string('x', 5000)),
            new AgentEvent(AgentEvent.Usage, MessageId: "msg-1", Model: "claude-haiku-5-5", InputTokens: 10, CacheCreationTokens: 20, CacheReadTokens: 30, OutputTokens: 40)));
        await InsertTaskAsync(db, "t1");

        await Executor(db, runtime).RunAsync(Task("t1"), Ct);

        var messages = await OutboxAsync(db);
        Assert.Equal(
            [MessageTypes.TaskProgress, MessageTypes.TaskProgress, MessageTypes.TaskProgress, MessageTypes.TaskUsage, MessageTypes.TaskResult],
            messages.Select(m => m.Type));
        Assert.Equal([1L, 2L, 3L, 4L, 5L], messages.Select(m => m.Seq));
        Assert.Equal(TaskExecutor.MaxSummaryLength, messages[2].PayloadAs<TaskProgress>().Summary!.Length);
        Assert.Equal(new TaskUsage("t1", "msg-1", "claude-haiku-5-5", 10, 20, 30, 40), messages[3].PayloadAs<TaskUsage>());

        var result = messages[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        var change = Assert.Single(result.Changes!);
        Assert.Equal(new RepositoryChange("app", "agent/t1", _remote.Git("rev-parse", "agent/t1")), change);
        Assert.Equal("s-1", result.SessionId);
        Assert.Equal(4, result.Turns);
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

        await Executor(db, runtime).RunAsync(Task("t1", model: "haiku"), Ct);

        Assert.Equal(2, runtime.Requests.Count);
        Assert.All(runtime.Requests, r => Assert.Equal("haiku", r.Model));
        Assert.Equal("s-1", runtime.Requests[1].ResumeSessionId);
        Assert.Equal(TaskExecutor.CommitRequest(["./"]), runtime.Requests[1].Prompt);
        Assert.Contains("`./`", runtime.Requests[1].Prompt, StringComparison.Ordinal);
        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Single(result.Changes!);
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
    public async Task Questions_to_a_person_are_reported_without_a_push_or_a_turn_asking_for_commits()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var question = new AgentQuestion("format", "Which format?", [new QuestionOption("md", "Markdown", Recommended: true), new QuestionOption("txt", "Plain text")]);
        var asking = new AgentEvent(AgentEvent.Result, SessionId: "s-1", IsError: false, NumTurns: 2, Questions: [question]);
        var runtime = new ScriptedRuntime(new Run([asking], Commit: false), Run.Committing());
        var executor = Executor(db, runtime);
        await InsertTaskAsync(db, "t1");

        await executor.RunAsync(Task("t1"), Ct);

        Assert.Single(runtime.Requests);
        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.AwaitingAnswers, result.Outcome);
        Assert.Equal("s-1", result.SessionId);
        Assert.Empty(result.Changes!);
        Assert.Equal("format", Assert.Single(result.Questions!).Id);
        Assert.Empty(_remote.Git("branch", "--list", "agent/t1"));
        Assert.Equal(LocalTaskStatus.Finished, await StatusAsync(db, "t1"));

        // The answers continue the same session, whose work is pushed then.
        await executor.RunAsync(Task("t1", sessionId: "s-1", nextMessage: "format: Markdown"), Ct);

        Assert.Equal("s-1", runtime.Requests[1].ResumeSessionId);
        var answered = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Succeeded, answered.Outcome);
        Assert.Null(answered.Questions);
        Assert.Single(answered.Changes!);
    }

    [Fact]
    public async Task Unnamed_branch_is_named_first_and_the_work_is_pushed_under_the_chosen_name()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var proposal = new AgentQuestion(
            "branch:app",
            "Which name?",
            [new QuestionOption("name-1", "feature/named", Recommended: true), new QuestionOption("name-2", "named")],
            Kind: QuestionKind.BranchName,
            Repository: "app");
        var proposing = new AgentEvent(AgentEvent.Result, SessionId: "s-1", IsError: false, NumTurns: 1, Questions: [proposal]);
        var runtime = new ScriptedRuntime(new Run([proposing], Commit: false, Write: false), Run.Committing());
        var executor = Executor(db, runtime);
        await InsertTaskAsync(db, "t1");
        var unnamed = _remote.AsTaskRepository() with { BranchReason = "the task has no issue" };

        await executor.RunAsync(Task("t1", repositories: [unnamed]), Ct);

        Assert.Equal(new Dictionary<string, string> { ["app"] = "the task has no issue" }, runtime.Requests[0].UnnamedBranches);
        Assert.StartsWith("Before any other work, the task branch needs a name.", runtime.Requests[0].Prompt, StringComparison.Ordinal);
        Assert.Contains("in `app`, the task has no issue", runtime.Requests[0].Prompt, StringComparison.Ordinal);
        Assert.EndsWith("Task t1", runtime.Requests[0].Prompt, StringComparison.Ordinal);
        var asked = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.AwaitingAnswers, asked.Outcome);
        Assert.Equal(QuestionKind.BranchName, Assert.Single(asked.Questions!).Kind);

        // The chosen name moves the working copy's branch, and the work is pushed under it.
        var named = unnamed with { Branch = "feature/named", BranchReason = null };
        await executor.RunAsync(Task("t1", sessionId: "s-1", nextMessage: "The task branch in `app` is named `feature/named`.", repositories: [named]), Ct);

        Assert.Null(runtime.Requests[1].UnnamedBranches);
        Assert.Equal("The task branch in `app` is named `feature/named`.", runtime.Requests[1].Prompt);
        var pushed = Assert.Single((await OutboxAsync(db))[^1].PayloadAs<TaskResult>().Changes!);
        Assert.Equal("feature/named", pushed.Branch);
        Assert.Equal(pushed.CommitSha, _remote.Git("rev-parse", "feature/named"));
        Assert.Empty(_remote.Git("branch", "--list", "agent/t1"));
    }

    [Fact]
    public async Task Session_that_proposes_no_branch_name_is_asked_once_more_then_fails_without_a_push()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.Committing(), Run.Committing());
        var executor = Executor(db, runtime);
        await InsertTaskAsync(db, "t1");

        await executor.RunAsync(Task("t1", repositories: [_remote.AsTaskRepository() with { BranchReason = "the task has no issue" }]), Ct);

        Assert.Equal(2, runtime.Requests.Count);
        Assert.StartsWith("You have not proposed a name for the task branch in: `app`.", runtime.Requests[1].Prompt, StringComparison.Ordinal);
        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal("No name was proposed for the task branch in: app.", result.Error);
        Assert.Empty(_remote.Git("branch", "--list", "agent/t1"));
    }

    [Fact]
    public async Task Unnamed_branch_fails_the_task_at_once_if_sessions_cannot_propose_names()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.Committing()) { ProposesBranchNames = false };
        await InsertTaskAsync(db, "t1");

        await Executor(db, runtime).RunAsync(Task("t1", repositories: [_remote.AsTaskRepository() with { BranchReason = "the task has no issue" }]), Ct);

        Assert.Empty(runtime.Requests);
        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Contains("in 'app', the task has no issue", result.Error, StringComparison.Ordinal);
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

    [Theory]
    [InlineData("success", "Not logged in · Please run /login", "Not logged in · Please run /login")]
    [InlineData("error_max_turns", null, "The session ended with 'error_max_turns'.")]
    public async Task Failed_session_is_reported_by_its_last_words_else_by_its_subtype(string subtype, string? text, string expected)
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var final = new AgentEvent(AgentEvent.Result, SessionId: "s-1", IsError: true, Subtype: subtype, Text: text);
        var runtime = new ScriptedRuntime(new Run([final], Commit: false, Write: false));
        await InsertTaskAsync(db, "t1");

        await Executor(db, runtime).RunAsync(Task("t1"), Ct);

        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal(expected, result.Error);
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
            Repositories =
            [
                _remote.AsTaskRepository("root") with { Branch = "agent/t1" },
                member.AsTaskRepository("backend") with { Path = "services/backend", Branch = "agent/t1" },
            ],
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

    [Fact]
    public async Task Provisioning_hook_runs_once_and_again_after_it_changes()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.Committing(), Run.Committing(), Run.Committing());
        var executor = Executor(db, runtime);
        var marker = Path.Combine(_remote.Root, "provisioned.txt");
        var hook = $"Add-Content -LiteralPath '{marker}' -Value \"$env:AGENTSWARM_REPOSITORY $env:AGENTSWARM_TASK_ID $((Get-Location).Path)\"";
        CommitHook(_remote.DefaultBranch, hook);

        foreach (var id in new[] { "t1", "t2" })
        {
            await InsertTaskAsync(db, id);
            await executor.RunAsync(Task(id), Ct);
        }

        CommitHook(_remote.DefaultBranch, hook, "# changed");
        await InsertTaskAsync(db, "t3");
        await executor.RunAsync(Task("t3"), Ct);

        var lines = await File.ReadAllLinesAsync(marker, Ct);
        Assert.Equal(2, lines.Length);
        Assert.Equal($"app t1 {Path.Combine(_remote.WorkspaceRoot, "tasks", "t1")}", lines[0]);
        Assert.StartsWith("app t3 ", lines[1], StringComparison.Ordinal);
        Assert.Equal(3, runtime.Requests.Count);
        Assert.True(File.Exists(Path.Combine(_remote.WorkspaceRoot, "hooks", "app", "provision-worker.log")));
    }

    [Fact]
    public async Task Failing_provisioning_hook_fails_the_task_before_any_session_and_runs_again_next_time()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.Committing());
        var executor = Executor(db, runtime);
        CommitHook(_remote.DefaultBranch, "Write-Output 'checking the SDK'", "Write-Error 'no SDK found'", "exit 3");
        await InsertTaskAsync(db, "t1");

        await executor.RunAsync(Task("t1"), Ct);

        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.StartsWith("Hook provision-worker of repository 'app' failed with exit code 3:\nchecking the SDK", result.Error, StringComparison.Ordinal);
        Assert.Contains("no SDK found", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("[", result.Error, StringComparison.Ordinal);
        Assert.Empty(runtime.Requests);

        CommitHook(_remote.DefaultBranch, "exit 0");
        await executor.RunAsync(Task("t1"), Ct);
        Assert.Equal(TaskOutcome.Succeeded, (await OutboxAsync(db))[^1].PayloadAs<TaskResult>().Outcome);
    }

    [Fact]
    public async Task Provisioning_hook_that_runs_too_long_is_stopped_and_fails_the_task()
    {
        _hookTimeout = TimeSpan.FromSeconds(2);
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.Committing());
        CommitHook(_remote.DefaultBranch, "Write-Output 'downloading'", "Start-Sleep -Seconds 60");
        await InsertTaskAsync(db, "t1");

        await Executor(db, runtime).RunAsync(Task("t1"), Ct);

        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal("Hook provision-worker of repository 'app' did not finish within 2 seconds.\ndownloading", result.Error);
        Assert.Empty(runtime.Requests);
    }

    [Fact]
    public async Task Provisioning_hook_comes_from_the_base_branch_never_the_task_branch()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime(Run.Committing());
        _remote.Git("branch", "agent/t1");
        CommitHook("agent/t1", "exit 1");
        _remote.Git("checkout", "--quiet", _remote.DefaultBranch);
        await InsertTaskAsync(db, "t1");

        await Executor(db, runtime).RunAsync(Task("t1"), Ct);

        Assert.Equal(TaskOutcome.Succeeded, (await OutboxAsync(db))[^1].PayloadAs<TaskResult>().Outcome);
        Assert.Single(runtime.Requests);
    }

    [Fact]
    public async Task Working_copy_that_cannot_be_removed_yet_is_released_on_a_later_attempt()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var clock = new ManualClock();
        var executor = Executor(db, new ScriptedRuntime(Run.Committing()), clock);
        await InsertTaskAsync(db, "t1");
        await executor.RunAsync(Task("t1"), Ct);
        await SetStatusAsync(db, "t1", LocalTaskStatus.Releasing);
        var folder = Path.Combine(_remote.WorkspaceRoot, "tasks", "t1");

        // A process of the ended session still holds a file in the working copy.
        using (File.Open(Path.Combine(folder, "held.txt"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            await executor.ReleaseFinishedAsync(Ct);
        }

        Assert.Equal(LocalTaskStatus.Releasing, await StatusAsync(db, "t1"));
        await executor.ReleaseFinishedAsync(Ct);
        Assert.Equal(LocalTaskStatus.Releasing, await StatusAsync(db, "t1"));

        clock.Now += TaskExecutor.ReleaseRetryDelay;
        await executor.ReleaseFinishedAsync(Ct);

        Assert.Equal("", await StatusAsync(db, "t1"));
        Assert.False(Directory.Exists(folder));
    }

    [Theory]
    [InlineData(300, "5 minutes")]
    [InlineData(60, "1 minute")]
    [InlineData(90, "1.5 minutes")]
    [InlineData(1, "1 second")]
    [InlineData(30, "30 seconds")]
    public void Hook_time_limit_reads_naturally(int seconds, string expected) =>
        Assert.Equal(expected, RepositoryHooks.Describe(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stopped_run_ends_cancelled_pushes_nothing_and_keeps_the_working_copy(bool committedBefore)
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new HangingRuntime(committedBefore);
        var executor = Executor(db, runtime);
        await InsertTaskAsync(db, "t1");
        var run = executor.RunAsync(Task("t1"), Ct);
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await SetStatusAsync(db, "t1", LocalTaskStatus.Stopping);
        await executor.CancelStoppingAsync(Ct);
        await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Cancelled, result.Outcome);
        Assert.Empty(result.Changes!);
        Assert.Equal("s-1", result.SessionId);
        Assert.Equal(LocalTaskStatus.Finished, await StatusAsync(db, "t1"));
        Assert.Empty(_remote.Git("branch", "--list", "agent/t1"));
        Assert.True(Directory.Exists(Path.Combine(_remote.WorkspaceRoot, "tasks", "t1")));
    }

    [Fact]
    public async Task Stopped_run_goes_on_with_the_same_session_when_continued()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var hanging = new HangingRuntime(committed: true);
        var executor = Executor(db, hanging);
        await InsertTaskAsync(db, "t1");
        var run = executor.RunAsync(Task("t1"), Ct);
        await hanging.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await SetStatusAsync(db, "t1", LocalTaskStatus.Stopping);
        await executor.CancelStoppingAsync(Ct);
        await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var scripted = new ScriptedRuntime(Run.Committing());
        await Executor(db, scripted).RunAsync(Task("t1", sessionId: "s-1", nextMessage: "Go on."), Ct);

        Assert.Equal("s-1", scripted.Requests[0].ResumeSessionId);
        var result = (await OutboxAsync(db))[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Single(result.Changes!);
        Assert.NotEmpty(_remote.Git("branch", "--list", "agent/t1"));
    }

    [Fact]
    public async Task Every_event_of_a_run_carries_the_assignment_number()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var executor = Executor(db, new ScriptedRuntime(Run.Committing()));
        await InsertTaskAsync(db, "t1");

        await executor.RunAsync(Task("t1", assignment: 7), Ct);

        var payloads = (await OutboxAsync(db)).Select(e => e.Type switch
        {
            MessageTypes.TaskProgress => e.PayloadAs<TaskProgress>().Assignment,
            MessageTypes.TaskUsage => e.PayloadAs<TaskUsage>().Assignment,
            _ => e.PayloadAs<TaskResult>().Assignment,
        }).ToList();
        Assert.NotEmpty(payloads);
        Assert.All(payloads, a => Assert.Equal(7, a));
    }

    [Fact]
    public async Task Stopped_run_whose_working_copy_was_released_meanwhile_ends_released()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new HangingRuntime(committed: false);
        var executor = Executor(db, runtime);
        await InsertTaskAsync(db, "t1");
        var run = executor.RunAsync(Task("t1"), Ct);
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await using (var connection = await db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync("UPDATE local_tasks SET status = @stopping, release_pending = 1", new { stopping = LocalTaskStatus.Stopping });
        }

        await executor.CancelStoppingAsync(Ct);
        await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(LocalTaskStatus.Releasing, await StatusAsync(db, "t1"));

        await executor.ReleaseFinishedAsync(Ct);

        Assert.Equal("", await StatusAsync(db, "t1"));
        Assert.False(Directory.Exists(Path.Combine(_remote.WorkspaceRoot, "tasks", "t1")));
    }

    [Fact]
    public async Task Newer_assignment_that_arrived_during_a_run_starts_when_the_run_has_stopped()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new HangingRuntime(committed: false);
        var executor = Executor(db, runtime);
        await InsertTaskAsync(db, "t1");
        var run = executor.RunAsync(Task("t1", assignment: 1), Ct);
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var next = new AssignTask("t1", [_remote.AsTaskRepository("app")], "Again", "Redo it.", Assignment: 2);
        await using (var connection = await db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync(
                "UPDATE local_tasks SET status = @stopping, replacement = @json",
                new { stopping = LocalTaskStatus.Stopping, json = System.Text.Json.JsonSerializer.Serialize(next, ProtocolJson.Options) });
        }

        await executor.CancelStoppingAsync(Ct);
        await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // The old run's result still names its own assignment; the task is pending again under the new one.
        Assert.Equal(1, (await OutboxAsync(db))[^1].PayloadAs<TaskResult>().Assignment);
        Assert.Equal(LocalTaskStatus.Pending, await StatusAsync(db, "t1"));
        await using var check = await db.Database.OpenAsync(Ct);
        Assert.Equal((2, "Again"), await check.QuerySingleAsync<(int, string)>("SELECT assignment, title FROM local_tasks"));
    }

    [Fact]
    public async Task Finished_work_waits_for_a_remote_that_cannot_be_reached_and_is_then_pushed()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var cache = Path.Combine(_remote.WorkspaceRoot, "cache", "app.git");
        var runtime = new ScriptedRuntime(Run.Committing()) { BeforeResult = () => TempGitRepository.Run(cache, "config", "remote.origin.url", Unreachable) };
        await InsertTaskAsync(db, "t1");

        var run = Executor(db, runtime).RunAsync(Task("t1"), Ct);
        await WaitsForRemoteAsync(db, run);
        TempGitRepository.Run(cache, "config", "remote.origin.url", _remote.RepositoryPath);
        await run;

        var messages = await OutboxAsync(db);
        Assert.Single(messages, SaysItWaits);
        var result = messages[^1].PayloadAs<TaskResult>();
        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Equal(_remote.Git("rev-parse", "agent/t1"), Assert.Single(result.Changes!).CommitSha);
    }

    [Fact]
    public async Task Task_waits_to_start_while_the_remote_cannot_be_reached_and_can_be_stopped()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var runtime = new ScriptedRuntime();
        await InsertTaskAsync(db, "t1");
        var executor = Executor(db, runtime);

        var run = executor.RunAsync(Task("t1", repositories: [_remote.AsTaskRepository() with { RemoteUrl = Unreachable, Branch = "agent/t1" }]), Ct);
        await WaitsForRemoteAsync(db, run);
        await SetStatusAsync(db, "t1", LocalTaskStatus.Stopping);
        await executor.CancelStoppingAsync(Ct);
        await run;

        Assert.Empty(runtime.Requests);
        Assert.Equal(TaskOutcome.Cancelled, (await OutboxAsync(db))[^1].PayloadAs<TaskResult>().Outcome);
    }

    // Nothing listens on the discard port of a machine that runs tests.
    private const string Unreachable = "http://127.0.0.1:9/app.git";

    private static bool SaysItWaits(Envelope message) =>
        message.Type == MessageTypes.TaskProgress &&
        message.PayloadAs<TaskProgress>().Summary?.Contains("cannot reach the remote of 'app'", StringComparison.Ordinal) == true;

    private static async Task WaitsForRemoteAsync(TestDatabase db, Task run)
    {
        while (!(await OutboxAsync(db)).Any(SaysItWaits))
        {
            Assert.False(run.IsCompleted, "The run ended instead of waiting for the remote.");
            await System.Threading.Tasks.Task.Delay(50, Ct);
        }
    }

    public void Dispose() => _remote.Dispose();

    /// <summary>A session that commits if asked to and then works until it is cancelled.</summary>
    private sealed class HangingRuntime(bool committed) : IAgentRuntime
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<AgentEvent> RunAsync(
            AgentRunRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new AgentEvent(AgentEvent.SessionStarted, SessionId: "s-1");
            if (committed)
            {
                await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "out.txt"), "work\n", cancellationToken);
                TempGitRepository.Run(request.WorkingDirectory, "add", "--all");
                TempGitRepository.Run(request.WorkingDirectory, "-c", "user.name=Agent", "-c", "user.email=agent@localhost", "commit", "--quiet", "-m", "feat: agent work");
            }

            Started.TrySetResult();
            await System.Threading.Tasks.Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            yield break;
        }
    }


    /// <summary>Commits a provisioning hook to the remote branch, leaving that branch checked out.</summary>
    private void CommitHook(string branch, params string[] lines)
    {
        Directory.CreateDirectory(Path.Combine(_remote.RepositoryPath, ".agentswarm", "hooks"));
        _remote.CommitFile(branch, ".agentswarm/hooks/provision-worker.ps1", string.Join(Environment.NewLine, lines));
    }

    private TaskExecutor Executor(TestDatabase db, IAgentRuntime runtime, params string[] repositories) =>
        Executor(db, runtime, TimeProvider.System, repositories);

    private TaskExecutor Executor(TestDatabase db, IAgentRuntime runtime, TimeProvider clock, params string[] repositories)
    {
        var options = Options.Create(new WorkerOptions
        {
            Id = "worker-1",
            WorkspaceRoot = _remote.WorkspaceRoot,
            HookTimeout = _hookTimeout,
        });
        foreach (var repository in repositories.DefaultIfEmpty("app"))
        {
            options.Value.Repositories[repository] = new RepositoryAccess();
        }
        var workspaces = new GitWorkspaceManager(options);
        return new TaskExecutor(
            db.Database,
            new Outbox("worker-1", TimeProvider.System),
            workspaces,
            new RepositoryHooks(db.Database, workspaces, options, TimeProvider.System, NullLogger<RepositoryHooks>.Instance),
            runtime,
            options,
            clock,
            NullLogger<TaskExecutor>.Instance)
        {
            RemoteRetryDelay = TimeSpan.FromMilliseconds(100),
        };
    }

    private LocalTask Task(
        string id,
        string repository = "app",
        string? sessionId = null,
        string? nextMessage = null,
        string? model = null,
        int assignment = 0,
        IReadOnlyList<TaskRepository>? repositories = null) =>
        new()
        {
            TaskId = id,
            // Named as the master names a task branch by default.
            Repositories = repositories ?? [_remote.AsTaskRepository(repository) with { Branch = $"agent/{id}" }],
            Title = $"Task {id}",
            Description = "",
            SessionId = sessionId,
            NextMessage = nextMessage,
            Model = model,
            Assignment = assignment,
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

    private static async Task SetStatusAsync(TestDatabase db, string id, string status)
    {
        await using var connection = await db.Database.OpenAsync();
        await connection.ExecuteAsync("UPDATE local_tasks SET status = @status WHERE task_id = @id", new { id, status });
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
        public bool ProposesBranchNames { get; init; } = true;

        public Action? BeforeResult { get; init; }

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

            BeforeResult?.Invoke();
            yield return new AgentEvent(AgentEvent.Result, SessionId: "s-1", IsError: false, NumTurns: 4);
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
