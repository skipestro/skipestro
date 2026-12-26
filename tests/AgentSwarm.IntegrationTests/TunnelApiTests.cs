using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentSwarm.Master;
using AgentSwarm.Master.Tunnels;
using AgentSwarm.Messaging.Tests;
using AgentSwarm.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;

namespace AgentSwarm.IntegrationTests;

/// <summary>The master's API for its tunnels to workers' machines, and how the dashboard shows them.</summary>
public sealed class TunnelApiTests : IAsyncLifetime, IDisposable
{
    private readonly NatsServer _nats = new();
    private readonly TempGitRepository _repo = new();

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public ValueTask DisposeAsync() => _nats.DisposeAsync();

    public void Dispose() => _repo.Dispose();

    [Fact]
    public async Task Tunnel_is_added_shown_and_removed()
    {
        var ct = TestContext.Current.CancellationToken;
        var ssh = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "AgentSwarm.FakeSsh.exe" : "AgentSwarm.FakeSsh");
        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_repo.Root, "master.db"),
                ["Master:Tunnels:SshCommand"] = ssh,
                ["Master:Tunnels:SshKeygenCommand"] = ssh,
            });
        });
        await master.StartAsync(ct);
        try
        {
            using var http = master.GetTestClient();
            var key = await http.GetFromJsonAsync<JsonElement>("/tunnel-key", ct);
            Assert.StartsWith("ssh-ed25519 ", key.GetProperty("publicKey").GetString(), StringComparison.Ordinal);

            using var refused = await http.PutAsJsonAsync("/tunnels/laptop", new TunnelRequest("laptop", ["ssh-ed25519 AAAA"]), ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

            using var added = await http.PutAsJsonAsync("/tunnels/laptop", new TunnelRequest("agent@up", ["ssh-ed25519 AAAA"], [5555]), ct);
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);

            JsonElement tunnel;
            do
            {
                await Task.Delay(50, ct);
                tunnel = Assert.Single((await http.GetFromJsonAsync<JsonElement>("/tunnels", ct)).EnumerateArray());
            }
            while (tunnel.GetProperty("state").GetString() != "Connected");

            Assert.Contains(5555, tunnel.GetProperty("ports").EnumerateArray().Select(p => p.GetInt32()));

            // Its worker has not registered, which it could not do without the tunnel.
            var dashboard = await http.GetStringAsync("/ui", ct);
            Assert.Contains("No worker of this name has registered.", dashboard, StringComparison.Ordinal);
            Assert.Contains("Tunnel up for", dashboard, StringComparison.Ordinal);

            // A caller that does not wait for the machine does not keep the worker from being stopped.
            var folder = Path.Combine(_repo.Root, "tunnels");
            await File.WriteAllTextAsync(Path.Combine(folder, "hold"), "", ct);
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var stop = http.PostAsync("/workers/laptop/stop", null, patience.Token);
            await AppearsAsync(Path.Combine(folder, "commands.log"), ct);
            await patience.CancelAsync();

            // Time to be cut short in. The test server's client returns only once the request has been dealt with.
            await Task.Delay(300, ct);
            File.Delete(Path.Combine(folder, "hold"));
            await AppearsAsync(Path.Combine(folder, "done.log"), ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);

            using var removed = await http.DeleteAsync("/tunnels/laptop", ct);
            using var gone = await http.DeleteAsync("/tunnels/laptop", ct);
            Assert.Equal((HttpStatusCode.NoContent, HttpStatusCode.NotFound), (removed.StatusCode, gone.StatusCode));
        }
        finally
        {
            await master.StopAsync(CancellationToken.None);
        }
    }

    private static async Task AppearsAsync(string path, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!File.Exists(path))
        {
            await Task.Delay(20, limit.Token);
        }
    }
}
