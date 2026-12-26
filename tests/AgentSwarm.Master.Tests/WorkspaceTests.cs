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

/// <summary>Workspaces in the catalog: what a task's working copy holds and how it is assigned.</summary>
public sealed class WorkspaceTests : IAsyncLifetime
{
    private readonly MasterOptions _options = Catalog();
    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;
    private WorkerRegistry _registry = null!;
    private Scheduler _scheduler = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
        _registry = new WorkerRegistry(_db.Database, Options.Create(_options), TimeProvider.System);
        _scheduler = new Scheduler(_db.Database, new Outbox("master", TimeProvider.System), new FakeForges([]), Options.Create(_options), TimeProvider.System, NullLogger<Scheduler>.Instance);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public void Task_in_the_root_without_members_gets_the_defaults_and_what_their_tests_need()
    {
        var (target, errors) = TaskTargets.Resolve(_options, "root");

        Assert.Empty(errors);
        Assert.Equal("shop", target!.Workspace);
        Assert.Equal(
            [new TargetRepository("root", ""), new TargetRepository("backend", "backend"), new TargetRepository("frontend", "frontend")],
            target.Repositories);
    }

    [Fact]
    public void Task_in_the_root_with_members_gets_only_those()
    {
        var (target, _) = TaskTargets.Resolve(_options, "root", ["deploy"]);

        Assert.Equal(["root", "deploy"], target!.Repositories.Select(r => r.Repository));
    }

    [Fact]
    public void Task_in_a_member_runs_in_its_home_workspace()
    {
        var (target, _) = TaskTargets.Resolve(_options, "deploy");

        Assert.Equal("shop", target!.Workspace);
        Assert.Equal([new TargetRepository("root", ""), new TargetRepository("deploy", "ops/deploy")], target.Repositories);
    }

    [Fact]
    public void Member_without_a_home_workspace_is_worked_on_alone()
    {
        var (target, _) = TaskTargets.Resolve(_options, "frontend");

        Assert.Null(target!.Workspace);
        Assert.Equal([new TargetRepository("frontend", "")], target.Repositories);
    }

    [Fact]
    public void Base_branch_can_be_set_per_repository_of_the_task()
    {
        var (target, _) = TaskTargets.Resolve(_options, "root", ["backend"], new Dictionary<string, string> { ["backend"] = "feature/x" });

        Assert.Equal("feature/x", target!.Repositories.Single(r => r.Repository == "backend").BaseBranch);
        Assert.Null(target.Repositories.Single(r => r.Repository == "root").BaseBranch);
    }

    [Fact]
    public void Request_that_does_not_fit_the_catalog_is_refused()
    {
        Assert.Contains("not in the catalog", Assert.Single(TaskTargets.Resolve(_options, "nope").Errors), StringComparison.Ordinal);
        Assert.Contains("not a member", Assert.Single(TaskTargets.Resolve(_options, "root", ["nope"]).Errors), StringComparison.Ordinal);
        Assert.Contains("no members", Assert.Single(TaskTargets.Resolve(_options, "site", ["backend"]).Errors), StringComparison.Ordinal);
        Assert.Contains("not part of this task", Assert.Single(TaskTargets.Resolve(_options, "deploy", null, new Dictionary<string, string> { ["backend"] = "x" }).Errors), StringComparison.Ordinal);
    }

    [Fact]
    public void Catalog_with_dangling_workspace_references_is_refused()
    {
        var options = Catalog();
        options.Workspaces["shop"].Members["ghost"] = "../ghost";
        options.Workspaces["shop"].DefaultMembers.Add("site");
        options.Repositories["site"].Workspace = "shop";

        var result = new CatalogValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("member 'ghost' is not in the catalog", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("relative folder inside the root", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("default member 'site'", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("neither the root nor a member", StringComparison.Ordinal));
        Assert.True(new CatalogValidator().Validate(null, Catalog()).Succeeded);
    }

    [Fact]
    public async Task Workspace_task_goes_to_a_worker_serving_all_its_repositories_with_the_layout_in_the_prompt()
    {
        await _registry.RegisterAsync(new RegisterRequest("partial", Protocol.Version, ["root", "backend"], [WorkerComponent.Agent("claude")]), Ct);
        await _registry.RegisterAsync(new RegisterRequest("full", Protocol.Version, ["root", "backend", "frontend", "deploy"], [WorkerComponent.Agent("claude")]), Ct);
        var task = await _tasks.CreateAsync("root", "Add a page", "Show the orders.", Ct, TaskTargets.Resolve(_options, "root").Target);

        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));

        Assert.Equal("full", (await _tasks.GetAsync(task.Id, Ct))!.WorkerId);
        var assign = await AssignedAsync();
        Assert.Equal(
            [
                new TaskRepository("root", "ssh://forge/root.git", "main", Branch: $"agent/{task.Id}"),
                new TaskRepository("backend", "ssh://forge/backend.git", "develop", $"agent/{task.Id}", "backend"),
                new TaskRepository("frontend", "ssh://forge/frontend.git", "main", $"agent/{task.Id}", "frontend"),
            ],
            assign.Repositories);
        Assert.StartsWith("Show the orders.\n\nThis task runs in the shop workspace.", assign.Description, StringComparison.Ordinal);
        Assert.Contains("- `frontend/` (frontend)", assign.Description, StringComparison.Ordinal);
        Assert.Contains("do not build, run or change them: deploy.", assign.Description, StringComparison.Ordinal);
        Assert.Equal(["backend", "frontend", "root"], (await _tasks.GetRepositoriesAsync(task.Id, Ct)).Select(r => r.Repository).Order());
    }

