using System.Diagnostics;
using System.Globalization;
using AgentSwarm.Master.Tunnels;
using AgentSwarm.Messaging.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

/// <summary>The tunnels to workers' machines, on a fake ssh whose host names say how a connection goes.</summary>
public sealed class TunnelTests : IAsyncLifetime
{
    private const string HostKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIDsLXBMn";

    private readonly MasterOptions _options = new()
    {
        Tunnels =
        {
            SshCommand = FakeSsh,
            SshKeygenCommand = FakeSsh,
            RetryDelay = TimeSpan.FromMilliseconds(50),
        },
    };

    private TestDatabase _db = null!;
    private TunnelKey _key = null!;
    private TunnelService _service = null!;
    private FakeCatalog _catalog = null!;

    private static string FakeSsh => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "AgentSwarm.FakeSsh.exe" : "AgentSwarm.FakeSsh");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        _key = new TunnelKey(_db.Database, Options.Create(_options));
        _catalog = new FakeCatalog(_options);
        _service = CreateService();
    }

    public async ValueTask DisposeAsync()
    {
        await _service.StopAsync(CancellationToken.None);
        _service.Dispose();
        _key.Dispose();
        await _db.DisposeAsync();
    }

    [Fact]
    public void Ports_are_those_of_nats_and_of_repositories_on_localhost_and_the_tunnels_own()
    {
        var options = new MasterOptions
        {
            NatsUrl = "nats://127.0.0.1:4222",
            Repositories =
            {
                ["ssh"] = new CatalogRepository { Url = "ssh://git@localhost:2222/team/app.git" },
                ["same"] = new CatalogRepository { Url = "ssh://git@localhost:2222/team/docs.git" },
                ["http"] = new CatalogRepository { Url = "http://localhost:3300/team/app.git" },
                ["elsewhere"] = new CatalogRepository { Url = "git@github.com:team/app.git" },
                ["folder"] = new CatalogRepository { Url = @"D:\repositories\app" },
            },
        };

        Assert.Equal([2222, 3300, 4222, 5555], TunnelPorts.For(options.NatsUrl, options.Repositories.Values, [5555, 4222]));
    }

    [Theory]
    [InlineData("nats://localhost", "git@localhost:team/app.git", new[] { 22, 4222 })]
    [InlineData("localhost:4333", "https://localhost/app.git", new[] { 443, 4333 })]
    [InlineData("nats://nats.example:4222", "ssh://git@forge.example/app.git", new int[0])]
    public void Ports_an_address_leaves_out_are_the_scheme_s(string nats, string repository, int[] expected) =>
        Assert.Equal(expected, TunnelPorts.For(nats, [new CatalogRepository { Url = repository }], []));

    [Theory]
    [InlineData("agent@laptop", HostKey, 5555, null)]
    [InlineData("agent@192.168.1.7:2200", HostKey, 5555, null)]
    [InlineData("laptop", HostKey, 5555, "target")]
    [InlineData("agent@-oProxyCommand=calc", HostKey, 5555, "target")]
    [InlineData("-oProxyCommand=calc@laptop", HostKey, 5555, "target")]
    [InlineData("agent@laptop:99999", HostKey, 5555, "target")]
    [InlineData("agent@laptop", HostKey + "\nother ssh-ed25519 AAAA", 5555, "hostKeys")]
    [InlineData("agent@laptop", HostKey, 0, "ports")]
    [InlineData("agent@localhost", HostKey, 5555, "ports")]
    [InlineData("agent@127.0.0.1", HostKey, 5555, "ports")]
    public void Request_is_checked(string target, string hostKey, int port, string? wrong) =>
        Assert.Equal(wrong is null ? [] : [wrong], new TunnelRequest(target, [hostKey], [port]).Validate("w1").Keys);

    [Fact]
    public void Request_needs_a_worker_s_id_and_host_keys() =>
        Assert.Equal(["hostKeys", "name"], new TunnelRequest("agent@laptop", []).Validate("../w1").Keys.Order(StringComparer.Ordinal));

    [Fact]
    public async Task Added_tunnel_connects_with_the_master_s_key_and_the_machine_s_host_key()
    {
        await _service.StartAsync(Ct);

        await _service.SaveAsync(new Tunnel("w1", "agent@up:2200", [HostKey], [5555]), Ct);

        var tunnel = await WaitForAsync("w1", t => t.State == TunnelState.Connected);
        Assert.Equal([4222, 5555], tunnel.Ports);
        Assert.Null(tunnel.Error);
        var connection = Assert.Single(await ConnectionsAsync());
        Assert.Contains("-R 127.0.0.1:4222:127.0.0.1:4222 -R 127.0.0.1:5555:127.0.0.1:5555 -l agent -p 2200 up", connection, StringComparison.Ordinal);
        Assert.Contains($"-i {_key.PrivateKeyPath}", connection, StringComparison.Ordinal);
        Assert.EndsWith(HostKey, Assert.Single(await File.ReadAllLinesAsync(Path.Combine(_key.Folder, "w1.known_hosts"), Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Master_s_own_machine_needs_no_connection()
    {
        await _service.StartAsync(Ct);

        await _service.SaveAsync(new Tunnel("w1", "agent@localhost", [HostKey], []), Ct);

        Assert.Empty((await WaitForAsync("w1", t => t.State == TunnelState.Connected)).Ports);
        Assert.Empty(await ConnectionsAsync());
    }

    [Fact]
    public async Task Unreachable_machine_shows_why_and_is_tried_again()
    {
        await _service.StartAsync(Ct);

        await _service.SaveAsync(new Tunnel("w1", "agent@off", [HostKey], []), Ct);

        var tunnel = await WaitForAsync("w1", t => t.State == TunnelState.Down);
        Assert.Equal("ssh: connect to host off port 22: Connection timed out", tunnel.Error);
        await WaitUntilAsync(async () => (await ConnectionsAsync()).Count >= 3);
        Assert.Equal(tunnel.Since, Assert.Single(await _service.ListAsync(Ct)).Since);
    }

    [Fact]
    public async Task Lost_connection_is_made_again()
    {
        await _service.StartAsync(Ct);

        await _service.SaveAsync(new Tunnel("w1", "agent@drop", [HostKey], []), Ct);

        await WaitForAsync("w1", t => t is { State: TunnelState.Down, Error: "Timeout, server drop not responding." });
        await WaitUntilAsync(async () => (await ConnectionsAsync()).Count >= 2);
    }

    [Fact]
    public async Task Changed_tunnel_reconnects_and_a_removed_one_is_closed()
    {
        await _service.StartAsync(Ct);
        await _service.SaveAsync(new Tunnel("w1", "agent@up", [HostKey], []), Ct);
        await _service.SaveAsync(new Tunnel("w2", "agent@up", [HostKey], []), Ct);
        await WaitForAsync("w1", t => t.State == TunnelState.Connected);
        await WaitForAsync("w2", t => t.State == TunnelState.Connected);

        await _service.SaveAsync(new Tunnel("w1", "agent@up", [HostKey], [5555]), Ct);

        // The other tunnel is left alone.
        await WaitUntilAsync(async () => (await ConnectionsAsync()).Count == 3);
        await WaitForAsync("w1", t => t.State == TunnelState.Connected);
        var connections = await ConnectionsAsync();
        Assert.Equal(2, connections.Count(IsRunning));
        Assert.True(IsRunning(connections.Single(c => c.Contains("5555", StringComparison.Ordinal))));

        Assert.True(await _service.RemoveAsync("w1", Ct));
        Assert.False(await _service.RemoveAsync("w1", Ct));
        await WaitUntilAsync(async () => (await ConnectionsAsync()).Count(IsRunning) == 1);
        Assert.Equal("w2", Assert.Single(await _service.ListAsync(Ct)).Name);
    }

    [Fact]
    public async Task Tunnels_close_with_the_master_and_come_back_with_it()
    {
        await _service.StartAsync(Ct);
        await _service.SaveAsync(new Tunnel("w1", "agent@up", [HostKey], []), Ct);
        await WaitForAsync("w1", t => t.State == TunnelState.Connected);
        var key = await _key.GetPublicKeyAsync(Ct);

        await _service.StopAsync(Ct);
        _service.Dispose();
        Assert.DoesNotContain(await ConnectionsAsync(), IsRunning);

        _service = CreateService();
        await _service.StartAsync(Ct);
        await WaitForAsync("w1", t => t.State == TunnelState.Connected);
        Assert.Equal(key, await _key.GetPublicKeyAsync(Ct));
    }

    [Fact]
    public async Task Repository_added_on_another_port_of_localhost_is_forwarded_without_a_restart()
    {
        await _service.StartAsync(Ct);
        await _service.SaveAsync(new Tunnel("w1", "agent@up", [HostKey], []), Ct);
        await WaitForAsync("w1", t => t.State == TunnelState.Connected);

        _catalog.Change(_catalog.Current with { Repositories = new Dictionary<string, CatalogRepository> { ["app"] = new() { Url = "ssh://git@localhost:2222/team/app.git" } } });

        await WaitForAsync("w1", t => t.State == TunnelState.Connected && t.Ports.Contains(2222));
        await WaitUntilAsync(async () => (await ConnectionsAsync()).Any(c => IsRunning(c) && c.Contains("2222", StringComparison.Ordinal)));
    }

    private TunnelService CreateService()
    {
        var options = Options.Create(_options);
        return new TunnelService(
            new TunnelStore(_db.Database),
            new TunnelConnection(_key, options, NullLogger<TunnelConnection>.Instance),
            _catalog,
            options,
            TimeProvider.System,
            NullLogger<TunnelService>.Instance);
    }

    private async Task<TunnelView> WaitForAsync(string name, Func<TunnelView, bool> condition)
    {
        TunnelView? found = null;
        await WaitUntilAsync(async () => (found = (await _service.ListAsync(Ct)).SingleOrDefault(t => t.Name == name && condition(t))) is not null);
        return found!;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private async Task<List<string>> ConnectionsAsync()
    {
        var log = Path.Combine(_key.Folder, "ssh.log");
        if (!File.Exists(log))
        {
            return [];
        }

        await using var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        return [.. (await reader.ReadToEndAsync(Ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries)];
    }

    private static bool IsRunning(string connection)
    {
        try
        {
            using var process = Process.GetProcessById(int.Parse(connection.Split(' ')[0], CultureInfo.InvariantCulture));
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
