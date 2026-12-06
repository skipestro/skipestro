using AgentSwarm.Contracts;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Tests;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

/// <summary>How a task's branches are named when it is created, and what the worker is told.</summary>
public sealed class TaskBranchTests : IAsyncLifetime
{
    private readonly MasterOptions _options = new()
    {
        BranchTemplate = "agent/{issue}-{slug}",
        Repositories =
        {
            ["app"] = new CatalogRepository { Url = "ssh://forge/app.git", BranchTemplate = "feature/{shortId}-{slug}" },
            ["lib"] = new CatalogRepository { Url = "ssh://forge/lib.git" },
        },
    };

    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;
    private TaskCreation _creation = null!;
    private Scheduler _scheduler = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var options = Options.Create(_options);
        _tasks = new TaskStore(_db.Database, TimeProvider.System, options);
        _creation = new TaskCreation(_tasks, options);
        _scheduler = new Scheduler(_db.Database, new Outbox("master", TimeProvider.System), new FakeForges([]), options, TimeProvider.System, NullLogger<Scheduler>.Instance);
        var registry = new WorkerRegistry(_db.Database, options, TimeProvider.System);
        await registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app", "lib"], AgentAuth.ApiKey), Ct);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Branch_is_named_by_the_repositorys_template_and_sent_to_the_worker()
    {
        var task = await CreateAsync(new CreateTaskRequest("app", "Retry the push", ""));

        var branch = $"feature/{task.Id[..8]}-retry-the-push";
        Assert.Equal(branch, Assert.Single(await _tasks.GetRepositoriesAsync(task.Id, Ct)).Branch);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(branch, Assert.Single((await AssignedAsync()).Repositories).Branch);
    }

    [Fact]
    public async Task Branch_the_template_cannot_name_is_left_unnamed_with_the_reason()
    {
        var task = await CreateAsync(new CreateTaskRequest("lib", "Retry the push", ""));

        var repository = Assert.Single(await _tasks.GetRepositoriesAsync(task.Id, Ct));
        Assert.Null(repository.Branch);
        Assert.Equal("the template 'agent/{issue}-{slug}' needs {issue}, and the task has no issue", repository.BranchReason);
        var unnamed = Assert.Single(await _tasks.GetEventsAsync(task.Id, Ct));
        Assert.Equal(TaskEvents.BranchUnnamed, unnamed.Kind);
        Assert.Equal($"Branch for 'lib' not named from the template: {repository.BranchReason}", unnamed.Summary);

        await _scheduler.AssignQueuedAsync(Ct);
        Assert.Null(Assert.Single((await AssignedAsync()).Repositories).Branch);
    }

    [Fact]
    public async Task Given_branch_name_is_used_and_refused_once_another_task_has_it()
    {
        var first = await CreateAsync(new CreateTaskRequest("lib", "One", "", Branches: new Dictionary<string, string> { ["lib"] = " fix/push " }));

        Assert.Equal("fix/push", Assert.Single(await _tasks.GetRepositoriesAsync(first.Id, Ct)).Branch);
        var taken = await _creation.CreateAsync(new CreateTaskRequest("lib", "Two", "", Branches: new Dictionary<string, string> { ["lib"] = "Fix/Push" }), Ct);
        Assert.Null(taken.Task);
        Assert.Contains("already the branch of another task in 'lib'", Assert.Single(taken.Errors["branches"]), StringComparison.Ordinal);
        Assert.Single(await _tasks.ListAsync(Ct));
    }

    [Fact]
    public async Task Given_branch_name_git_refuses_is_refused()
    {
        var result = await _creation.CreateAsync(new CreateTaskRequest("lib", "One", "", Branches: new Dictionary<string, string> { ["lib"] = "fix push" }), Ct);

        Assert.Null(result.Task);
        Assert.Equal("Branch for 'lib': 'fix push' is not a valid branch name: it contains a space.", Assert.Single(result.Errors["repository"]));
    }

    [Fact]
    public async Task Branch_the_template_names_like_another_tasks_is_left_unnamed()
    {
        _options.Repositories["app"].BranchTemplate = "fix/{slug}";
        await CreateAsync(new CreateTaskRequest("app", "Retry the push", ""));

        var second = await CreateAsync(new CreateTaskRequest("app", "Retry the PUSH", ""));

        var repository = Assert.Single(await _tasks.GetRepositoriesAsync(second.Id, Ct));
        Assert.Null(repository.Branch);
        Assert.Equal("'fix/retry-the-push' is already the branch of another task in 'app'", repository.BranchReason);
    }

    private async Task<TaskView> CreateAsync(CreateTaskRequest request)
    {
        var result = await _creation.CreateAsync(request, Ct);
        Assert.Empty(result.Errors);
        return result.Task!;
    }

    private async Task<AssignTask> AssignedAsync()
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        var body = await connection.ExecuteScalarAsync<byte[]>("SELECT body FROM outbox ORDER BY rowid LIMIT 1");
        return ProtocolJson.Deserialize<Envelope>(body!).PayloadAs<AssignTask>();
    }
}
