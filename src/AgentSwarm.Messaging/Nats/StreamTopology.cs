using AgentSwarm.Contracts;
using Microsoft.Extensions.Logging;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace AgentSwarm.Messaging.Nats;

/// <summary>
/// JetStream streams and consumers of the swarm. The master alone creates them, idempotently: a worker that could would also be able
/// to read what is meant for others.
/// </summary>
public static class StreamTopology
{
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan EventsRetention = TimeSpan.FromDays(7);
    public static readonly TimeSpan AckWait = TimeSpan.FromSeconds(30);
    public const int MaxDeliver = 5;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>Consumer name of the master on the events stream.</summary>
    public const string MasterConsumer = "master";

    public static async Task EnsureStreamsAsync(INatsJSContext jetStream, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jetStream);

        await UntilAnsweredAsync(
            () => jetStream.CreateOrUpdateStreamAsync(
                new StreamConfig(Subjects.CommandsStream, [Subjects.AllCommands])
                {
                    Retention = StreamConfigRetention.Workqueue,
                    Storage = StreamConfigStorage.File,
                    DuplicateWindow = DuplicateWindow,
                },
                cancellationToken),
            logger,
            cancellationToken);

        await UntilAnsweredAsync(
            () => jetStream.CreateOrUpdateStreamAsync(
                new StreamConfig(Subjects.EventsStream, [Subjects.AllEvents])
                {
                    Retention = StreamConfigRetention.Limits,
                    Storage = StreamConfigStorage.File,
                    MaxAge = EventsRetention,
                    DuplicateWindow = DuplicateWindow,
                },
                cancellationToken),
            logger,
            cancellationToken);
    }

    public static string WorkerConsumer(string workerId) => $"worker-{workerId}";

    public static Task<INatsJSConsumer> EnsureWorkerConsumerAsync(
        INatsJSContext jetStream,
        string workerId,
        ILogger logger,
        CancellationToken cancellationToken) =>
        EnsureConsumerAsync(
            jetStream,
            Subjects.CommandsStream,
            WorkerConsumer(workerId),
            Subjects.WorkerCommands(workerId),
            logger,
            cancellationToken);

    /// <summary>The consumer of a worker's commands, which the master has made once it has taken the worker in.</summary>
    public static async Task<INatsJSConsumer> GetWorkerConsumerAsync(
        INatsJSContext jetStream, string workerId, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jetStream);
        return await UntilAnsweredAsync(
            () => jetStream.GetConsumerAsync(Subjects.CommandsStream, WorkerConsumer(workerId), cancellationToken), logger, cancellationToken);
    }

    public static Task<INatsJSConsumer> EnsureMasterConsumerAsync(
        INatsJSContext jetStream,
        ILogger logger,
        CancellationToken cancellationToken) =>
        EnsureConsumerAsync(jetStream, Subjects.EventsStream, MasterConsumer, Subjects.AllEvents, logger, cancellationToken);

    private static async Task<INatsJSConsumer> EnsureConsumerAsync(
        INatsJSContext jetStream,
        string stream,
        string name,
        string filterSubject,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jetStream);
        return await UntilAnsweredAsync(
            () => jetStream.CreateOrUpdateConsumerAsync(
                stream,
                new ConsumerConfig(name)
                {
                    FilterSubject = filterSubject,
                    AckPolicy = ConsumerConfigAckPolicy.Explicit,
                    AckWait = AckWait,
                    MaxDeliver = MaxDeliver,
                },
                cancellationToken),
            logger,
            cancellationToken);
    }

    /// <summary>
    /// Repeats a request until the server answers it. One sent just as the connection drops gets no answer, and
    /// failing for that would end the node. What the server refuses still fails.
    /// </summary>
    private static async Task<T> UntilAnsweredAsync<T>(Func<ValueTask<T>> request, ILogger logger, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return await request();
            }
            catch (NatsJSApiNoResponseException ex)
            {
                logger.LogWarning("NATS did not answer while the streams were set up ({Reason}); trying again.", ex.Message);
                await Task.Delay(RetryDelay, cancellationToken);
            }
        }
    }
}
