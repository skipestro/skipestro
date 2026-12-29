namespace Skipestro.Worker;

/// <summary>Settings of a worker node, section "Worker".</summary>
public sealed class WorkerOptions
{
    public const string Section = "Worker";

    /// <summary>Id of this worker; letters, digits, '-' and '_' only.</summary>
    public string Id { get; set; } = "worker-1";

    public string DatabasePath { get; set; } = "data/worker.db";

    public string NatsUrl { get; set; } = "nats://localhost:4222";

    /// <summary>
    /// The worker's own key for NATS (<see cref="Messaging.Nats.NatsKey"/>), which it makes itself; unset, <c>nats.key</c> next to the
    /// database. <c>skipestro worker add</c> looks for its public half there too.
    /// </summary>
    public string? NatsKeyPath { get; set; }

    internal string ResolvedNatsKeyPath => Path.GetFullPath(NatsKeyPath ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!, "nats.key"));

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
    /// Folder with this worker's components, one folder each; unset, <c>components/</c> next to the database.
    /// </summary>
    public string? ComponentsPath { get; set; }

    /// <summary>How often the agents and components are checked; the master is told if anything changed.</summary>
    public TimeSpan ComponentCheckInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long the check of a component may run before it counts as not ready.</summary>
    public TimeSpan ComponentCheckTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Repositories this worker is limited to, each alone, by the name the master's catalog gives them, with the
    /// credentials to reach them. With no <see cref="Workspaces"/> either it takes tasks on all of the catalog.
    /// Where to clone them from comes with each task.
    /// </summary>
    public Dictionary<string, RepositoryAccess> Repositories { get; set; } = [];

    /// <summary>
    /// Workspaces of the master's catalog this worker is limited to, with every repository in them. Being allowed a
    /// workspace does not allow tasks on its repositories alone, nor the other way round.
    /// </summary>
    public List<string> Workspaces { get; set; } = [];

    /// <summary>Why this worker may not run a task on the workspace, or without one on the repositories; null if it may.</summary>
    public string? RefusalOf(string? workspace, IEnumerable<string> repositories) =>
        Repositories.Count + Workspaces.Count == 0
            ? null
            : workspace is not null
            ? Workspaces.Contains(workspace, StringComparer.Ordinal) ? null : $"Workspace '{workspace}' is not configured on this worker."
            : repositories.FirstOrDefault(name => !Repositories.ContainsKey(name)) is { } missing
            ? $"Repository '{missing}' is not configured on this worker."
            : null;

    /// <summary>
    /// The SSH key for a repository: its own if it names one, else the machine's, as for a repository
    /// that comes with a workspace; null for none.
    /// </summary>
    public string? SshKeyFor(string repository)
    {
        var key = Repositories.GetValueOrDefault(repository)?.SshKeyPath ?? SshKeyPath;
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

/// <summary>How to run sessions in herdr terminals, section "Hc".</summary>
public sealed class HcOptions
{
    public const string Section = "Hc";

    /// <summary>herdr-core's program, by default the one on the PATH.</summary>
    public string Command { get; set; } = "hc";

    /// <summary>Arguments put before herdr-core's own.</summary>
    public List<string> Arguments { get; set; } = [];

    /// <summary>Environment variables for the sessions of every agent; an agent's own settings win.</summary>
    public Dictionary<string, string> Environment { get; set; } = [];

    /// <summary>Id of the herdr space the terminals appear in, a tab per task.</summary>
    public string Space { get; set; } = "skipestro";

    /// <summary>How long a session may take to start before its task fails with what the terminal shows.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromMinutes(1);
}
