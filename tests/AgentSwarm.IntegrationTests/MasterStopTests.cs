using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using AgentSwarm.Master;
using AgentSwarm.Messaging.Tests;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgentSwarm.IntegrationTests;

/// <summary>Stops a master that a page of the web UI is open on.</summary>
public sealed class MasterStopTests : IAsyncLifetime
{
    private readonly NatsServer _nats = new();
    private readonly string _root = Directory.CreateTempSubdirectory("agentswarm-stop-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        await _nats.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Open_page_does_not_hold_up_the_stop()
    {
        // On a real server: the one for tests waits for no connections.
        await using var master = MasterApp.Build([], builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Urls"] = "http://127.0.0.1:0",
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_root, "master.db"),
            });

            var server = builder.Services.Last(s => s.ServiceType == typeof(IServer)).ImplementationType!;
            builder.Services.AddSingleton<IServer>(services => new SlowToStop((IServer)ActivatorUtilities.CreateInstance(services, server)));
        });
        await master.StartAsync(Ct);

        var opened = new TaskCompletionSource();
        var page = StayConnectedAsync(new Uri($"{master.Urls.Single().Replace("http:", "ws:", StringComparison.Ordinal)}/_blazor"), opened);
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        var stopping = Stopwatch.StartNew();
        await master.StopAsync(Ct);

        Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(10), $"It took {stopping.Elapsed}.");
        await page;
    }

    /// <summary>Listens a little longer once the pages are cut off, so that they always get back in.</summary>
    private sealed class SlowToStop(IServer server) : IServer
    {
        public IFeatureCollection Features => server.Features;

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => server.StartAsync(application, cancellationToken);

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(500, cancellationToken);
            await server.StopAsync(cancellationToken);
        }

        public void Dispose() => server.Dispose();
    }

    /// <summary>As the page's script does: connects again as soon as it is cut off, until nobody answers.</summary>
    private static async Task StayConnectedAsync(Uri url, TaskCompletionSource opened)
    {
        var refused = 0;
        while (refused < 3)
        {
            using var socket = new ClientWebSocket();
            try
            {
                await socket.ConnectAsync(url, Ct);
                await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"blazorpack\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, Ct);
                while ((await socket.ReceiveAsync(new byte[1024], Ct)).MessageType != WebSocketMessageType.Close)
                {
                    opened.TrySetResult();
                }

                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, Ct);
            }
            catch (WebSocketException)
            {
                refused++;
            }
        }
    }
}
