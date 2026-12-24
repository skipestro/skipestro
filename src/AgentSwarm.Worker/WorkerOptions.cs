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

/// <summary>How a worker runs its agent sessions.</summary>
public enum AgentRuntimeKind
{
    /// <summary>Claude Agent SDK sessions in the Python sidecar, unattended.</summary>
    Sidecar,

    /// <summary>Claude Code in herdr terminals, where a person can answer it and take over.</summary>
    Hc,
}

/// <summary>
/// What an agent session may do and how it signs in, whichever way it is started, section "Agent". Settings files
/// from before this section name the same keys under "Sidecar"; they still count where "Agent" does not set them.
/// </summary>
public sealed class AgentOptions
{
    public const string Section = "Agent";

    // Not in appsettings.json: a default there would win over what an older settings file has under "Sidecar".
    private static readonly string[] DefaultTools = ["Read", "Write", "Edit", "Glob", "Grep", "Bash", "PowerShell"];

    public AgentRuntimeKind Runtime { get; set; } = AgentRuntimeKind.Sidecar;

    /// <summary>Tools the agent may use without asking; without any set, the ones a coding task needs.</summary>
    public List<string> AllowedTools { get; set; } = [];

    public string? PermissionMode { get; set; } = "acceptEdits";

    /// <summary>The model for tasks that name none; unset, Claude Code's own default.</summary>
    public string? Model { get; set; }

    /// <summary>Extra environment variables for the session, the Claude credentials among them.</summary>
    public Dictionary<string, string> Environment { get; set; } = [];

    /// <summary>Fills these options from a node's configuration.</summary>
    public void Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.GetSection(SidecarOptions.Section).Bind(this);
        var section = configuration.GetSection(Section);
        if (section.GetSection(nameof(AllowedTools)).GetChildren().Any())
        {
            // Binding appends to a list that already has entries.
            AllowedTools = [];
        }

        section.Bind(this);
        if (AllowedTools.Count == 0)
        {
            AllowedTools = [.. DefaultTools];
        }
    }
}

/// <summary>How to start the agent sidecar and when to stop it, section "Sidecar".</summary>
public sealed class SidecarOptions
{
    public const string Section = "Sidecar";

    /// <summary>
    /// Executable that starts the sidecar: by default the one an installed sidecar puts on the PATH. A run from
    /// the source tree goes through uv instead (appsettings.Development.json); the installer names the program.
    /// </summary>
    public string Command { get; set; } = "agentswarm-sidecar";

    // Collections start empty: configuration binding appends to a pre-filled list instead of replacing it.
    public List<string> Arguments { get; set; } = [];

    /// <summary>
    /// Turns a session may take. Like <see cref="MaxBudgetUsd"/> it is a ceiling against a session that
    /// runs away, not a budget for the task: set high enough that a real feature fits under it.
    /// </summary>
    public int? MaxTurns { get; set; } = 500;

    /// <summary>What a session may cost, as Claude Code reckons it; on a subscription the reckoning only.</summary>
    public decimal? MaxBudgetUsd { get; set; } = 100m;

    /// <summary>Time given to the sidecar to stop after a cancel before it is killed.</summary>
    public TimeSpan CancelGracePeriod { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>How to run sessions in herdr terminals, section "Hc"; used with <see cref="AgentRuntimeKind.Hc"/>.</summary>
public sealed class HcOptions
{
    public const string Section = "Hc";

    /// <summary>herdr-core's program, by default the one on the PATH.</summary>
    public string Command { get; set; } = "hc";

    /// <summary>Arguments put before herdr-core's own.</summary>
    public List<string> Arguments { get; set; } = [];

    /// <summary>
    /// Claude Code's program, looked up by herdr-core. It has to be an executable: the script npm installs on
    /// Windows would take the prompt apart.
    /// </summary>
    public string Claude { get; set; } = "claude";

    /// <summary>Id of the herdr space the terminals appear in, a tab per task.</summary>
    public string Space { get; set; } = "agentswarm";

    /// <summary>How long a session may take to start before its task fails with what the terminal shows.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromMinutes(1);
}
