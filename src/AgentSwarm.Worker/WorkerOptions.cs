namespace AgentSwarm.Worker;

/// <summary>Settings of a worker node, section "Worker".</summary>
public sealed class WorkerOptions
{
    public const string Section = "Worker";

    /// <summary>Id of this worker; letters, digits, '-' and '_' only.</summary>
    public string Id { get; set; } = "worker-1";

    public string DatabasePath { get; set; } = "data/worker.db";

    public string NatsUrl { get; set; } = "nats://localhost:4222";

    /// <summary>How many tasks this worker runs at once.</summary>
    public int Slots { get; set; } = 1;

    /// <summary>
    /// Folder holding the cached clones (<c>cache/</c>) and the tasks' working copies (<c>tasks/</c>).
    /// </summary>
    public string WorkspaceRoot { get; set; } = "data/workspaces";

    /// <summary>
    /// Repositories this worker serves, by the name the master's catalog gives them, with the
    /// credentials to reach them. Where to clone them from comes with each task.
    /// </summary>
    public Dictionary<string, RepositoryAccess> Repositories { get; set; } = [];
}

/// <summary>How a worker reaches one repository.</summary>
public sealed class RepositoryAccess
{
    /// <summary>
    /// Private SSH key (a deploy key with write access) used for fetch and push; empty to use
    /// git's own configuration, e.g. for a local path.
    /// </summary>
    public string? SshKeyPath { get; set; }
}

/// <summary>How to start the agent sidecar and what the session may do, section "Sidecar".</summary>
public sealed class SidecarOptions
{
    public const string Section = "Sidecar";

    /// <summary>Executable that starts the sidecar.</summary>
    public string Command { get; set; } = "uv";

    // Collections start empty: configuration binding appends to a pre-filled list
    // instead of replacing it. Defaults live in appsettings.json.
    public List<string> Arguments { get; set; } = [];

    /// <summary>Tools the agent may use without asking.</summary>
    public List<string> AllowedTools { get; set; } = [];

    public string? PermissionMode { get; set; } = "acceptEdits";

    public int? MaxTurns { get; set; } = 50;

    public decimal? MaxBudgetUsd { get; set; } = 5m;

    public string? Model { get; set; }

    /// <summary>Extra environment variables for the sidecar process.</summary>
    public Dictionary<string, string> Environment { get; set; } = [];

    /// <summary>Time given to the sidecar to stop after a cancel before it is killed.</summary>
    public TimeSpan CancelGracePeriod { get; set; } = TimeSpan.FromSeconds(10);
}
