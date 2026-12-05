namespace AgentSwarm.Worker;

/// <summary>Settings of a worker node, section "Worker".</summary>
public sealed class WorkerOptions
{
    public const string Section = "Worker";

    /// <summary>Id of this worker; letters, digits, '-' and '_' only.</summary>
    public string Id { get; set; } = "worker-1";

    public string DatabasePath { get; set; } = "data/worker.db";

    public string NatsUrl { get; set; } = "nats://localhost:4222";

    /// <summary>
    /// Folder holding the cached clones (<c>cache/</c>) and the tasks' working copies (<c>tasks/</c>).
    /// </summary>
    public string WorkspaceRoot { get; set; } = "data/workspaces";

    /// <summary>
    /// Private SSH key of this machine, used for fetch and push in every repository that names no key of its
    /// own. Its public half is added once to the forge account the worker acts as.
    /// </summary>
    public string? SshKeyPath { get; set; }

    /// <summary>How often the worker tells the master that it is alive.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a repository hook may run before it is stopped and its task fails.</summary>
    public TimeSpan HookTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Repositories this worker serves, by the name the master's catalog gives them, with the
    /// credentials to reach them. Where to clone them from comes with each task.
    /// </summary>
    public Dictionary<string, RepositoryAccess> Repositories { get; set; } = [];

    /// <summary>
    /// The SSH key for a repository: its own if it names one, the machine's otherwise; null for none.
    /// </summary>
    public string? SshKeyFor(string repository)
    {
        if (!Repositories.TryGetValue(repository, out var access))
        {
            throw new InvalidOperationException($"Repository '{repository}' is not configured on this worker.");
        }

        var key = access.SshKeyPath ?? SshKeyPath;
        return string.IsNullOrWhiteSpace(key) ? null : key;
    }
}

/// <summary>How a worker reaches one repository.</summary>
public sealed class RepositoryAccess
{
    /// <summary>
    /// Private SSH key (a deploy key with write access) used for fetch and push instead of the machine's;
    /// empty to use git's own configuration, e.g. for a local path. Unset, the machine's key applies.
    /// </summary>
    public string? SshKeyPath { get; set; }
}

/// <summary>How to start the agent sidecar and what the session may do, section "Sidecar".</summary>
public sealed class SidecarOptions
{
    public const string Section = "Sidecar";

    /// <summary>
    /// Executable that starts the sidecar: by default the one an installed sidecar puts on the PATH. A run from
    /// the source tree goes through uv instead (appsettings.Development.json); the installer names the program.
    /// </summary>
    public string Command { get; set; } = "agentswarm-sidecar";

    // Collections start empty: configuration binding appends to a pre-filled list
    // instead of replacing it. Defaults live in appsettings.json.
    public List<string> Arguments { get; set; } = [];

    /// <summary>Tools the agent may use without asking.</summary>
    public List<string> AllowedTools { get; set; } = [];

    public string? PermissionMode { get; set; } = "acceptEdits";

    /// <summary>
    /// Turns a session may take. Like <see cref="MaxBudgetUsd"/> it is a ceiling against a session that
    /// runs away, not a budget for the task: set high enough that a real feature fits under it.
    /// </summary>
    public int? MaxTurns { get; set; } = 500;

    /// <summary>What a session may cost, as Claude Code reckons it; on a subscription the reckoning only.</summary>
    public decimal? MaxBudgetUsd { get; set; } = 100m;

    public string? Model { get; set; }

    /// <summary>Extra environment variables for the sidecar process.</summary>
    public Dictionary<string, string> Environment { get; set; } = [];

    /// <summary>Time given to the sidecar to stop after a cancel before it is killed.</summary>
    public TimeSpan CancelGracePeriod { get; set; } = TimeSpan.FromSeconds(10);
}
