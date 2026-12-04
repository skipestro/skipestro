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

    /// <summary>Folder under which each task gets its own git worktree.</summary>
    public string WorkspaceRoot { get; set; } = "data/workspaces";

    /// <summary>Repositories this worker can work on: name used in tasks to local clone path.</summary>
    public Dictionary<string, string> Repositories { get; set; } = [];

    /// <summary>Author of the commit the worker makes for changes the agent left uncommitted.</summary>
    public string GitAuthorName { get; set; } = "AgentSwarm";

    public string GitAuthorEmail { get; set; } = "agentswarm@localhost";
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
