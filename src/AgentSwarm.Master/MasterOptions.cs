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

    /// <summary>The repository catalog: the name tasks and workers use, to where the repository lives.</summary>
    public Dictionary<string, CatalogRepository> Repositories { get; set; } = [];
}

/// <summary>One repository of the catalog.</summary>
public sealed class CatalogRepository
{
    /// <summary>Clone URL the workers fetch from and push to.</summary>
    public string Url { get; set; } = "";

    /// <summary>Branch new task branches start from and pull requests target.</summary>
    public string BaseBranch { get; set; } = "main";
}
