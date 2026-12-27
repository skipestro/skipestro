using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Worker.Agents.Hc;
using Microsoft.Extensions.Options;
using NATS.Client.Core;

namespace AgentSwarm.Worker.Updates;

/// <summary>
/// Whether this version would run here: its migrations, on the copy of the database it is given, the settings, herdr-core,
/// NATS, and whether the master would take it in. Nothing of the worker's own work is started, as that would take commands
/// from the worker that is running, send its messages again and close its session's terminal.
/// </summary>
/// <remarks>The version before this one runs it, so the argument and the meaning of its exit code are not to change.</remarks>
internal static class SelfCheck
{
    public const string Command = "check";

    private const int Attempts = 3;
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Throws if it would not.</summary>
    public static async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetServices<IHostedService>().OfType<DatabaseInitializer>().Single().StartAsync(cancellationToken);
        var id = services.GetRequiredService<IOptions<WorkerOptions>>().Value.Id;
        await services.GetRequiredService<HcClient>().ListAsync(HcAgentRuntime.WorkerLabel, id, cancellationToken);

        var nats = services.GetRequiredService<INatsConnection>();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var reply = await nats.RequestAsync(
                    Subjects.Check(id),
                    ProtocolJson.Serialize(new CheckRequest(id, Protocol.Version, NodeVersion.Current)),
                    requestSerializer: NatsRawSerializer<byte[]>.Default,
                    replySerializer: NatsRawSerializer<byte[]>.Default,
                    replyOpts: new NatsSubOpts { Timeout = AnswerTimeout },
                    cancellationToken: cancellationToken);
                var answer = ProtocolJson.Deserialize<RegisterReply>(reply.Data ?? []);
                if (!answer.Accepted)
                {
                    throw new InvalidOperationException($"The master would refuse it: {answer.Reason}");
                }

                return;
            }
            catch (NatsException) when (attempt < Attempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (NatsException ex)
            {
                throw new InvalidOperationException($"The master does not answer it: {ex.Message}", ex);
            }
        }
    }
}