    [Fact]
    public void Task_in_a_workspace_needs_what_the_workspace_and_its_repositories_require()
    {
        _options.Workspaces["shop"].Requires.Add("docker");
        _options.Repositories["backend"].Requires.AddRange(["dotnet-sdk", "docker"]);
        _options.Repositories["frontend"].Requires.Add("node");

        Assert.Equal(["docker", "dotnet-sdk"], _options.RequiredComponents("shop", ["root", "backend"]));
        Assert.Equal(["node"], _options.RequiredComponents(null, ["frontend"]));
    }

    [Theory]
    [InlineData("Docker")]
    [InlineData("my tool")]
    [InlineData("")]
    public void Catalog_that_requires_what_no_component_can_be_called_is_refused(string name)
    {
        _options.Workspaces["shop"].Requires.Add(name);
        _options.Repositories["site"].Requires.Add(name);

        var failures = new CatalogValidator().Validate(null, _options).Failures!.ToList();

        Assert.Equal(2, failures.Count);
        Assert.All(failures, f => Assert.Contains($"'{name}' cannot be the name of a component", f, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Task_across_a_workspace_runs_on_the_workspace_model_unless_it_names_one()
    {
        _options.DefaultModel = "sonnet";
        _options.WorkspaceModel = "opus";
        foreach (var worker in new[] { "full-1", "full-2", "full-3" })
        {
            await _registry.RegisterAsync(new RegisterRequest(worker, Protocol.Version, ["root", "backend", "frontend", "deploy"], [WorkerComponent.Agent("claude")]), Ct);
        }

        var workspace = await _tasks.CreateAsync("root", "Add a page", "", Ct, TaskTargets.Resolve(_options, "root").Target);
        var named = await _tasks.CreateAsync("root", "Rename a page", "", Ct, TaskTargets.Resolve(_options, "root").Target, model: "haiku");
        var single = await _tasks.CreateAsync("deploy", "Bump a version", "", Ct, TaskTargets.Resolve(_options, "deploy").Target);

        await _scheduler.AssignQueuedAsync(Ct);

        var models = (await AllAssignedAsync()).ToDictionary(a => a.TaskId, a => a.Model);
        Assert.Equal("opus", models[workspace.Id]);
        Assert.Equal("haiku", models[named.Id]);
        Assert.Equal("sonnet", models[single.Id]);
    }

    private async Task<List<AssignTask>> AllAssignedAsync()
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        var bodies = await connection.QueryAsync<byte[]>("SELECT body FROM outbox ORDER BY rowid");
        return bodies.Select(b => ProtocolJson.Deserialize<Envelope>(b).PayloadAs<AssignTask>()).ToList();
    }

    private async Task<AssignTask> AssignedAsync()
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        var body = await connection.ExecuteScalarAsync<byte[]>("SELECT body FROM outbox ORDER BY rowid LIMIT 1");
        return ProtocolJson.Deserialize<Envelope>(body!).PayloadAs<AssignTask>();
    }

    private static MasterOptions Catalog() => new()
    {
        Repositories =
        {
            ["root"] = new CatalogRepository { Url = "ssh://forge/root.git" },
            ["backend"] = new CatalogRepository { Url = "ssh://forge/backend.git", BaseBranch = "develop" },
            ["frontend"] = new CatalogRepository { Url = "ssh://forge/frontend.git" },
            ["deploy"] = new CatalogRepository { Url = "ssh://forge/deploy.git", Workspace = "shop" },
            ["site"] = new CatalogRepository { Url = "ssh://forge/site.git" },
        },
        Workspaces =
        {
            ["shop"] = new CatalogWorkspace
            {
                Root = "root",
                Members = { ["backend"] = "backend", ["frontend"] = "frontend", ["deploy"] = "ops/deploy" },
                DefaultMembers = { "frontend" },
                TestDependencies = { ["frontend"] = ["backend"] },
            },
        },
    };
}
