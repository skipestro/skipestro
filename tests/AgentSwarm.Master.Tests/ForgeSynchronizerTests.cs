using AgentSwarm.Contracts;
using AgentSwarm.Master.Events;
using AgentSwarm.Master.Forges;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Tests;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

public sealed class ForgeSynchronizerTests : IAsyncLifetime
{
    private readonly InMemoryForge _forge = new();
    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;
    private WorkerRegistry _registry = null!;
    private Scheduler _scheduler = null!;
    private InboxProcessor _inbox = null!;
    private WorkerEventApplier _events = null!;
    private ForgeSynchronizer _sync = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var options = Options.Create(new MasterOptions
        {
            Repositories = { ["app"] = new CatalogRepository { Url = "ssh://forge/team/app.git", BaseBranch = "main", Forge = "forge", Project = "team/app" } },
        });
        var outbox = new Outbox("master", TimeProvider.System);
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
        _registry = new WorkerRegistry(_db.Database, TimeProvider.System);
        _scheduler = new Scheduler(_db.Database, outbox, options, TimeProvider.System, NullLogger<Scheduler>.Instance);
        _inbox = new InboxProcessor(_db.Database, new Inbox(TimeProvider.System), outbox);
        _events = new WorkerEventApplier(TimeProvider.System, NullLogger<WorkerEventApplier>.Instance);
        _sync = new ForgeSynchronizer(
            _db.Database,
            outbox,
            new SingleForge(new ForgeRepository("app", options.Value.Repositories["app"], "team/app", _forge, _forge)),
            options,
            TimeProvider.System,
            NullLogger<ForgeSynchronizer>.Instance);
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, 1, ["app"]), Ct);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Ready_issue_becomes_one_task_and_is_claimed()
    {
        _forge.Issues.Add(new FakeIssue(7, "Add a file", "Please.", ["agent:ready", "bug"]));

        await _sync.ImportIssuesAsync(Ct);
        await _sync.SyncIssuesAsync(Ct);
        await _sync.ImportIssuesAsync(Ct);
        await _sync.SyncIssuesAsync(Ct);

        var task = Assert.Single(await _tasks.ListAsync(Ct));
        Assert.Equal("Add a file", task.Title);
        Assert.Equal("Please.\n\nIssue: https://forge/team/app/issues/7", task.Description);
        Assert.Equal(["agent:in-progress", "bug"], _forge.Issues[0].Labels.Order());
        Assert.Single(_forge.Issues[0].Comments);
        Assert.Contains("agent:review", _forge.EnsuredLabels);
    }

    [Fact]
    public async Task Pushed_branch_gets_a_pull_request_that_closes_the_issue()
    {
        var task = await InReviewAsync();

        await _sync.OpenPullRequestsAsync(Ct);
        await _sync.OpenPullRequestsAsync(Ct);
        await _sync.SyncIssuesAsync(Ct);

        var pull = Assert.Single(_forge.Pulls);
        Assert.Equal($"agent/{task.Id}", pull.Head);
        Assert.StartsWith("Closes #7", pull.Body, StringComparison.Ordinal);
        Assert.Equal(pull.Url, Assert.Single(await _tasks.GetChangesAsync(task.Id, Ct)).PullRequestUrl);
        Assert.Equal(["agent:review"], _forge.Issues[0].Labels);
        Assert.Contains(pull.Url, _forge.Issues[0].Comments[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Review_asking_for_changes_continues_the_session_on_its_worker_once()
    {
        var task = await InReviewWithPullRequestAsync();
        _forge.Pulls[0].ChangeRequests.Add(new ChangesRequested(41, "Rename it.", [new ReviewComment("a.txt", 3, "Too long.")]));

        await _sync.CheckPullRequestsAsync(Ct);
        await _sync.CheckPullRequestsAsync(Ct);

        Assert.Equal(SwarmTaskStatus.Assigned, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        var command = Assert.Single(await CommandsAsync(MessageTypes.ContinueTask));
        Assert.Equal(Subjects.WorkerCommands("w1"), command.Subject);
        var message = command.Envelope.PayloadAs<ContinueTask>().Message;
        Assert.Contains("Rename it.", message, StringComparison.Ordinal);
        Assert.Contains("a.txt:3: Too long.", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Review_of_a_task_whose_worker_left_queues_it_with_the_review_in_the_prompt()
    {
        var task = await InReviewWithPullRequestAsync();
        await _registry.RemoveAsync("w1", Ct);
        _forge.Pulls[0].ChangeRequests.Add(new ChangesRequested(41, "Rename it.", []));

        await _sync.CheckPullRequestsAsync(Ct);
        await _registry.RegisterAsync(new RegisterRequest("w2", Protocol.Version, 1, ["app"]), Ct);
        await _scheduler.AssignQueuedAsync(Ct);

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.Assigned, view.Status);
        Assert.Equal("w2", view.WorkerId);
        var assign = (await CommandsAsync(MessageTypes.AssignTask))[^1].Envelope.PayloadAs<AssignTask>();
        Assert.Contains("Rename it.", assign.Description, StringComparison.Ordinal);
        Assert.Null(assign.ResumeSessionId);
    }

    [Fact]
    public async Task Merge_ends_the_task_and_releases_its_working_copy()
    {
        var task = await InReviewWithPullRequestAsync();
        _forge.Pulls[0].State = PullRequestState.Merged;

        await _sync.CheckPullRequestsAsync(Ct);
        await _sync.SyncIssuesAsync(Ct);

        Assert.Equal(SwarmTaskStatus.Done, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Equal(task.Id, Assert.Single(await CommandsAsync(MessageTypes.ReleaseTask)).Envelope.PayloadAs<ReleaseTask>().TaskId);
        Assert.Empty(_forge.Issues[0].Labels);
    }

    [Fact]
    public async Task Pull_request_closed_without_merging_cancels_the_task()
    {
        var task = await InReviewWithPullRequestAsync();
        _forge.Pulls[0].State = PullRequestState.ClosedWithoutMerge;

        await _sync.CheckPullRequestsAsync(Ct);
        await _sync.SyncIssuesAsync(Ct);

        Assert.Equal(SwarmTaskStatus.Cancelled, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Single(await CommandsAsync(MessageTypes.ReleaseTask));
        Assert.Empty(_forge.Issues[0].Labels);
        Assert.Contains("cancelled", _forge.Issues[0].Comments[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_task_is_labelled_and_queued_again_when_the_issue_is_marked_ready()
    {
        var task = await AssignedFromIssueAsync();
        await ResultAsync(task.Id, 1, new TaskResult(task.Id, TaskOutcome.Failed, [], Error: "boom"));
        await _sync.SyncIssuesAsync(Ct);
        Assert.Equal(["agent:failed"], _forge.Issues[0].Labels);
        Assert.Contains("boom", _forge.Issues[0].Comments[^1], StringComparison.Ordinal);

        _forge.Issues[0].Labels = ["agent:ready"];
        await _sync.ImportIssuesAsync(Ct);
        await _sync.SyncIssuesAsync(Ct);

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.Queued, view.Status);
        Assert.Null(view.WorkerId);
        Assert.Equal(["agent:in-progress"], _forge.Issues[0].Labels);
    }

    [Fact]
    public async Task Removing_a_worker_queues_its_running_tasks_and_keeps_those_in_review()
    {
        var running = await AssignedFromIssueAsync();
        var reviewed = await _tasks.CreateAsync("app", "Other", "", Ct);
        await ExecuteAsync("UPDATE tasks SET status = 'InReview', worker_id = 'w1' WHERE id = @id", new { id = reviewed.Id });

        Assert.True(await _registry.RemoveAsync("w1", Ct));

        Assert.Equal(SwarmTaskStatus.Queued, (await _tasks.GetAsync(running.Id, Ct))!.Status);
        var view = (await _tasks.GetAsync(reviewed.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.InReview, view.Status);
        Assert.Null(view.WorkerId);
        Assert.Empty(await _registry.ListAsync(Ct));
        Assert.False(await _registry.RemoveAsync("w1", Ct));
    }

    private async Task<TaskView> AssignedFromIssueAsync()
    {
        _forge.Issues.Add(new FakeIssue(7, "Add a file", "", ["agent:ready"]));
        await _sync.ImportIssuesAsync(Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        return Assert.Single(await _tasks.ListAsync(Ct));
    }

    private async Task<TaskView> InReviewAsync()
    {
        var task = await AssignedFromIssueAsync();
        await ResultAsync(task.Id, 1, new TaskResult(task.Id, TaskOutcome.Succeeded, [new RepositoryChange("app", $"agent/{task.Id}", "abc")], "s-1"));
        return task;
    }

    private async Task<TaskView> InReviewWithPullRequestAsync()
    {
        var task = await InReviewAsync();
        await _sync.OpenPullRequestsAsync(Ct);
        return task;
    }

    private Task<InboxDecision> ResultAsync(string taskId, long seq, TaskResult result) =>
        _inbox.ProcessAsync(
            new Envelope(Guid.NewGuid(), "w1", taskId, seq, MessageTypes.TaskResult, Protocol.Version, DateTimeOffset.UtcNow, ProtocolJson.ToElement(result)),
            _events.HandleAsync,
            Ct);

    private async Task ExecuteAsync(string sql, object parameters)
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<List<(string Subject, Envelope Envelope)>> CommandsAsync(string type)
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        var rows = await connection.QueryAsync<(string Subject, byte[] Body)>("SELECT subject, body FROM outbox ORDER BY rowid");
        return rows.Select(r => (r.Subject, ProtocolJson.Deserialize<Envelope>(r.Body))).Where(r => r.Item2.Type == type).ToList();
    }

    private sealed class SingleForge(ForgeRepository repository) : IForgeRegistry
    {
        public IReadOnlyList<ForgeRepository> Repositories => [repository];

        public ForgeRepository? Find(string name) => name == repository.Name ? repository : null;
    }

    private sealed class FakeIssue(long number, string title, string body, List<string> labels)
    {
        public long Number { get; } = number;
        public string Title { get; } = title;
        public string Body { get; } = body;
        public List<string> Labels { get; set; } = labels;
        public List<string> Comments { get; } = [];
    }

    private sealed class FakePull(long number, string head, string body)
    {
        public long Number { get; } = number;
        public string Head { get; } = head;
        public string Body { get; } = body;
        public string Url => $"https://forge/team/app/pulls/{Number}";
        public PullRequestState State { get; set; } = PullRequestState.Open;
        public List<ChangesRequested> ChangeRequests { get; } = [];
    }

    /// <summary>A forge in memory: issues with labels and comments, pull requests with states and reviews.</summary>
    private sealed class InMemoryForge : ITaskSource, IForge
    {
        public List<FakeIssue> Issues { get; } = [];
        public List<FakePull> Pulls { get; } = [];
        public HashSet<string> EnsuredLabels { get; } = [];

        public Task EnsureLabelsAsync(string project, IReadOnlyList<string> labels, CancellationToken cancellationToken)
        {
            EnsuredLabels.UnionWith(labels);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SourceIssue>> FetchReadyAsync(string project, string readyLabel, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SourceIssue>>(Issues
                .Where(i => i.Labels.Contains(readyLabel))
                .Select(i => new SourceIssue(i.Number, i.Title, i.Body, $"https://forge/{project}/issues/{i.Number}"))
                .ToList());

        public Task SetAgentLabelAsync(string project, long issue, string? label, IReadOnlyList<string> agentLabels, CancellationToken cancellationToken)
        {
            var found = Issues.Single(i => i.Number == issue);
            found.Labels = [.. found.Labels.Where(l => !agentLabels.Contains(l)), .. label is null ? Array.Empty<string>() : [label]];
            return Task.CompletedTask;
        }

        public Task CommentAsync(string project, long issue, string body, CancellationToken cancellationToken)
        {
            Issues.Single(i => i.Number == issue).Comments.Add(body);
            return Task.CompletedTask;
        }

        public Task<PullRequest> FindOrCreatePullRequestAsync(string project, string head, string baseBranch, string title, string body, CancellationToken cancellationToken)
        {
            var pull = Pulls.FirstOrDefault(p => p.Head == head);
            if (pull is null)
            {
                pull = new FakePull(Pulls.Count + 100, head, body);
                Pulls.Add(pull);
            }

            return Task.FromResult(new PullRequest(pull.Number, pull.Url));
        }

        public Task<PullRequestStatus> GetPullRequestAsync(string project, long number, CancellationToken cancellationToken)
        {
            var pull = Pulls.Single(p => p.Number == number);
            return Task.FromResult(new PullRequestStatus(pull.State, [.. pull.ChangeRequests]));
        }
    }
}
