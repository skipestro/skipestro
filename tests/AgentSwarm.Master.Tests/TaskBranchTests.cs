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
    private TaskQuestions _questions = null!;
    private WorkerRegistry _registry = null!;
    private Scheduler _scheduler = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var options = Options.Create(_options);
        var outbox = new Outbox("master", TimeProvider.System);
        _tasks = new TaskStore(_db.Database, TimeProvider.System, options);
        _creation = new TaskCreation(_tasks, options);
        _questions = new TaskQuestions(_db.Database, outbox, TimeProvider.System);
        _scheduler = new Scheduler(_db.Database, outbox, new FakeForges([]), options, TimeProvider.System, NullLogger<Scheduler>.Instance);
        _registry = new WorkerRegistry(_db.Database, options, TimeProvider.System);
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app", "lib"], AgentAuth.ApiKey), Ct);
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

    [Fact]
    public async Task Answer_to_a_branch_name_question_names_the_branch_and_tells_the_worker()
    {
        var task = await AwaitingBranchNameAsync();

        var result = await _questions.AnswerAsync(task.Id, [new("branch:lib", ["name-1"], " Fix/Own-Name "), new("depth", ["deep"])], Ct);

        Assert.Equal(AnswerOutcome.Sent, result.Outcome);
        var repository = Assert.Single(await _tasks.GetRepositoriesAsync(task.Id, Ct));
        Assert.Equal(("Fix/Own-Name", null), (repository.Branch, repository.BranchReason));
        var proceed = (await OutboxAsync()).Last().PayloadAs<ContinueTask>();
        Assert.Equal(new Dictionary<string, string> { ["lib"] = "Fix/Own-Name" }, proceed.Branches);
        Assert.Contains("- The task branch in `lib` is named `Fix/Own-Name`; your work is on it.", proceed.Message, StringComparison.Ordinal);
        Assert.Contains("Answer: Deep", proceed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Answer_without_a_name_of_ones_own_takes_the_chosen_proposal()
    {
        var task = await AwaitingBranchNameAsync();

        await _questions.AnswerAsync(task.Id, [new("branch:lib", ["name-2"]), new("depth", ["deep"])], Ct);

        Assert.Equal("lib-retry", Assert.Single(await _tasks.GetRepositoriesAsync(task.Id, Ct)).Branch);
    }

    [Theory]
    [InlineData("name-1", "fix it", "Branch for 'lib': 'fix it' is not a valid branch name: it contains a space.")]
    [InlineData("name-1", null, "Branch for 'lib': 'fix/taken' is already the branch of another task in 'lib'.")]
    public async Task Branch_name_that_is_no_good_is_refused_and_the_task_keeps_waiting(string chosen, string? note, string error)
    {
        await CreateAsync(new CreateTaskRequest("lib", "Other", "", Branches: new Dictionary<string, string> { ["lib"] = "fix/taken" }));
        var task = await AwaitingBranchNameAsync();

        var result = await _questions.AnswerAsync(task.Id, [new("branch:lib", [chosen], note), new("depth", ["deep"])], Ct);

        Assert.Equal(new AnswerResult(AnswerOutcome.Invalid, error), result);
        Assert.Equal(SwarmTaskStatus.AwaitingAnswer, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Null(Assert.Single(await _tasks.GetRepositoriesAsync(task.Id, Ct)).Branch);
    }

    [Fact]
    public async Task Branch_named_while_its_worker_is_gone_goes_to_the_next_worker_with_the_name()
    {
        var task = await AwaitingBranchNameAsync();
        await _registry.RemoveAsync("w1", Ct);

        await _questions.AnswerAsync(task.Id, [new("branch:lib", ["name-1"]), new("depth", ["deep"])], Ct);
        await _registry.RegisterAsync(new RegisterRequest("w2", Protocol.Version, ["app", "lib"], AgentAuth.ApiKey), Ct);
        await _scheduler.AssignQueuedAsync(Ct);

        var assign = (await OutboxAsync()).Last().PayloadAs<AssignTask>();
        Assert.Equal(("fix/taken", null), (assign.Repositories[0].Branch, assign.Repositories[0].BranchReason));
    }

    [Fact]
    public async Task Branch_name_question_for_a_branch_that_has_a_name_is_a_plain_choice()
    {
        var task = await CreateAsync(new CreateTaskRequest("app", "Retry the push", ""));
        await using var connection = await _db.Database.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);

        await TaskQuestions.AddAsync(transaction, task.Id, [BranchQuestion("app")], DateTimeOffset.UtcNow);
        await transaction.CommitAsync(Ct);

        var question = Assert.Single(await _questions.ListAsync(task.Id, Ct));
        Assert.Equal((QuestionKind.Choice, null), (question.Kind, question.Repository));
    }

    private static AgentQuestion BranchQuestion(string repository) => new(
        $"branch:{repository}",
        $"Which name should the task branch in '{repository}' have?",
        [new QuestionOption("name-1", "fix/taken", Recommended: true), new QuestionOption("name-2", $"{repository}-retry")],
        Kind: QuestionKind.BranchName,
        Repository: repository);

    /// <summary>A task on lib, which its template cannot name, whose agent proposed names and asked one more question.</summary>
    private async Task<TaskView> AwaitingBranchNameAsync()
    {
        var task = await CreateAsync(new CreateTaskRequest("lib", "Retry the push", ""));
        await _scheduler.AssignQueuedAsync(Ct);
        await using var connection = await _db.Database.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await TaskQuestions.AddAsync(
            transaction,
            task.Id,
            [BranchQuestion("lib"), new AgentQuestion("depth", "How deep?", [new QuestionOption("deep", "Deep", Recommended: true), new QuestionOption("flat", "Flat")])],
            DateTimeOffset.UtcNow);
        await connection.ExecuteAsync("UPDATE tasks SET status = @awaiting WHERE id = @id", new { awaiting = SwarmTaskStatus.AwaitingAnswer, id = task.Id }, transaction);
        await transaction.CommitAsync(Ct);
        Assert.Equal(QuestionKind.BranchName, (await _questions.ListAsync(task.Id, Ct))[0].Kind);
        return task;
    }

    private async Task<List<Envelope>> OutboxAsync()
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        var bodies = await connection.QueryAsync<byte[]>("SELECT body FROM outbox ORDER BY rowid");
        return bodies.Select(b => ProtocolJson.Deserialize<Envelope>(b)).ToList();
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
