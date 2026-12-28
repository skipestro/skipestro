using AgentSwarm.Contracts;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Messaging.Tests;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

public sealed class TaskBoardTests : IAsyncLifetime
{
    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;
    private TaskBoard _board = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
        var options = Options.Create(new MasterOptions { Repositories = { ["app"] = new CatalogRepository { Url = "x", BaseBranch = "trunk" } } });
        _board = new TaskBoard(_db.Database, new TaskAttention(_db.Database, new FakeCatalog(options.Value), options, TimeProvider.System), new FakeCatalog(options.Value), TimeProvider.System);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Cards_say_which_tasks_wait_for_a_person_and_why()
    {
        await _tasks.CreateDraftAsync(TaskTarget.Alone("app"), "Draft", "", null, null, Ct);
        await TaskAsync("Queued", SwarmTaskStatus.Queued);
        await TaskAsync("Working", SwarmTaskStatus.Running, TerminalWait.Question, "Bash");
        await TaskAsync("Asks", SwarmTaskStatus.Running, "Bash", TerminalWait.Question);
        await TaskAsync("Asks permission", SwarmTaskStatus.Running, TerminalWait.Permission + "Claude needs your permission");
        await TaskAsync("Failed", SwarmTaskStatus.Failed);

        var cards = (await _board.ListAsync(Ct)).ToDictionary(c => c.Title);

        Assert.Equal(["Asks", "Asks permission", "Failed"], cards.Values.Where(c => c.Waiting).Select(c => c.Title).Order(StringComparer.Ordinal));
        Assert.Equal(TerminalWait.Question, cards["Asks"].Note);
        Assert.StartsWith("Queued: no worker", cards["Queued"].Note, StringComparison.Ordinal);
        Assert.Null(cards["Working"].Note);
        Assert.Equal(SwarmTaskStatus.Draft, cards["Draft"].Status);
    }

    [Fact]
    public async Task Cards_tell_a_task_whose_worker_has_not_confirmed_the_stop()
    {
        var stopping = await TaskAsync("Stopping", SwarmTaskStatus.Stopped);
        await TaskAsync("Stopped", SwarmTaskStatus.Stopped);
        await using (var connection = await _db.Database.OpenAsync(Ct))
        {
            await connection.GiveAsync(stopping, "w1", stopPending: true);
        }

        var cards = (await _board.ListAsync(Ct)).ToDictionary(c => c.Title, c => c.Stopping);

        Assert.True(cards["Stopping"]);
        Assert.False(cards["Stopped"]);
    }

    [Fact]
    public async Task Cards_tell_the_issue_a_task_came_from()
    {
        var imported = await TaskAsync("Imported", SwarmTaskStatus.Queued);
        await TaskAsync("Own", SwarmTaskStatus.Queued);
        await ExecuteAsync("UPDATE tasks SET issue_number = 42, issue_url = 'https://forge/42' WHERE id = @imported", new { imported });

        var cards = (await _board.ListAsync(Ct)).ToDictionary(c => c.Title, c => (c.IssueNumber, c.IssueUrl));

        Assert.Equal((42L, "https://forge/42"), cards["Imported"]);
        Assert.Equal((null, null), cards["Own"]);
    }

    [Fact]
    public async Task Only_the_latest_ended_tasks_are_kept()
    {
        for (var i = 0; i < TaskBoard.EndedTasks + 2; i++)
        {
            var id = await TaskAsync($"Done {i}", SwarmTaskStatus.Done);
            await ExecuteAsync("UPDATE tasks SET updated_at = @at WHERE id = @id", new { id, at = DateTimeOffset.UtcNow.AddHours(-i).ToString("O") });
        }

        var old = await TaskAsync("Failed long ago", SwarmTaskStatus.Failed);
        await ExecuteAsync("UPDATE tasks SET updated_at = '2020-01-01T00:00:00.0000000+00:00' WHERE id = @old", new { old });

        var cards = await _board.ListAsync(Ct);

        Assert.Equal(Enumerable.Range(0, TaskBoard.EndedTasks).Select(i => $"Done {i}"), cards.Select(c => c.Title));
    }

    [Fact]
    public async Task Cards_tell_what_was_pushed_and_against_which_branch()
    {
        var id = await TaskAsync("In review", SwarmTaskStatus.InReview);
        await ExecuteAsync("DELETE FROM task_repositories WHERE task_id = @id", new { id });
        await ChangeAsync(id, "gone", "libs/gone", null, null);
        await ChangeAsync(id, "lib", "libs/lib", "release", null);
        await ChangeAsync(id, "app", "", null, "https://forge/1");
        await TaskAsync("Working", SwarmTaskStatus.Running);

        var cards = (await _board.ListAsync(Ct)).ToDictionary(c => c.Title, c => c.Changes);

        Assert.Equal(
            [
                new BoardChange("app", "", "b", "trunk", "c", "https://forge/1"),
                new BoardChange("gone", "libs/gone", "b", null, "c", null),
                new BoardChange("lib", "libs/lib", "b", "release", "c", null),
            ],
            cards["In review"]);
        Assert.Empty(cards["Working"]);
    }

