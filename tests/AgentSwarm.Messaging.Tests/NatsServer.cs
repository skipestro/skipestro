using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSwarm.Messaging.Tests;

/// <summary>A throw-away NATS server with JetStream, running in Docker.</summary>
public sealed class NatsServer : IAsyncLifetime
{
    private const int ClientPort = 4222;

    private readonly IContainer _container = new ContainerBuilder("nats:2.11")
        .WithCommand("--jetstream")
        .WithPortBinding(ClientPort, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server is ready"))
        .Build();

    public string Url => $"nats://{_container.Hostname}:{_container.GetMappedPublicPort(ClientPort)}";

    public NatsConnection Connect() => new(new NatsOpts { Url = Url });

    public static NatsJSContext JetStream(NatsConnection connection) => new(connection);

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
