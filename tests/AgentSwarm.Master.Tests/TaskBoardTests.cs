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
        _board = new TaskBoard(_db.Database, new TaskAttention(_db.Database, Options.Create(new MasterOptions()), TimeProvider.System), TimeProvider.System);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Cards_say_which_tasks_wait_for_a_person_and_why()
    {
        await _tasks.CreateDraftAsync("app", "Draft", "", null, null, null, Ct);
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
    public async Task Only_the_latest_ended_tasks_are_kept_with_their_pull_requests()
    {
        for (var i = 0; i < TaskBoard.EndedTasks + 2; i++)
        {
            var id = await TaskAsync($"Done {i}", SwarmTaskStatus.Done);
            await ExecuteAsync("UPDATE tasks SET updated_at = @at WHERE id = @id", new { id, at = DateTimeOffset.UtcNow.AddHours(-i).ToString("O") });
            await ExecuteAsync("INSERT INTO task_changes (task_id, repository, branch, commit_sha, updated_at, pr_url) VALUES (@id, 'app', 'b', 'c', '', 'https://forge/1')", new { id });
        }

        var old = await TaskAsync("Failed long ago", SwarmTaskStatus.Failed);
        await ExecuteAsync("UPDATE tasks SET updated_at = '2020-01-01T00:00:00.0000000+00:00' WHERE id = @old", new { old });

        var cards = await _board.ListAsync(Ct);

        Assert.Equal(Enumerable.Range(0, TaskBoard.EndedTasks).Select(i => $"Done {i}"), cards.Select(c => c.Title));
        Assert.Equal(["https://forge/1"], cards[0].PullRequests);
    }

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
