using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Skipestro.Contracts;
using Skipestro.Master;
using Skipestro.Master.Tasks;
using Skipestro.Master.Workers;
using Skipestro.Messaging;
using Skipestro.Messaging.Tests;
using Skipestro.Tests.Shared;
using Skipestro.Worker;

namespace Skipestro.IntegrationTests;

/// <summary>
/// Runs a master and a worker against a real NATS server, with a fake herdr-core in place of the agent,
/// and follows one hand-written task from the API to a commit pushed to its branch on the remote.
/// </summary>
[Trait("Needs", "Docker")]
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
                // The fake session's response: 1000 input and 300 output tokens make $0.25.
                ["Master:Pricing:fake-model:Input"] = "100",
                ["Master:Pricing:fake-model:Output"] = "500",
            });
        });
        await master.StartAsync(ct);

        var workerSettings = FakeHc.Configuration(_repo.Root);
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
            using var client = master.GetApiClient();

            // The worker's heartbeats reach the master after its registration.
            await WaitUntilAsync(
                async () => await client.GetFromJsonAsync<List<WorkerView>>("/workers", ApiJson, ct) is [{ Online: true, LastSeenAt: { } seen } registered]
                    && seen > registered.RegisteredAt,
                ct);

            Assert.Equal(["app"], await client.GetFromJsonAsync<List<string>>("/repositories", ct));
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
            Assert.Equal("s-1", task.SessionId);
            Assert.Equal(0.25m, task.CostUsd);
            Assert.Equal(1200, task.InputTokens);
            Assert.Equal(300, task.OutputTokens);
            Assert.Contains("fake-agent.txt", _repo.Git("show", "--name-only", "--format=", change.Branch), StringComparison.Ordinal);
            Assert.Contains(details.Events, e => e.Kind == "Started");
            Assert.Contains(details.Events, e => e.Kind == "ToolUse");
            Assert.Contains(details.Events, e => e.Kind == "Result:Succeeded");
            Assert.Equal(("claude", "haiku"), (task.Agent, task.Model));
            Assert.Contains("Done on haiku.", details.Events.Select(e => e.Summary));
            Assert.Equal("Done on haiku.", details.Report);
            var run = (await client.GetFromJsonAsync<TaskRunView>($"/tasks/{task.Id}/runs/{Assert.Single(details.Runs).Number}", ApiJson, ct))!;
            Assert.Equal(("Done on haiku.", change.CommitSha), (run.Report, Assert.Single(run.Changes).CommitSha));

            // Written to in review, the agent works again once told that it may.
            var chat = (await client.GetFromJsonAsync<ChatView>($"/tasks/{task.Id}/chat", ApiJson, ct))!;
            Assert.Equal((ChatKinds.Task, "Write fake-agent.txt."), (chat.Items[0].Kind, chat.Items[0].Text));
            Assert.Contains(chat.Items, i => i is { Kind: ChatKinds.Agent, Text: "Done on haiku." });
            var message = new SendMessageRequest("p-1", "Once more.");
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/tasks/{task.Id}/messages", message, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"/tasks/{task.Id}/messages", message with { Resume = true }, ct)).StatusCode);
            await WaitUntilAsync(
                async () => (await client.GetFromJsonAsync<ChatView>($"/tasks/{task.Id}/chat?after={chat.Items[^1].Id}", ApiJson, ct))!
                    is { Status: SwarmTaskStatus.InReview } later && later.Items.Any(i => i is { Kind: ChatKinds.Person, MessageId: "p-1", ReadAt: not null }),
                ct);
            Assert.EndsWith("Once more.", _repo.Git("show", $"{change.Branch}:fake-agent.txt").TrimEnd(), StringComparison.Ordinal);

            var workerList = await client.GetStringAsync(new Uri("/workers", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Contains("\"components\":[{\"name\":\"claude\",\"kind\":\"agent\",\"version\":null,\"detail\":\"API key\"", workerList, StringComparison.Ordinal);

            // The worker reports its build.
            Assert.Contains($"\"version\":\"{NodeVersion.Current}\"", workerList, StringComparison.Ordinal);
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
    public async Task Workspace_task_pushes_a_branch_in_the_root_and_in_each_member()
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
            });
        });
        await master.StartAsync(ct);

        var workerSettings = FakeHc.Configuration(_repo.Root);
        workerSettings["Worker:Id"] = "worker-1";
        workerSettings["Worker:NatsUrl"] = _nats.Url;
        workerSettings["Worker:DatabasePath"] = Path.Combine(_repo.Root, "worker.db");
        workerSettings["Worker:WorkspaceRoot"] = _repo.WorkspaceRoot;
        workerSettings["Worker:Workspaces:0"] = "product";

        using var worker = WorkerApp.Build([], builder => Use(builder.Configuration, workerSettings));
        await worker.StartAsync(ct);

        try
        {
            using var client = master.GetApiClient();
            var response = await client.PostAsJsonAsync("/tasks", new CreateTaskRequest(null, "Add a page", "Write fake-agent.txt.", "product"), ct);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var created = (await response.Content.ReadFromJsonAsync<TaskView>(ct))!;
            Assert.Equal("product", created.Workspace);

            var details = await WaitForStatusAsync(client, created.Id, SwarmTaskStatus.InReview, ct);

            Assert.Equal(["api", "docs", "root", "web"], details.Repositories.Select(r => r.Repository).Order());
            Assert.Equal(["api", "docs", "root", "web"], details.Changes.Select(c => c.Repository).Order());
            var branch = $"agent/{created.Id}";
            foreach (var repository in new[] { _repo, api, web, docs })
            {
                Assert.Equal("fake-agent.txt", repository.Git("show", "--name-only", "--format=", branch));
            }

            Assert.Contains("- `services/api/` (api)", api.Git("show", $"{branch}:fake-agent.txt"), StringComparison.Ordinal);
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

        var workerSettings = FakeHc.Configuration(_repo.Root, "hang");
        workerSettings["Worker:Id"] = "worker-1";
        workerSettings["Worker:NatsUrl"] = _nats.Url;
        workerSettings["Worker:DatabasePath"] = Path.Combine(_repo.Root, "worker.db");
        workerSettings["Worker:WorkspaceRoot"] = _repo.WorkspaceRoot;
        workerSettings["Worker:Repositories:app:SshKeyPath"] = "";
        using var worker = WorkerApp.Build([], builder => Use(builder.Configuration, workerSettings));
        await worker.StartAsync(ct);

        try
        {
            using var client = master.GetApiClient();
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
