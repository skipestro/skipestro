namespace AgentSwarm.Master;

/// <summary>Settings of the master node, section "Master".</summary>
public sealed class MasterOptions
{
    public const string Section = "Master";

    /// <summary>Sender id of the master's messages.</summary>
    public string NodeId { get; set; } = "master";

    public string DatabasePath { get; set; } = "data/master.db";

    public string NatsUrl { get; set; } = "nats://localhost:4222";

    /// <summary>How often the scheduler looks for queued tasks.</summary>
    public TimeSpan SchedulerInterval { get; set; } = TimeSpan.FromSeconds(1);
}
