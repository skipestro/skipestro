using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Skipestro.Cli.Components;
using Skipestro.Cli.Masters;
using Skipestro.Contracts;
using Skipestro.Messaging.Nats;
using Skipestro.Messaging.Tests;

namespace Skipestro.Cli.Tests;

[Trait("Needs", "Docker")]
public sealed class SwarmMessagesTests : IAsyncLifetime
{
    private readonly NatsServer _nats = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public ValueTask DisposeAsync() => _nats.DisposeAsync();

    [Fact]
    public async Task Messages_are_waited_for_and_removed_with_the_memory_of_them_but_components_stay()
    {
        var messages = new SwarmMessages(_nats.Url, "no key");
        Assert.Null(await messages.WaitingAsync());
        await messages.RemoveAsync();

        await using var connection = _nats.Connect();
        var jetStream = NatsServer.JetStream(connection);
        await StreamTopology.EnsureStreamsAsync(jetStream, NullLogger.Instance, Ct);
        var worker = await StreamTopology.EnsureWorkerConsumerAsync(jetStream, "w1", NullLogger.Instance, Ct);
        await using var components = new NatsComponentStore(new Uri(_nats.Url), "no key");
        await components.WriteAsync("index", [7], Ct);
        Assert.Null(await messages.WaitingAsync());

        Assert.False(await SendAsync(jetStream));
        Assert.Equal("worker-w1", await messages.WaitingAsync());
        var message = await worker.NextAsync(NatsRawSerializer<byte[]>.Default, cancellationToken: Ct);
        // Taken but not done with.
        Assert.Equal("worker-w1", await messages.WaitingAsync());
        await message!.AckAsync(new AckOpts { DoubleAck = true }, Ct);
        Assert.Null(await messages.WaitingAsync());

        // An outbox from before sends the same message again, which has to arrive.
        Assert.True(await SendAsync(jetStream));
        await messages.RemoveAsync();
        await StreamTopology.EnsureStreamsAsync(jetStream, NullLogger.Instance, Ct);
        Assert.False(await SendAsync(jetStream));
        Assert.Equal([7], await components.ReadAsync("index", Ct));
    }

    [Fact]
    public async Task Server_that_does_not_answer_is_told_of()
    {
        await _nats.PauseAsync(Ct);
        var messages = new SwarmMessages(_nats.Url, "no key") { Timeout = TimeSpan.FromSeconds(2) };
        await Assert.ThrowsAsync<CliException>(messages.WaitingAsync);
        await _nats.UnpauseAsync(Ct);
    }

    /// <returns>Whether the stream took it for one it had already.</returns>
    private static async Task<bool> SendAsync(NatsJSContext jetStream) => (await jetStream.PublishAsync<byte[]>(
        Subjects.WorkerCommands("w1"), [1], NatsRawSerializer<byte[]>.Default, new NatsJSPubOpts { MsgId = "one" }, cancellationToken: Ct)).Duplicate;
}
