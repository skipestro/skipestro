using AgentSwarm.Contracts;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace AgentSwarm.Messaging.Nats;

/// <summary>
/// JetStream streams and consumers of the swarm, created idempotently on start-up.
/// </summary>
public static class StreamTopology
{
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan EventsRetention = TimeSpan.FromDays(7);
    public static readonly TimeSpan AckWait = TimeSpan.FromSeconds(30);
    public const int MaxDeliver = 5;

    /// <summary>Consumer name of the master on the events stream.</summary>
    public const string MasterConsumer = "master";

    public static async Task EnsureStreamsAsync(INatsJSContext jetStream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jetStream);

        await jetStream.CreateOrUpdateStreamAsync(
            new StreamConfig(Subjects.CommandsStream, [Subjects.AllCommands])
            {
                Retention = StreamConfigRetention.Workqueue,
                Storage = StreamConfigStorage.File,
                DuplicateWindow = DuplicateWindow,
            },
            cancellationToken);

        await jetStream.CreateOrUpdateStreamAsync(
            new StreamConfig(Subjects.EventsStream, [Subjects.AllEvents])
            {
                Retention = StreamConfigRetention.Limits,
                Storage = StreamConfigStorage.File,
                MaxAge = EventsRetention,
                DuplicateWindow = DuplicateWindow,
            },
            cancellationToken);
    }

    public static string WorkerConsumer(string workerId) => $"worker-{workerId}";

    public static Task<INatsJSConsumer> EnsureWorkerConsumerAsync(
        INatsJSContext jetStream,
        string workerId,
        CancellationToken cancellationToken) =>
        EnsureConsumerAsync(
            jetStream,
            Subjects.CommandsStream,
            WorkerConsumer(workerId),
            Subjects.WorkerCommands(workerId),
            cancellationToken);

    public static Task<INatsJSConsumer> EnsureMasterConsumerAsync(
        INatsJSContext jetStream,
        CancellationToken cancellationToken) =>
        EnsureConsumerAsync(jetStream, Subjects.EventsStream, MasterConsumer, Subjects.AllEvents, cancellationToken);

    private static async Task<INatsJSConsumer> EnsureConsumerAsync(
        INatsJSContext jetStream,
        string stream,
        string name,
        string filterSubject,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jetStream);
        return await jetStream.CreateOrUpdateConsumerAsync(
            stream,
            new ConsumerConfig(name)
            {
                FilterSubject = filterSubject,
                AckPolicy = ConsumerConfigAckPolicy.Explicit,
                AckWait = AckWait,
                MaxDeliver = MaxDeliver,
            },
            cancellationToken);
    }
}
