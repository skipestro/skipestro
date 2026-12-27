using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Nats;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSwarm.Cli.Masters;

/// <summary>The messages between the master and its workers that NATS holds.</summary>
internal interface ISwarmMessages
{
    /// <summary>Whose messages have not been taken yet, or null if all have.</summary>
    Task<string?> WaitingAsync();

    /// <summary>Removes the streams with all they hold; the master makes them anew.</summary>
    Task RemoveAsync();
}

/// <summary>Reaches NATS as the master does, with the master's own key.</summary>
/// <param name="keyPath">The file of that key; without one the server is taken to ask for none.</param>
internal sealed class SwarmMessages(string url, string keyPath) : ISwarmMessages
{
    private static readonly string[] Streams = [Subjects.CommandsStream, Subjects.EventsStream];

    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);

    // Of the consumers, not of the streams: those keep events that were taken, and commands that were given up on.
    public Task<string?> WaitingAsync() => AskAsync(async (jetStream, cancellationToken) =>
    {
        foreach (var stream in Streams)
        {
            try
            {
                await foreach (var consumer in jetStream.ListConsumersAsync(stream, cancellationToken))
                {
                    if (consumer.Info.NumPending > 0 || consumer.Info.NumAckPending > 0)
                    {
                        return consumer.Info.Name;
                    }
                }
            }
            catch (NatsJSApiException ex) when (ex.Error.Code == 404)
            {
                // No stream, no messages.
            }
        }

        return null;
    });

    // Emptied streams would still know the ids of the last messages, and drop those that a database from before sends again.
    public Task RemoveAsync() => AskAsync(async (jetStream, cancellationToken) =>
    {
        foreach (var stream in Streams)
        {
            try
            {
                await jetStream.DeleteStreamAsync(stream, cancellationToken);
            }
            catch (NatsJSApiException ex) when (ex.Error.Code == 404)
            {
                // Removed by a try before.
            }
        }

        return true;
    });

    private async Task<T> AskAsync<T>(Func<INatsJSContext, CancellationToken, Task<T>> ask)
    {
        var options = new NatsOpts { Url = url, Name = "agentswarm" };
        await using var connection = new NatsConnection(File.Exists(keyPath) ? NatsKey.Load(keyPath).SignIn(options) : options);
        using var limit = new CancellationTokenSource(Timeout);
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(limit.Token);
            return await ask(new NatsJSContext(connection), limit.Token);
        }
        catch (Exception ex) when (ex is NatsException or OperationCanceledException)
        {
            throw new CliException($"NATS at {url} did not do what was asked: {(ex is NatsException ? ex.GetBaseException().Message : "it does not answer")}.");
        }
    }
}
