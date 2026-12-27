using System.Net;
using System.Net.Sockets;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSwarm.Messaging.Tests;

/// <summary>A throw-away NATS server with JetStream, running in Docker.</summary>
public sealed class NatsServer : IAsyncLifetime
{
    private const int ClientPort = 4222;
    private const int StartAttempts = 5;

    // Fixed once the server is up, so that clients find it again after a restart.
    private int _hostPort;

    private IContainer _container;

    public NatsServer() => _container = Build();

    public string Url => $"nats://{_container.Hostname}:{_hostPort}";

    public NatsConnection Connect() => new(new NatsOpts { Url = Url });

    public static NatsJSContext JetStream(NatsConnection connection) => new(connection);

    public async ValueTask InitializeAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _container.StartAsync();
                return;
            }
            catch (DockerApiException) when (attempt < StartAttempts)
            {
                // Docker may have given the free port to another container in the meantime.
                await _container.DisposeAsync();
                _container = Build();
            }
        }
    }

    /// <summary>Stops the server and starts it again on the same address, cutting every connection to it.</summary>
    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        await _container.StopAsync(cancellationToken);
        await _container.StartAsync(cancellationToken);
    }

    /// <summary>Freezes the server: connections to it stay open, but it answers nothing.</summary>
    public Task PauseAsync(CancellationToken cancellationToken) => _container.PauseAsync(cancellationToken);

    public Task UnpauseAsync(CancellationToken cancellationToken) => _container.UnpauseAsync(cancellationToken);

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    private IContainer Build()
    {
        _hostPort = FreePort();
        return new ContainerBuilder("nats:2.11")
            .WithCommand("--jetstream")
            .WithPortBinding(_hostPort, ClientPort)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server is ready"))
            .Build();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
