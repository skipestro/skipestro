using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Master.Catalog;
using Skipestro.Master.Scheduling;
using Skipestro.Master.Tasks;
using Skipestro.Master.Workers;
using Skipestro.Messaging;
using Skipestro.Messaging.Tests;

namespace Skipestro.Master.Tests;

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
        _scheduler = new Scheduler(_db.Database, new Outbox("master", TimeProvider.System), new FakeCatalog(_options), Options.Create(_options), TimeProvider.System, NullLogger<Scheduler>.Instance);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public void Task_on_a_workspace_gets_the_root_and_all_members()
    {
        var (target, errors) = TaskTargets.Resolve(CatalogContent.Of(_options), null, "shop");

        Assert.Empty(errors);
        Assert.Equal("shop", target!.Workspace);
        Assert.Equal(
            [
                new TargetRepository("root", ""), new TargetRepository("backend", "backend"),
                new TargetRepository("deploy", "ops/deploy"), new TargetRepository("frontend", "frontend"),
            ],
            target.Repositories);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("deploy")]
    [InlineData("site")]
    public void Task_on_a_repository_has_it_alone_whatever_workspaces_it_is_in(string repository)
    {
        var (target, _) = TaskTargets.Resolve(CatalogContent.Of(_options), repository);

        Assert.Null(target!.Workspace);
        Assert.Equal([new TargetRepository(repository, "")], target.Repositories);
    }

    [Fact]
    public void Base_branch_can_be_set_per_repository_of_the_task()
    {
        var (target, _) = TaskTargets.Resolve(CatalogContent.Of(_options), null, "shop", new Dictionary<string, string> { ["backend"] = "feature/x" });

        Assert.Equal("feature/x", target!.Repositories.Single(r => r.Repository == "backend").BaseBranch);
        Assert.Null(target.Repositories.Single(r => r.Repository == "root").BaseBranch);
    }

    [Theory]
    [InlineData("nope", null, "not in the catalog")]
    [InlineData(null, "nope", "not in the catalog")]
    [InlineData(null, " ", "Name a repository or a workspace")]
    [InlineData("root", "shop", "not on both")]
    public void Request_that_does_not_fit_the_catalog_is_refused(string? repository, string? workspace, string error) =>
        Assert.Contains(error, Assert.Single(TaskTargets.Resolve(CatalogContent.Of(_options), repository, workspace).Errors), StringComparison.Ordinal);

    [Fact]
    public void Base_branch_of_a_repository_the_task_has_not_is_refused() =>
        Assert.Contains(
            "not part of this task",
            Assert.Single(TaskTargets.Resolve(CatalogContent.Of(_options), "deploy", null, new Dictionary<string, string> { ["backend"] = "x" }).Errors),
            StringComparison.Ordinal);

    [Fact]
    public void Catalog_with_dangling_workspace_references_is_refused()
    {
        var options = Catalog();
        options.Workspaces["shop"].Members["ghost"] = "../ghost";

        var errors = CatalogRules.Errors(CatalogContent.Of(options), []);

        Assert.Contains(errors, f => f.Contains("member 'ghost' is not in the catalog", StringComparison.Ordinal));
        Assert.Contains(errors, f => f.Contains("relative folder inside the root", StringComparison.Ordinal));
        Assert.Empty(CatalogRules.Errors(CatalogContent.Of(Catalog()), []));
    }

    [Fact]
    public async Task Workspace_task_goes_to_a_worker_allowed_that_workspace_with_the_layout_in_the_prompt()
    {
        await RegisterAsync("each-alone", ["root", "backend", "frontend", "deploy"], []);
        await RegisterAsync("other", [], ["another"]);
        var task = await CreateAsync("shop", "Add a page", "Show the orders.");
        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));

        await RegisterAsync("allowed", [], ["shop"]);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));

        Assert.Equal("allowed", (await _tasks.GetAsync(task.Id, Ct))!.WorkerId);
        var assign = Assert.Single(await AllAssignedAsync());
        Assert.Equal(
            [
                new TaskRepository("root", "ssh://forge/root.git", "main", Branch: $"agent/{task.Id}"),
                new TaskRepository("backend", "ssh://forge/backend.git", "develop", $"agent/{task.Id}", "backend"),
                new TaskRepository("frontend", "ssh://forge/frontend.git", "main", $"agent/{task.Id}", "frontend"),
                new TaskRepository("deploy", "ssh://forge/deploy.git", "main", $"agent/{task.Id}", "ops/deploy"),
            ],
            assign.Repositories);
        Assert.StartsWith("Show the orders.\n\nThis task runs in the shop workspace.", assign.Description, StringComparison.Ordinal);
        Assert.Contains("- `frontend/` (frontend)", assign.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Worker_allowed_a_workspace_gets_no_task_on_one_of_its_repositories_alone()
    {
        await RegisterAsync("w1", [], ["shop"]);
        await _tasks.CreateAsync("backend", "Fix", "", Ct);

        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));
        var attention = new TaskAttention(_db.Database, new FakeCatalog(_options), Options.Create(_options), TimeProvider.System);
        Assert.Contains("serves backend", Assert.Single(await attention.ListAsync(Ct)).Reason, StringComparison.Ordinal);

        await RegisterAsync("w1", ["backend"], ["shop"]);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(["shop"], Assert.Single(await _registry.ListAsync(Ct)).Workspaces);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Worker_limited_to_nothing_takes_tasks_on_repositories_and_workspaces(bool workspace)
    {
        await RegisterAsync("any", [], []);
        var task = workspace ? await CreateAsync("shop", "Add a page", "") : await _tasks.CreateAsync("backend", "Fix", "", Ct);

        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal("any", (await _tasks.GetAsync(task.Id, Ct))!.WorkerId);
    }

    [Fact]
    public void Task_in_a_workspace_needs_what_the_workspace_and_its_repositories_require()
    {
        _options.Workspaces["shop"].Requires.Add("docker");
        _options.Repositories["backend"].Requires.AddRange(["dotnet-sdk", "docker"]);
        _options.Repositories["frontend"].Requires.Add("node");

        Assert.Equal(["docker", "dotnet-sdk"], CatalogContent.Of(_options).RequiredComponents("shop", ["root", "backend"]));
        Assert.Equal(["node"], CatalogContent.Of(_options).RequiredComponents(null, ["frontend"]));
    }

    [Theory]
    [InlineData("Docker")]
    [InlineData("my tool")]
    [InlineData("")]
    public void Catalog_that_requires_what_no_component_can_be_called_is_refused(string name)
    {
        _options.Workspaces["shop"].Requires.Add(name);
        _options.Repositories["site"].Requires.Add(name);

        var failures = CatalogRules.Errors(CatalogContent.Of(_options), []);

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
            await RegisterAsync(worker, ["deploy"], ["shop"]);
        }

        var workspace = await CreateAsync("shop", "Add a page", "");
        var named = await CreateAsync("shop", "Rename a page", "", model: "haiku");
        var single = await _tasks.CreateAsync("deploy", "Bump a version", "", Ct);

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

    private Task<RegisterReply> RegisterAsync(string id, string[] repositories, string[] workspaces) =>
        _registry.RegisterAsync(new RegisterRequest(id, Protocol.Version, repositories, [WorkerComponent.Agent("claude")], Workspaces: workspaces), Ct);

    private Task<TaskView> CreateAsync(string workspace, string title, string description, string? model = null)
    {
        var target = TaskTargets.Resolve(CatalogContent.Of(_options), null, workspace).Target!;
        return _tasks.CreateAsync(target.Top, title, description, Ct, target, model);
    }

    private static MasterOptions Catalog() => new()
    {
        Repositories =
        {
            ["root"] = new CatalogRepository { Url = "ssh://forge/root.git" },
            ["backend"] = new CatalogRepository { Url = "ssh://forge/backend.git", BaseBranch = "develop" },
            ["frontend"] = new CatalogRepository { Url = "ssh://forge/frontend.git" },
            ["deploy"] = new CatalogRepository { Url = "ssh://forge/deploy.git" },
            ["site"] = new CatalogRepository { Url = "ssh://forge/site.git" },
        },
        Workspaces =
        {
            ["shop"] = new CatalogWorkspace
            {
                Root = "root",
                Members = { ["backend"] = "backend", ["frontend"] = "frontend", ["deploy"] = "ops/deploy" },
            },
        },
    };
}
