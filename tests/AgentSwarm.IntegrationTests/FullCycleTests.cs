using System.Net;
using System.Net.Http.Json;
using AgentSwarm.Master;
using AgentSwarm.Master.Tasks;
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
            var response = await client.PostAsJsonAsync(
                "/tasks",
                new CreateTaskRequest("app", "Add a file", "Write fake-agent.txt."),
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

            // The web UI renders the task on the server before its interactive connection takes over.
            var list = await client.GetStringAsync(new Uri("/ui", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Contains("Add a file", list, StringComparison.Ordinal);
            Assert.Contains($"ui/task/{task.Id}", list, StringComparison.Ordinal);
            var page = await client.GetStringAsync(new Uri($"/ui/task/{task.Id}", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Contains(change.Branch, page, StringComparison.Ordinal);
            Assert.Contains("$0.25", page, StringComparison.Ordinal);
            var workers = await client.GetStringAsync(new Uri("/ui/workers", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Contains("worker-1", workers, StringComparison.Ordinal);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await master.StopAsync(CancellationToken.None);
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
                details = await client.GetFromJsonAsync<TaskDetails>($"/tasks/{id}", timeout.Token);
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
