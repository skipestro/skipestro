using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Skipestro.IntegrationTests;
using Skipestro.Master;
using Skipestro.Master.Catalog;
using Skipestro.Master.Diffs;
using Skipestro.Master.Tasks;
using Skipestro.Messaging.Tests;
using Skipestro.Tests.Shared;
using Skipestro.Worker;

namespace Skipestro.Forges.IntegrationTests;

/// <summary>
/// A master and a worker against real NATS and Forgejo servers, with a fake herdr-core in place of the
/// agent: an issue with the label becomes a draft and, once queued, a pull request, a review asking for changes is worked
/// into it by the same session, and the merge ends the task.
/// </summary>
[Trait("Forge", "Forgejo")]
public sealed class ForgejoFullCycleTests : IAsyncLifetime
{
    private readonly NatsServer _nats = new();
    private readonly ForgejoServer _forgejo = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skipestro-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_nats.InitializeAsync().AsTask(), _forgejo.InitializeAsync().AsTask());
    }

    public async ValueTask DisposeAsync()
    {
        await _nats.DisposeAsync();
        await _forgejo.DisposeAsync();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp folder does not fail a test.
        }
    }

    [Fact]
    public async Task Labelled_issue_goes_through_review_to_a_merged_pull_request()
    {
        var token = await _forgejo.CreateUserWithTokenAsync("bot");
        var project = await _forgejo.CreateRepositoryAsync("app", "bot");
        var deployKey = await _forgejo.AddDeployKeyAsync(project, Path.Combine(_root, "keys"));
        await _forgejo.MakePrivateAsync(project);
        var issue = await _forgejo.CreateIssueAsync(project, "Add a file", "Write fake-agent.txt.", await _forgejo.CreateLabelAsync(project, "agent"));

        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<TokenProtector, PlainTokenProtector>();
            Use(builder.Configuration, MasterSettings(token, project));
        });
        await master.StartAsync(Ct);

        var workerSettings = WorkerSettings();
        workerSettings["Worker:Repositories:app:SshKeyPath"] = deployKey;
        using var worker = WorkerApp.Build([], builder => Use(builder.Configuration, workerSettings));
        await worker.StartAsync(Ct);

        try
        {
            using var client = master.GetApiClient();
            await QueueDraftAsync(client);

            // The queued draft becomes a pushed branch, the branch a pull request.
            var task = await WaitForAsync(client, t => t.Task.IssueUrl?.EndsWith($"/issues/{issue}", StringComparison.Ordinal) == true
                && t.Task.Status == SwarmTaskStatus.InReview && t.Changes.All(c => c.PullRequestUrl is not null), "in review with a pull request");
            var pull = (await _forgejo.GetAsync($"repos/{project}/pulls?state=all")).AsArray().Single()!;
            var pullNumber = (long)pull["number"]!;
            Assert.Equal($"agent/{task.Task.Id}", (string)pull["head"]!["ref"]!);
            Assert.Contains($"Closes #{issue}", (string)pull["body"]!, StringComparison.Ordinal);
            var commit = await _forgejo.GetAsync($"repos/{project}/git/commits/{task.Changes.Single().CommitSha}");
            Assert.Equal("Swarm Bot [worker-1]", (string)commit["commit"]!["author"]!["name"]!);
            Assert.Equal("bot@localhost", (string)commit["commit"]!["author"]!["email"]!);
            await WaitUntilAsync(async () => (await _forgejo.CommentsAsync(project, issue)) is [var taken, var review]
                && taken.StartsWith("Taken by Skipestro", StringComparison.Ordinal)
                && review.Contains((string)pull["html_url"]!, StringComparison.Ordinal), "issue told it is taken and in review");

            // The master shows the change from a clone of its own, which it reads with the bot's token: its key is known to nobody.
            var address = $"/tasks/{task.Task.Id}/diff";
            var changed = (await client.GetFromJsonAsync<ChangedFiles>($"{address}?repository=app", Ct))!;
            Assert.Equal((task.Changes.Single().CommitSha, "fake-agent.txt"), (changed.CommitSha, changed.Files.Single().Path));
            var rows = await client.GetFromJsonAsync<List<DiffRow>>($"{address}/file?repository=app&commit={changed.CommitSha}&path=fake-agent.txt", Ct);
            Assert.Contains(rows!, r => r.Kind == "+");
            using (var outdated = await client.GetAsync($"{address}/file?repository=app&commit=other&path=fake-agent.txt", Ct))
            {
                Assert.Equal(System.Net.HttpStatusCode.Conflict, outdated.StatusCode);
            }

            // A review asking for changes resumes the same session, whose new commit lands in the same pull request.
            var firstCommit = task.Changes.Single().CommitSha;
            await _forgejo.RequestChangesAsync(project, pullNumber, "Mention the review in the file.");
            task = await WaitForAsync(client, t => t.Task.Id == task.Task.Id && t.Task.Status == SwarmTaskStatus.InReview
                && t.Changes.Single().CommitSha != firstCommit, "reworked after the review");
            // Forgejo updates a pull request from a push in the background.
            await WaitUntilAsync(async () => (await _forgejo.GetAsync($"repos/{project}/pulls/{pullNumber}/commits")).AsArray().Count == 2, "two commits in the pull request");
            await WaitUntilAsync(async () => (await _forgejo.CommentsAsync(project, issue)) is [_, _, var reworked]
                && reworked.StartsWith("Review worked in", StringComparison.Ordinal), "issue told the review is worked in");
            var file = await _forgejo.GetAsync($"repos/{project}/contents/fake-agent.txt?ref=agent/{task.Task.Id}");
            Assert.Contains("Mention the review in the file.", Encoding.UTF8.GetString(Convert.FromBase64String((string)file["content"]!)), StringComparison.Ordinal);
            Assert.Equal(0.5m, task.Task.CostUsd);

            // The merge ends the task, closes the issue and frees the worker's working copy.
            await _forgejo.MergeAsync(project, pullNumber);
            await WaitForAsync(client, t => t.Task.Id == task.Task.Id && t.Task.Status == SwarmTaskStatus.Done, "done");
            await WaitUntilAsync(async () => (string?)(await _forgejo.GetAsync($"repos/{project}/issues/{issue}"))["state"] == "closed", "issue closed");
            await WaitUntilAsync(() => Task.FromResult(!Directory.Exists(Path.Combine(_root, "workspaces", "tasks", task.Task.Id))), "working copy released");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await master.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Issue_put_on_a_workspace_ends_in_linked_pull_requests_that_close_it_once_merged()
    {
        var token = await _forgejo.CreateUserWithTokenAsync("bot");
        var projects = new Dictionary<string, string>();
        var keys = new Dictionary<string, string>();
        foreach (var name in new[] { "shop", "api", "web" })
        {
            projects[name] = await _forgejo.CreateRepositoryAsync(name, "bot");
            keys[name] = await _forgejo.AddDeployKeyAsync(projects[name], Path.Combine(_root, "keys", name));
        }

        var whole = await _forgejo.CreateLabelAsync(projects["shop"], "workspace:shop");
        var issue = await _forgejo.CreateIssueAsync(projects["shop"], "Show totals", "Write fake-agent.txt.", whole, await _forgejo.CreateLabelAsync(projects["shop"], "agent"));

        var masterSettings = new Dictionary<string, string?>
        {
            ["Master:NatsUrl"] = _nats.Url,
            ["Master:ImportLabel"] = "agent",
            ["Master:DatabasePath"] = Path.Combine(_root, "master.db"),
            ["Master:SchedulerInterval"] = "00:00:00.200",
            ["Master:ForgeSyncInterval"] = "00:00:00.200",
            ["Master:IssuePollInterval"] = "00:00:00.300",
            ["Master:PullRequestPollInterval"] = "00:00:00.300",
            ["Master:Forges:forgejo:Url"] = _forgejo.Url.ToString(),
            ["Master:Forges:forgejo:Token"] = token,
        ["Master:Forges:forgejo:AuthorName"] = "Swarm Bot",
        ["Master:Forges:forgejo:AuthorEmail"] = "bot@localhost",
            ["Master:Workspaces:shop:Root"] = "shop",
            ["Master:Workspaces:shop:Members:api"] = "services/api",
        };
        var workerSettings = WorkerSettings();
        workerSettings["Worker:Workspaces:0"] = "shop";
        foreach (var (name, project) in projects)
        {
            masterSettings[$"Master:Repositories:{name}:Url"] = _forgejo.SshUrl(project);
            masterSettings[$"Master:Repositories:{name}:Forge"] = "forgejo";
            masterSettings[$"Master:Repositories:{name}:Project"] = project;
            workerSettings[$"Worker:Repositories:{name}:SshKeyPath"] = keys[name];
        }

        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<TokenProtector, PlainTokenProtector>();
            Use(builder.Configuration, masterSettings);
        });
        await master.StartAsync(Ct);
        using var worker = WorkerApp.Build([], builder => Use(builder.Configuration, workerSettings));
        await worker.StartAsync(Ct);

        try
        {
            using var client = master.GetApiClient();
            await QueueDraftAsync(client);

            // The root and the member get pull requests that link the issue and each other; web is not in the workspace.
            var task = await WaitForAsync(client, t => t.Task.Status == SwarmTaskStatus.InReview
                && t.Changes.Count == 2 && t.Changes.All(c => c.PullRequestUrl is not null), "in review with two pull requests");
            Assert.Equal(["api", "shop"], task.Changes.Select(c => c.Repository).Order());
            var rootPull = (await _forgejo.GetAsync($"repos/{projects["shop"]}/pulls?state=all")).AsArray().Single()!;
            var apiPull = (await _forgejo.GetAsync($"repos/{projects["api"]}/pulls?state=all")).AsArray().Single()!;
            Assert.Empty((await _forgejo.GetAsync($"repos/{projects["web"]}/pulls?state=all")).AsArray());
            await WaitUntilAsync(
                async () => ((string?)(await _forgejo.GetAsync($"repos/{projects["shop"]}/pulls/{(long)rootPull["number"]!}"))["body"])?.Contains((string)apiPull["html_url"]!, StringComparison.Ordinal) == true,
                "root pull request links the member's");
            Assert.Contains($"Closes #{issue}", (string)rootPull["body"]!, StringComparison.Ordinal);
            var apiBody = (string)(await _forgejo.GetAsync($"repos/{projects["api"]}/pulls/{(long)apiPull["number"]!}"))["body"]!;
            Assert.Contains($"/issues/{issue}", apiBody, StringComparison.Ordinal);
            Assert.Contains((string)rootPull["html_url"]!, apiBody, StringComparison.Ordinal);
            await WaitUntilAsync(async () => (await _forgejo.CommentsAsync(projects["shop"], issue))[^1].StartsWith("Ready for review", StringComparison.Ordinal), "issue told it is in review");

            // Merging the member first leaves the issue open; merging the root as well ends the task.
            await _forgejo.MergeAsync(projects["api"], (long)apiPull["number"]!);
            await _forgejo.MergeAsync(projects["shop"], (long)rootPull["number"]!);
            await WaitForAsync(client, t => t.Task.Id == task.Task.Id && t.Task.Status == SwarmTaskStatus.Done, "done");
            await WaitUntilAsync(async () => (string?)(await _forgejo.GetAsync($"repos/{projects["shop"]}/issues/{issue}"))["state"] == "closed", "issue closed");
            await WaitUntilAsync(() => Task.FromResult(!Directory.Exists(Path.Combine(_root, "workspaces", "tasks", task.Task.Id))), "working copy released");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await master.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Failed_task_stays_failed_until_started_again_from_the_master()
    {
        var token = await _forgejo.CreateUserWithTokenAsync("bot");
        var project = await _forgejo.CreateRepositoryAsync("app", "bot");
        var deployKey = await _forgejo.AddDeployKeyAsync(project, Path.Combine(_root, "keys"));
        var issue = await _forgejo.CreateIssueAsync(project, "Add a file", "Write fake-agent.txt.");

        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<TokenProtector, PlainTokenProtector>();
            Use(builder.Configuration, MasterSettings(token, project));
        });
        await master.StartAsync(Ct);

        var workerSettings = WorkerSettings();
        workerSettings["Worker:Repositories:app:SshKeyPath"] = deployKey;
        workerSettings["Agents:claude:Environment:FAKE_HC_MODE"] = "failure";
        using var worker = WorkerApp.Build([], builder => Use(builder.Configuration, workerSettings));
        await worker.StartAsync(Ct);

        try
        {
            using var client = master.GetApiClient();
            using (var imported = await client.PostAsJsonAsync("/tasks/import", new { issue = new Uri(_forgejo.Url, $"{project}/issues/{issue}").AbsoluteUri }, Ct))
            {
                Assert.Equal(System.Net.HttpStatusCode.Created, imported.StatusCode);
            }

            using (var again = await client.PostAsJsonAsync("/tasks/import", new { issue = $"{issue}", repository = "app" }, Ct))
            {
                Assert.Equal(System.Net.HttpStatusCode.OK, again.StatusCode);
            }

            await QueueDraftAsync(client);
            static bool Failure(string comment) => comment.StartsWith("The agent could not finish this", StringComparison.Ordinal);

            var task = await WaitForAsync(client, t => t.Task.Status == SwarmTaskStatus.Failed, "failed");
            await WaitUntilAsync(async () => (await _forgejo.CommentsAsync(project, issue)).Count(Failure) == 1, "issue told of the failure");

            using (var retry = await client.PostAsync($"/tasks/{task.Task.Id}/retry", null, Ct))
            {
                Assert.Equal(System.Net.HttpStatusCode.OK, retry.StatusCode);
            }

            // The same issue stays open: only the master's retry runs the task again, and it fails again.
            await WaitUntilAsync(async () => (await _forgejo.CommentsAsync(project, issue)).Count(Failure) == 2, "issue told of the second failure");
            Assert.Single((await client.GetFromJsonAsync<List<TaskView>>("/tasks", Ct))!);
            using var missing = await client.PostAsync("/tasks/nope/retry", null, Ct);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await master.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Waits for the issue's draft and queues it as it stands.</summary>
    private static async Task QueueDraftAsync(HttpClient client)
    {
        var draft = await WaitForAsync(client, t => t.Task.Status == SwarmTaskStatus.Draft, "a draft");
        using var queued = await client.PostAsync($"/tasks/{draft.Task.Id}/queue", null, Ct);
        Assert.True(queued.IsSuccessStatusCode, await queued.Content.ReadAsStringAsync(Ct));
    }

    private Dictionary<string, string?> MasterSettings(string token, string project) => new()
    {
        ["Master:NatsUrl"] = _nats.Url,
        ["Master:ImportLabel"] = "agent",
        // The fake session's response: 1000 input and 300 output tokens make $0.25.
        ["Master:Pricing:fake-model:Input"] = "100",
        ["Master:Pricing:fake-model:Output"] = "500",
        ["Master:DatabasePath"] = Path.Combine(_root, "master.db"),
        ["Master:SchedulerInterval"] = "00:00:00.200",
        ["Master:ForgeSyncInterval"] = "00:00:00.200",
        ["Master:IssuePollInterval"] = "00:00:00.300",
        ["Master:PullRequestPollInterval"] = "00:00:00.300",
        ["Master:Forges:forgejo:Url"] = _forgejo.Url.ToString(),
        ["Master:Forges:forgejo:Token"] = token,
        ["Master:Forges:forgejo:AuthorName"] = "Swarm Bot",
        ["Master:Forges:forgejo:AuthorEmail"] = "bot@localhost",
        ["Master:Repositories:app:Url"] = _forgejo.SshUrl(project),
        ["Master:Repositories:app:BaseBranch"] = "main",
        ["Master:Repositories:app:Forge"] = "forgejo",
        ["Master:Repositories:app:Project"] = project,
    };

    private Dictionary<string, string?> WorkerSettings()
    {
        var settings = FakeHc.Configuration(_root);
        settings["Worker:Id"] = "worker-1";
        settings["Worker:NatsUrl"] = _nats.Url;
        settings["Worker:DatabasePath"] = Path.Combine(_root, "worker.db");
        settings["Worker:WorkspaceRoot"] = Path.Combine(_root, "workspaces");
        return settings;
    }

    private static void Use(ConfigurationManager configuration, Dictionary<string, string?> values)
    {
        configuration.Sources.Clear();
        configuration.AddInMemoryCollection(values);
    }

    // The API writes enumerations by name.
    private static readonly JsonSerializerOptions ApiJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static async Task<TaskDetails> WaitForAsync(HttpClient client, Func<TaskDetails, bool> condition, string what)
    {
        TaskDetails? match = null;
        await WaitUntilAsync(
            async () =>
            {
                foreach (var task in (await client.GetFromJsonAsync<List<TaskView>>("/tasks", Ct))!)
                {
                    var details = (await client.GetFromJsonAsync<TaskDetails>($"/tasks/{task.Id}", ApiJson, Ct))!;
                    if (condition(details))
                    {
                        match = details;
                        return true;
                    }
                }

                return false;
            },
            what);
        return match!;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {what}.");
            }

            await Task.Delay(250, Ct);
        }
    }
}
