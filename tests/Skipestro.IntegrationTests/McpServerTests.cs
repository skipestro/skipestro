using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Skipestro.Master;
using Skipestro.Master.Tasks;
using Skipestro.Messaging.Tests;
using Skipestro.Tests.Shared;

namespace Skipestro.IntegrationTests;

/// <summary>Drives a master through its MCP server at /mcp, as Claude Code does, over the Streamable HTTP transport.</summary>
[Trait("Needs", "Docker")]
public sealed class McpServerTests : IAsyncLifetime, IDisposable
{
    private readonly NatsServer _nats = new();
    private readonly TempGitRepository _repo = new();

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public ValueTask DisposeAsync() => _nats.DisposeAsync();

    public void Dispose() => _repo.Dispose();

    [Fact]
    public async Task Client_lists_the_tools_creates_a_task_and_reads_it_back()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var master = BuildMaster(enabled: true);
        await master.StartAsync(ct);
        try
        {
            await using var client = await ConnectAsync(master, ct);

            var tools = await client.ListToolsAsync(cancellationToken: ct);
            Assert.Equal(
                ["accept_task", "control_task", "create_task", "decline_task", "get_task", "get_task_log", "get_task_run", "import_issue", "list_repositories", "list_tasks", "list_workers", "queue_draft", "send_back_task", "wait_for_task"],
                tools.Select(t => t.Name).Order(StringComparer.Ordinal));

            var created = await client.CallToolAsync(
                "create_task",
                new Dictionary<string, object?> { ["repository"] = "app", ["title"] = "Добавить файл + тест", ["description"] = "Write it.", ["model"] = "haiku" },
                cancellationToken: ct);
            Assert.NotEqual(true, created.IsError);
            // A model reads the text as it is: neither the Cyrillic nor the plus is escaped to \uXXXX.
            Assert.Contains("\"title\":\"Добавить файл + тест\"", Text(created), StringComparison.Ordinal);
            var task = Read<TaskView>(created);
            Assert.Equal((SwarmTaskStatus.Queued, "haiku"), (task.Status, task.Model));

            var details = await client.CallToolAsync("get_task", new Dictionary<string, object?> { ["id"] = task.Id }, cancellationToken: ct);
            Assert.Equal(task.Id, Read<JsonElement>(details).GetProperty("task").GetProperty("id").GetString());

            var waited = await client.CallToolAsync(
                "wait_for_task",
                new Dictionary<string, object?> { ["id"] = task.Id, ["until"] = new List<string> { "Running" }, ["timeoutSeconds"] = 1 },
                cancellationToken: ct);
            var wait = Read<JsonElement>(waited);
            Assert.True(wait.GetProperty("timedOut").GetBoolean());
            Assert.Equal(SwarmTaskStatus.Queued, wait.GetProperty("task").GetProperty("status").GetString());

            var missing = await client.CallToolAsync("get_task", new Dictionary<string, object?> { ["id"] = "missing" }, cancellationToken: ct);
            Assert.True(missing.IsError);
            Assert.Contains("There is no task 'missing'.", Text(missing), StringComparison.Ordinal);
        }
        finally
        {
            await master.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Master_serves_no_mcp_when_it_is_turned_off()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var master = BuildMaster(enabled: false);
        await master.StartAsync(ct);
        try
        {
            using var http = master.GetApiClient();
            using var response = await http.PostAsync("/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), ct);

            Assert.False(response.IsSuccessStatusCode);
        }
        finally
        {
            await master.StopAsync(CancellationToken.None);
        }
    }

    private WebApplication BuildMaster(bool enabled) =>
        MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_repo.Root, "master.db"),
                ["Master:Repositories:app:Url"] = _repo.RepositoryPath,
                ["Master:Mcp:Enabled"] = enabled ? "true" : "false",
            });
        });

    private static Task<McpClient> ConnectAsync(WebApplication master, CancellationToken cancellationToken)
    {
        var http = master.GetApiClient();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            http,
            ownsHttpClient: true);
        return McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
    }

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static T Read<T>(CallToolResult result) => JsonSerializer.Deserialize<T>(Text(result), Json)!;
}
