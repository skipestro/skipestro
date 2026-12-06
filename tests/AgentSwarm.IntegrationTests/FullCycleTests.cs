using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSwarm.Contracts;
using AgentSwarm.Master;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Tests;
using AgentSwarm.Tests.Shared;
using AgentSwarm.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace AgentSwarm.IntegrationTests;

/// <summary>
/// Runs a master and a worker against a real NATS server, with the fake sidecar in place of the agent,
/// and follows one hand-written task from the API to a commit pushed to its branch on the remote.
/// </summary>
public sealed class FullCycleTests : IAsyncLifetime, IDisposable
{
    private readonly NatsServer _nats = new();
    private readonly TempGitRepository _repo = new();

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public ValueTask DisposeAsync() => _nats.DisposeAsync();

    public void Dispose() => _repo.Dispose();

    [Fact]
    public async Task Hand_written_task_ends_in_review_with_its_branch_pushed()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            Use(builder.Configuration, new()
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_repo.Root, "master.db"),
                ["Master:SchedulerInterval"] = "00:00:00.200",
                ["Master:Repositories:app:Url"] = _repo.RepositoryPath,
                ["Master:Repositories:app:BaseBranch"] = _repo.DefaultBranch,
                // The fake sidecar's response: 1000 input and 300 output tokens make $0.25.
                ["Master:Pricing:fake-model:Input"] = "100",
                ["Master:Pricing:fake-model:Output"] = "500",
            });
        });
        await master.StartAsync(ct);

        var workerSettings = FakeSidecar.Configuration();
        workerSettings["Worker:Id"] = "worker-1";
        workerSettings["Worker:NatsUrl"] = _nats.Url;
        workerSettings["Worker:DatabasePath"] = Path.Combine(_repo.Root, "worker.db");
        workerSettings["Worker:WorkspaceRoot"] = _repo.WorkspaceRoot;
        workerSettings["Worker:Repositories:app:SshKeyPath"] = "";
        workerSettings["Worker:HeartbeatInterval"] = "00:00:00.200";
        using var worker = WorkerApp.Build([], builder => Use(builder.Configuration, workerSettings));
        await worker.StartAsync(ct);

        try
        {
            using var client = master.GetTestClient();

            // The worker's heartbeats reach the master after its registration.
            await WaitUntilAsync(
                async () => await client.GetFromJsonAsync<List<WorkerView>>("/workers", ApiJson, ct) is [{ Online: true, LastSeenAt: { } seen } registered]
                    && seen > registered.RegisteredAt,
                ct);

            var response = await client.PostAsJsonAsync(
                "/tasks",
                new CreateTaskRequest("app", "Add a file", "Write fake-agent.txt.", Model: "haiku"),
                ct);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var created = (await response.Content.ReadFromJsonAsync<TaskView>(ct))!;

            var details = await WaitForStatusAsync(client, created.Id, SwarmTaskStatus.InReview, ct);

            var task = details.Task;
            Assert.Equal("worker-1", task.WorkerId);
            var change = Assert.Single(details.Changes);
            Assert.Equal($"agent/{task.Id}", change.Branch);
            Assert.Equal(_repo.Git("rev-parse", change.Branch), change.CommitSha);
            Assert.Equal("fake-session", task.SessionId);
            Assert.Equal(0.25m, task.CostUsd);
            Assert.Equal(1200, task.InputTokens);
            Assert.Equal(300, task.OutputTokens);
            Assert.Equal(2, task.Turns);
            Assert.Contains("fake-agent.txt", _repo.Git("show", "--name-only", "--format=", change.Branch), StringComparison.Ordinal);
            Assert.Contains(details.Events, e => e.Kind == "Started");
            Assert.Contains(details.Events, e => e.Kind == "ToolUse");
            Assert.Contains(details.Events, e => e.Kind == "Result:Succeeded");
            Assert.Equal("haiku", task.Model);
            Assert.Contains("Working on it as haiku.", details.Events.Select(e => e.Summary));

            // The web UI renders the task on the server before its interactive connection takes over.
            var list = await client.GetStringAsync(new Uri("/ui/tasks", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Contains("Add a file", list, StringComparison.Ordinal);
            Assert.Contains($"ui/task/{task.Id}", list, StringComparison.Ordinal);
            var page = await client.GetStringAsync(new Uri($"/ui/task/{task.Id}", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Contains(change.Branch, page, StringComparison.Ordinal);
            Assert.Contains("$0.25", page, StringComparison.Ordinal);
            var usage = await client.GetStringAsync(new Uri("/ui/usage", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Contains("$0.25", usage, StringComparison.Ordinal);
            Assert.Contains("fake-model", usage, StringComparison.Ordinal);
            var dashboard = await client.GetStringAsync(new Uri("/ui", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Contains("worker-1", dashboard, StringComparison.Ordinal);
            Assert.Contains("API key", dashboard, StringComparison.Ordinal);
            Assert.Contains("Online", dashboard, StringComparison.Ordinal);
            var workerList = await client.GetStringAsync(new Uri("/workers", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Contains("\"agentAuth\":\"ApiKey\"", workerList, StringComparison.Ordinal);

            // The worker reports its build, which the dashboard shows beside the master's own.
            Assert.Contains($"\"version\":\"{NodeVersion.Current}\"", workerList, StringComparison.Ordinal);
            Assert.Contains(System.Text.Encodings.Web.HtmlEncoder.Default.Encode($"v{NodeVersion.Brief(NodeVersion.Current)}"), dashboard, StringComparison.Ordinal);
            Assert.DoesNotContain("version-differs", dashboard, StringComparison.Ordinal);
            var version = await client.GetStringAsync(new Uri("/version", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Equal($"{{\"version\":\"{NodeVersion.Current}\"}}", version);

            // What the installer waits for.
            Assert.Equal("Healthy", await client.GetStringAsync(new Uri("/health", UriKind.Relative), TestContext.Current.CancellationToken));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await master.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Workspace_task_pushes_a_branch_in_the_root_and_in_each_member_it_gets()
    {
        var ct = TestContext.Current.CancellationToken;
        using var api = new TempGitRepository();
        using var web = new TempGitRepository();
        using var docs = new TempGitRepository();

        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            Use(builder.Configuration, new()
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_repo.Root, "master.db"),
                ["Master:SchedulerInterval"] = "00:00:00.200",
                ["Master:Repositories:root:Url"] = _repo.RepositoryPath,
                ["Master:Repositories:root:BaseBranch"] = _repo.DefaultBranch,
                ["Master:Repositories:api:Url"] = api.RepositoryPath,
                ["Master:Repositories:api:BaseBranch"] = api.DefaultBranch,
                ["Master:Repositories:web:Url"] = web.RepositoryPath,
                ["Master:Repositories:web:BaseBranch"] = web.DefaultBranch,
                ["Master:Repositories:docs:Url"] = docs.RepositoryPath,
                ["Master:Repositories:docs:BaseBranch"] = docs.DefaultBranch,
                ["Master:Workspaces:product:Root"] = "root",
                ["Master:Workspaces:product:Members:api"] = "services/api",
                ["Master:Workspaces:product:Members:web"] = "web",
                ["Master:Workspaces:product:Members:docs"] = "docs",
                ["Master:Workspaces:product:DefaultMembers:0"] = "web",
                ["Master:Workspaces:product:TestDependencies:web:0"] = "api",
            });
        });
        await master.StartAsync(ct);

        var workerSettings = FakeSidecar.Configuration();
        workerSettings["Worker:Id"] = "worker-1";
        workerSettings["Worker:NatsUrl"] = _nats.Url;
        workerSettings["Worker:DatabasePath"] = Path.Combine(_repo.Root, "worker.db");
        workerSettings["Worker:WorkspaceRoot"] = _repo.WorkspaceRoot;
        foreach (var name in new[] { "root", "api", "web", "docs" })
        {
            workerSettings[$"Worker:Repositories:{name}:SshKeyPath"] = "";
        }

        using var worker = WorkerApp.Build([], builder => Use(builder.Configuration, workerSettings));
        await worker.StartAsync(ct);

        try
        {
            using var client = master.GetTestClient();
            var response = await client.PostAsJsonAsync("/tasks", new CreateTaskRequest("root", "Add a page", "Write fake-agent.txt."), ct);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var created = (await response.Content.ReadFromJsonAsync<TaskView>(ct))!;
            Assert.Equal("product", created.Workspace);

            var details = await WaitForStatusAsync(client, created.Id, SwarmTaskStatus.InReview, ct);

            // The default member, the member its tests need and the root; the docs stay out.
            Assert.Equal(["api", "root", "web"], details.Repositories.Select(r => r.Repository).Order());
            Assert.Equal(["api", "root", "web"], details.Changes.Select(c => c.Repository).Order());
            var branch = $"agent/{created.Id}";
            foreach (var repository in new[] { _repo, api, web })
            {
                Assert.Equal("fake-agent.txt", repository.Git("show", "--name-only", "--format=", branch));
            }

            Assert.Throws<InvalidOperationException>(() => docs.Git("rev-parse", "--verify", branch));
            Assert.Contains("Not checked out for this task", api.Git("show", $"{branch}:fake-agent.txt"), StringComparison.Ordinal);

            var page = await client.GetStringAsync(new Uri($"/ui/task/{created.Id}", UriKind.Relative), ct);
            Assert.Contains("product", page, StringComparison.Ordinal);
            Assert.Contains("services/api/", page, StringComparison.Ordinal);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await master.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Stopped_task_pushes_nothing_and_cancelling_it_drops_its_working_copy()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            Use(builder.Configuration, new()
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_repo.Root, "master.db"),
                ["Master:SchedulerInterval"] = "00:00:00.200",
                ["Master:Repositories:app:Url"] = _repo.RepositoryPath,
                ["Master:Repositories:app:BaseBranch"] = _repo.DefaultBranch,
            });
        });
        await master.StartAsync(ct);

        var workerSettings = FakeSidecar.Configuration();
        workerSettings["Sidecar:Environment:FAKE_SIDECAR_MODE"] = "hang";
        workerSettings["Worker:Id"] = "worker-1";
        workerSettings["Worker:NatsUrl"] = _nats.Url;
        workerSettings["Worker:DatabasePath"] = Path.Combine(_repo.Root, "worker.db");
        workerSettings["Worker:WorkspaceRoot"] = _repo.WorkspaceRoot;
        workerSettings["Worker:Repositories:app:SshKeyPath"] = "";
        using var worker = WorkerApp.Build([], builder => Use(builder.Configuration, workerSettings));
        await worker.StartAsync(ct);

        try
        {
            using var client = master.GetTestClient();
            var response = await client.PostAsJsonAsync("/tasks", new CreateTaskRequest("app", "Runaway", "Never finish."), ct);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var created = (await response.Content.ReadFromJsonAsync<TaskView>(ct))!;
            var branch = $"agent/{created.Id}";

            await WaitForStatusAsync(client, created.Id, SwarmTaskStatus.Running, ct);

            // Only a stopped task can be continued, queued again or cancelled.
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/tasks/{created.Id}/continue", null, ct)).StatusCode);

            Assert.True((await client.PostAsync($"/tasks/{created.Id}/stop", null, ct)).IsSuccessStatusCode);
            var stopped = await WaitForStatusAsync(client, created.Id, SwarmTaskStatus.Stopped, ct);
            Assert.Empty(stopped.Changes);
            Assert.Throws<InvalidOperationException>(() => _repo.Git("rev-parse", "--verify", branch));

            // Until the worker's cancelled result says the run ended, the master refuses to go on.
            await WaitUntilAsync(async () => (await client.PostAsync($"/tasks/{created.Id}/cancel", null, ct)).IsSuccessStatusCode, ct);
            await WaitForStatusAsync(client, created.Id, SwarmTaskStatus.Cancelled, ct);

            var workingCopy = Path.Combine(_repo.WorkspaceRoot, "tasks", created.Id);
            await WaitUntilAsync(() => Task.FromResult(!Directory.Exists(workingCopy)), ct);
            Assert.Throws<InvalidOperationException>(() => _repo.Git("rev-parse", "--verify", branch));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await master.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Agent_asks_a_person_and_its_session_finishes_the_task_with_the_answers()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            Use(builder.Configuration, new()
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_repo.Root, "master.db"),
                ["Master:SchedulerInterval"] = "00:00:00.200",
                ["Master:Repositories:app:Url"] = _repo.RepositoryPath,
                ["Master:Repositories:app:BaseBranch"] = _repo.DefaultBranch,
            });
        });
        await master.StartAsync(ct);

        var workerSettings = FakeSidecar.Configuration();
        workerSettings["Sidecar:Environment:FAKE_SIDECAR_MODE"] = "questions";
        workerSettings["Worker:Id"] = "worker-1";
        workerSettings["Worker:NatsUrl"] = _nats.Url;
        workerSettings["Worker:DatabasePath"] = Path.Combine(_repo.Root, "worker.db");
        workerSettings["Worker:WorkspaceRoot"] = _repo.WorkspaceRoot;
        workerSettings["Worker:Repositories:app:SshKeyPath"] = "";
        using var worker = WorkerApp.Build([], builder => Use(builder.Configuration, workerSettings));
        await worker.StartAsync(ct);

        try
        {
            using var client = master.GetTestClient();
            var response = await client.PostAsJsonAsync("/tasks", new CreateTaskRequest("app", "Write notes", "Pick a format."), ct);
            var created = (await response.Content.ReadFromJsonAsync<TaskView>(ct))!;
            var branch = $"agent/{created.Id}";

            var waiting = await WaitForStatusAsync(client, created.Id, SwarmTaskStatus.AwaitingAnswer, ct);

            Assert.Equal(["format", "extras"], waiting.Questions.Select(q => q.Id));
            Assert.All(waiting.Questions, q => Assert.True(q.IsOpen));
            Assert.Empty(waiting.Changes);
            Assert.Throws<InvalidOperationException>(() => _repo.Git("rev-parse", "--verify", branch));
            var page = await client.GetStringAsync(new Uri($"/ui/task/{created.Id}", UriKind.Relative), ct);
            Assert.Contains("The agent asks", page, StringComparison.Ordinal);
            Assert.Contains("Which format should the notes use?", page, StringComparison.Ordinal);
            Assert.Contains("Rendered by the forge.", page, StringComparison.Ordinal);
            Assert.Contains("Send answers", page, StringComparison.Ordinal);

            // Answers that do not fit are refused; the task keeps waiting.
            var refused = await client.PostAsJsonAsync($"/tasks/{created.Id}/answers", new AnswerTaskRequest([new("format", ["md", "txt"]), new("extras", [])]), ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

            var answered = await client.PostAsJsonAsync(
                $"/tasks/{created.Id}/answers",
                new AnswerTaskRequest([new("format", ["txt"]), new("extras", ["faq"], "Short ones.")]),
                ct);
            Assert.Equal(HttpStatusCode.OK, answered.StatusCode);

            var done = await WaitForStatusAsync(client, created.Id, SwarmTaskStatus.InReview, ct);

            Assert.Equal("fake-session", done.Task.SessionId);
            var notes = _repo.Git("show", $"{branch}:fake-agent.txt");
            Assert.Contains("Pick a format.", notes, StringComparison.Ordinal);
            Assert.Contains("Answer: Plain text", notes, StringComparison.Ordinal);
            Assert.Contains("Note: Short ones.", notes, StringComparison.Ordinal);
            Assert.Equal(["txt"], done.Questions.Single(q => q.Id == "format").Chosen);
            Assert.Contains(done.Events, e => e.Kind == TaskEvents.Answered);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/tasks/{created.Id}/answers", new AnswerTaskRequest([]), ct)).StatusCode);
            page = await client.GetStringAsync(new Uri($"/ui/task/{created.Id}", UriKind.Relative), ct);
            Assert.DoesNotContain("Send answers", page, StringComparison.Ordinal);
            Assert.Contains("Decisions (2)", page, StringComparison.Ordinal);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await master.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Branch_the_template_cannot_name_is_named_by_a_person_from_the_agents_proposals()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            Use(builder.Configuration, new()
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_repo.Root, "master.db"),
                ["Master:SchedulerInterval"] = "00:00:00.200",
                ["Master:BranchTemplate"] = "agent/{issue}-{slug}",
                ["Master:Repositories:app:Url"] = _repo.RepositoryPath,
                ["Master:Repositories:app:BaseBranch"] = _repo.DefaultBranch,
            });
        });
        await master.StartAsync(ct);

        var workerSettings = FakeSidecar.Configuration();
        workerSettings["Worker:Id"] = "worker-1";
        workerSettings["Worker:NatsUrl"] = _nats.Url;
        workerSettings["Worker:DatabasePath"] = Path.Combine(_repo.Root, "worker.db");
        workerSettings["Worker:WorkspaceRoot"] = _repo.WorkspaceRoot;
        workerSettings["Worker:Repositories:app:SshKeyPath"] = "";
        using var worker = WorkerApp.Build([], builder => Use(builder.Configuration, workerSettings));
        await worker.StartAsync(ct);

        try
        {
            using var client = master.GetTestClient();
            var response = await client.PostAsJsonAsync("/tasks", new CreateTaskRequest("app", "Write notes", "In Markdown."), ct);
            var created = (await response.Content.ReadFromJsonAsync<TaskView>(ct))!;

            var waiting = await WaitForStatusAsync(client, created.Id, SwarmTaskStatus.AwaitingAnswer, ct);

            var unnamed = Assert.Single(waiting.Repositories);
            Assert.Null(unnamed.Branch);
            Assert.Contains("needs {issue}", unnamed.BranchReason, StringComparison.Ordinal);
            var question = Assert.Single(waiting.Questions);
            Assert.Equal((QuestionKind.BranchName, "app"), (question.Kind, question.Repository));
            Assert.Contains(unnamed.BranchReason!, question.Context, StringComparison.Ordinal);
            var page = await client.GetStringAsync(new Uri($"/ui/task/{created.Id}", UriKind.Relative), ct);
            Assert.Contains("branch not named: the template", page, StringComparison.Ordinal);
            Assert.Contains("Your own branch name", page, StringComparison.Ordinal);

            var answered = await client.PostAsJsonAsync($"/tasks/{created.Id}/answers", new AnswerTaskRequest([new(question.Id, ["name-2"])]), ct);
            Assert.Equal(HttpStatusCode.OK, answered.StatusCode);

            var done = await WaitForStatusAsync(client, created.Id, SwarmTaskStatus.InReview, ct);

            Assert.Equal("fake/app-alt", Assert.Single(done.Repositories).Branch);
            Assert.Equal("fake/app-alt", Assert.Single(done.Changes).Branch);
            // The session that proposed the names changed nothing; its next turn did the work, told the name.
            Assert.Contains("is named `fake/app-alt`", _repo.Git("show", "fake/app-alt:fake-agent.txt"), StringComparison.Ordinal);
            Assert.Throws<InvalidOperationException>(() => _repo.Git("rev-parse", "--verify", $"agent/{created.Id}"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await master.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>How the master's API writes its JSON: web defaults, enums by name.</summary>
    private static readonly JsonSerializerOptions ApiJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        while (!await condition())
        {
            await Task.Delay(200, timeout.Token);
        }
    }

    /// <summary>Replaces whatever appsettings.json was copied next to the tests with the given values.</summary>
    private static void Use(ConfigurationManager configuration, Dictionary<string, string?> values)
    {
        configuration.Sources.Clear();
        configuration.AddInMemoryCollection(values);
    }

    private static async Task<TaskDetails> WaitForStatusAsync(
        HttpClient client,
        string id,
        string status,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        TaskDetails? details = null;
        try
        {
            while (true)
            {
                details = await client.GetFromJsonAsync<TaskDetails>($"/tasks/{id}", ApiJson, timeout.Token);
                if (details!.Task.Status == status)
                {
                    return details;
                }

                await Task.Delay(200, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Task {id} did not reach {status}; last seen: {details?.Task.Status} {details?.Task.Error}");
        }
    }
}
