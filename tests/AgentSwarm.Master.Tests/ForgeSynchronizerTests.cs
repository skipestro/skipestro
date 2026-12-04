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
    private readonly Dictionary<string, InMemoryForge> _forges = new()
    {
        ["app"] = new("team/app"),
        ["shop"] = new("team/shop"),
        ["api"] = new("team/api"),
        ["web"] = new("team/web"),
    };

    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;
    private WorkerRegistry _registry = null!;
    private Scheduler _scheduler = null!;
    private InboxProcessor _inbox = null!;
    private WorkerEventApplier _events = null!;
    private ForgeSynchronizer _sync = null!;

    private InMemoryForge _forge => _forges["app"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var options = Options.Create(new MasterOptions
        {
            Workspaces =
            {
                ["shop"] = new CatalogWorkspace { Root = "shop", Members = { ["api"] = "api", ["web"] = "web" }, DefaultMembers = { "web" } },
            },
        });
        foreach (var (name, forge) in _forges)
        {
            options.Value.Repositories[name] = new CatalogRepository { Url = $"ssh://forge/{forge.Project}.git", BaseBranch = "main", Forge = "forge", Project = forge.Project };
        }

        var outbox = new Outbox("master", TimeProvider.System);
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
        _registry = new WorkerRegistry(_db.Database, TimeProvider.System);
        _scheduler = new Scheduler(_db.Database, outbox, options, TimeProvider.System, NullLogger<Scheduler>.Instance);
        _inbox = new InboxProcessor(_db.Database, new Inbox(TimeProvider.System), outbox);
        _events = new WorkerEventApplier(TimeProvider.System, NullLogger<WorkerEventApplier>.Instance);
        _sync = new ForgeSynchronizer(
            _db.Database,
            outbox,
            new FakeForges([.. _forges.Select(f => new ForgeRepository(f.Key, options.Value.Repositories[f.Key], f.Value.Project, f.Value, f.Value))]),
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
        Assert.True(_forge.Issues[0].Closed);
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

    [Fact]
    public async Task Member_labels_of_a_root_issue_pick_the_members_and_stray_ones_are_ignored()
    {
        _forges["shop"].Issues.Add(new FakeIssue(3, "Show totals", "", ["agent:ready", "repo:api", "repo:nope", "bug"]));

        await _sync.ImportIssuesAsync(Ct);

        var task = Assert.Single(await _tasks.ListAsync(Ct));
        Assert.Equal("shop", task.Workspace);
        Assert.Equal(["shop", "api"], (await _tasks.GetRepositoriesAsync(task.Id, Ct)).Select(r => r.Repository));
    }

    [Fact]
    public async Task Pull_requests_of_a_workspace_task_link_the_issue_and_each_other()
    {
        var task = await WorkspaceTaskInReviewAsync();

        await _sync.OpenPullRequestsAsync(Ct);
        await _sync.OpenPullRequestsAsync(Ct);

        var root = Assert.Single(_forges["shop"].Pulls);
        var api = Assert.Single(_forges["api"].Pulls);
        Assert.Equal("release/2", api.Base);
        Assert.StartsWith("Closes #3", root.Body, StringComparison.Ordinal);
        Assert.Contains($"- api: {api.Url}", root.Body, StringComparison.Ordinal);
        Assert.StartsWith("Part of https://forge/team/shop/issues/3", api.Body, StringComparison.Ordinal);
        Assert.Contains($"- shop: {root.Url}", api.Body, StringComparison.Ordinal);
        Assert.Equal(2, (await _tasks.GetChangesAsync(task.Id, Ct)).Count(c => c.PullRequestUrl is not null));
    }

    [Fact]
    public async Task Reviews_on_several_pull_requests_go_back_to_the_session_by_repository()
    {
        var task = await WorkspaceTaskInReviewAsync();
        await _sync.OpenPullRequestsAsync(Ct);
        _forges["api"].Pulls[0].ChangeRequests.Add(new ChangesRequested(5, "Validate the input.", []));
        _forges["shop"].Pulls[0].ChangeRequests.Add(new ChangesRequested(6, "Document it.", []));

        await _sync.CheckPullRequestsAsync(Ct);

        var message = Assert.Single(await CommandsAsync(MessageTypes.ContinueTask)).Envelope.PayloadAs<ContinueTask>().Message;
        Assert.Contains("In api:\n\nValidate the input.", message, StringComparison.Ordinal);
        Assert.Contains("In shop:\n\nDocument it.", message, StringComparison.Ordinal);
        Assert.Equal(SwarmTaskStatus.Assigned, (await _tasks.GetAsync(task.Id, Ct))!.Status);
    }

    [Fact]
    public async Task One_pull_request_closed_unmerged_cancels_the_task_and_names_what_was_merged()
    {
        var task = await WorkspaceTaskInReviewAsync();
        await _sync.OpenPullRequestsAsync(Ct);
        await _sync.SyncIssuesAsync(Ct);
        _forges["shop"].Pulls[0].State = PullRequestState.Merged;
        _forges["api"].Pulls[0].State = PullRequestState.ClosedWithoutMerge;

        await _sync.CheckPullRequestsAsync(Ct);
        await _sync.SyncIssuesAsync(Ct);

        Assert.Equal(SwarmTaskStatus.Cancelled, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        var issue = _forges["shop"].Issues[0];
        Assert.Equal("The task is cancelled. Closed without merging: api. Already merged: shop.", issue.Comments[^1]);
        Assert.False(issue.Closed);
    }

    private async Task<TaskView> WorkspaceTaskInReviewAsync()
    {
        _forges["shop"].Issues.Add(new FakeIssue(3, "Show totals", "", ["agent:ready", "repo:api"]));
        await _sync.ImportIssuesAsync(Ct);
        var task = Assert.Single(await _tasks.ListAsync(Ct));
        await ExecuteAsync("UPDATE task_repositories SET base_branch = 'release/2' WHERE task_id = @id AND repository = 'api'", new { id = task.Id });
        await _registry.RegisterAsync(new RegisterRequest("w2", Protocol.Version, 1, ["shop", "api", "web"]), Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        await _inbox.ProcessAsync(
            new Envelope(Guid.NewGuid(), "w2", task.Id, 1, MessageTypes.TaskResult, Protocol.Version, DateTimeOffset.UtcNow, ProtocolJson.ToElement(
                new TaskResult(task.Id, TaskOutcome.Succeeded, [new RepositoryChange("shop", $"agent/{task.Id}", "a1"), new RepositoryChange("api", $"agent/{task.Id}", "b2")], "s-1"))),
            _events.HandleAsync,
            Ct);
        Assert.Equal(SwarmTaskStatus.InReview, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        return task;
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

    private sealed class FakeForges(IReadOnlyList<ForgeRepository> repositories) : IForgeRegistry
    {
        public IReadOnlyList<ForgeRepository> Repositories => repositories;

        public ForgeRepository? Find(string name) => repositories.FirstOrDefault(r => r.Name == name);
    }

    private sealed class FakeIssue(long number, string title, string body, List<string> labels)
    {
        public long Number { get; } = number;
        public string Title { get; } = title;
        public string Body { get; } = body;
        public List<string> Labels { get; set; } = labels;
        public List<string> Comments { get; } = [];
        public bool Closed { get; set; }
    }

    private sealed class FakePull(string project, long number, string head, string baseBranch, string body)
    {
        public long Number { get; } = number;
        public string Head { get; } = head;
        public string Base { get; } = baseBranch;
        public string Body { get; set; } = body;
        public string Url => $"https://forge/{project}/pulls/{Number}";
        public PullRequestState State { get; set; } = PullRequestState.Open;
        public List<ChangesRequested> ChangeRequests { get; } = [];
    }

    /// <summary>One project of a forge in memory: issues with labels and comments, pull requests with states and reviews.</summary>
    private sealed class InMemoryForge(string project) : ITaskSource, IForge
    {
        public string Project { get; } = project;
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
                .Select(i => new SourceIssue(i.Number, i.Title, i.Body, $"https://forge/{project}/issues/{i.Number}", [.. i.Labels]))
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
                pull = new FakePull(project, Pulls.Count + 100, head, baseBranch, body);
                Pulls.Add(pull);
            }

            return Task.FromResult(new PullRequest(pull.Number, pull.Url));
        }

        public Task<PullRequestStatus> GetPullRequestAsync(string project, long number, CancellationToken cancellationToken)
        {
            var pull = Pulls.Single(p => p.Number == number);
            return Task.FromResult(new PullRequestStatus(pull.State, [.. pull.ChangeRequests]));
        }

        public Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken)
        {
            Pulls.Single(p => p.Number == number).Body = body;
            return Task.CompletedTask;
        }

        public Task CloseIssueAsync(string project, long issue, CancellationToken cancellationToken)
        {
            Issues.Single(i => i.Number == issue).Closed = true;
            return Task.CompletedTask;
        }
    }
}