    private async Task ChangeAsync(string task, string repository, string path, string? baseBranch, string? pullRequest)
    {
        await ExecuteAsync(
            "INSERT INTO task_repositories (task_id, repository, path, base_branch, branch) VALUES (@task, @repository, @path, @baseBranch, 'b')",
            new { task, repository, path, baseBranch });
        await ExecuteAsync(
            "INSERT INTO task_changes (task_id, repository, branch, commit_sha, updated_at, pr_url) VALUES (@task, @repository, 'b', 'c', '', @pullRequest)",
            new { task, repository, pullRequest });
    }

    [Fact]
    public async Task Cards_tell_the_agent_and_what_the_task_spent()
    {
        var priced = await TaskAsync("Priced", SwarmTaskStatus.Running);
        var local = await TaskAsync("Local", SwarmTaskStatus.Running);
        await TaskAsync("Queued", SwarmTaskStatus.Queued);
        await ExecuteAsync("UPDATE tasks SET agent = 'claude' WHERE id = @priced", new { priced });
        await ExecuteAsync("UPDATE tasks SET agent = 'qwen' WHERE id = @local", new { local });
        await UsageAsync(priced, "m1", 1_500_000);
        await UsageAsync(priced, "m2", 20_000);
        await UsageAsync(local, "m3", null);

        var cards = (await _board.ListAsync(Ct)).ToDictionary(c => c.Title);

        Assert.Equal(("claude", 2222L, 1.52m), (cards["Priced"].Agent, cards["Priced"].Tokens, cards["Priced"].CostUsd));
        Assert.Equal(("qwen", 1111L, null), (cards["Local"].Agent, cards["Local"].Tokens, cards["Local"].CostUsd));
        Assert.Equal((null, null, null), (cards["Queued"].Agent, cards["Queued"].Tokens, cards["Queued"].CostUsd));
    }

    [Fact]
    public async Task Cards_tell_since_when_a_worker_has_the_task_it_works_on()
    {
        var first = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var again = first.AddHours(2);
        foreach (var (title, status) in new[] { ("Working", SwarmTaskStatus.Running), ("Sent back", SwarmTaskStatus.Assigned), ("In review", SwarmTaskStatus.InReview) })
        {
            var id = await TaskAsync(title, status);
            await EventAsync(id, TaskEvents.Assigned, first);
            await EventAsync(id, TaskEvents.Started, first.AddMinutes(1));
            if (title == "Sent back")
            {
                await EventAsync(id, TaskEvents.ReviewRequested, again);
            }
        }

        var cards = (await _board.ListAsync(Ct)).ToDictionary(c => c.Title, c => c.TakenAt);

        Assert.Equal(first, cards["Working"]);
        Assert.Equal(again, cards["Sent back"]);
        Assert.Null(cards["In review"]);
    }

    private Task EventAsync(string task, string kind, DateTimeOffset at) => ExecuteAsync(
        "INSERT INTO task_events (task_id, message_id, kind, occurred_at) VALUES (@task, @message, @kind, @at)",
        new { task, message = Guid.NewGuid().ToString(), kind, at = at.ToString("O") });

    private Task UsageAsync(string task, string message, long? cost) => ExecuteAsync(
        """
        INSERT INTO message_usage (task_id, message_id, at, worker_id, model, input_tokens, cache_creation_tokens, cache_read_tokens, output_tokens, cost_micro_usd)
        VALUES (@task, @message, '', 'w1', 'model', 1, 10, 100, 1000, @cost)
        """,
        new { task, message, cost });

    private async Task<string> TaskAsync(string title, string status, params string[] events)
    {
        var task = await _tasks.CreateAsync("app", title, "", Ct);
        await ExecuteAsync("UPDATE tasks SET status = @status WHERE id = @Id", new { status, task.Id });
        foreach (var summary in events)
        {
            await ExecuteAsync(
                "INSERT INTO task_events (task_id, message_id, kind, summary, occurred_at) VALUES (@Id, @message, 'AgentMessage', @summary, '')",
                new { task.Id, message = Guid.NewGuid().ToString(), summary });
        }

        return task.Id;
    }

    private async Task ExecuteAsync(string sql, object parameters)
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        await connection.ExecuteAsync(sql, parameters);
    }
}
