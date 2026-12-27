using AgentSwarm.Master.Usage;

namespace AgentSwarm.Master;

/// <summary>Settings of the master node, section "Master".</summary>
public sealed class MasterOptions
{
    public const string Section = "Master";

    /// <summary>Sender id of the master's messages.</summary>
    public string NodeId { get; set; } = "master";

    public string DatabasePath { get; set; } = "data/master.db";

    public string NatsUrl { get; set; } = "nats://localhost:4222";

    /// <summary>
    /// How long a worker shows online after its last heartbeat or registration; three of its heartbeats, sent
    /// every 15 s, by default.
    /// </summary>
    public TimeSpan WorkerOfflineAfter { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>How the master keeps the workers running that it was told to run.</summary>
    public SupervisorOptions Supervisor { get; set; } = new();

    /// <summary>How the master brings those workers to its own version.</summary>
    public UpdateOptions Updates { get; set; } = new();

    /// <summary>Where newer versions of the master itself come from.</summary>
    public ReleaseOptions Releases { get; set; } = new();

    /// <summary>How often the scheduler looks for queued tasks.</summary>
    public TimeSpan SchedulerInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The repository catalog: the name tasks and workers use, to where the repository lives.</summary>
    public Dictionary<string, CatalogRepository> Repositories { get; set; } = [];

    /// <summary>Repositories worked on together, by name: a root repository with members inside it.</summary>
    public Dictionary<string, CatalogWorkspace> Workspaces { get; set; } = [];

    /// <summary>The components a task needs: what its workspace, if any, each of its repositories and the task itself require, each once.</summary>
    internal IReadOnlyList<string> RequiredComponents(string? workspace, IEnumerable<string> repositories, IEnumerable<string>? own = null) =>
        (workspace is null ? [] : Workspaces.GetValueOrDefault(workspace)?.Requires ?? [])
            .Concat(repositories.SelectMany(name => Repositories.GetValueOrDefault(name)?.Requires ?? []))
            .Concat(own ?? [])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>The forges the catalog refers to, by name.</summary>
    public Dictionary<string, ForgeOptions> Forges { get; set; } = [];

    /// <summary>
    /// Prefix of the issue labels that pick a workspace task's members: <c>repo:backend</c> on an
    /// issue asks for the member <c>backend</c>.
    /// </summary>
    public string MemberLabelPrefix { get; set; } = "repo:";

    /// <summary>
    /// Prefix of the issue label that picks the model a task runs on: <c>model:haiku</c> on an issue
    /// runs its task on Haiku.
    /// </summary>
    public string ModelLabelPrefix { get; set; } = "model:";

    /// <summary>
    /// Prefix of the issue labels that name components a task needs beyond what the catalog requires: <c>requires:gpu</c>
    /// on an issue has its task wait for a worker with the component <c>gpu</c>.
    /// </summary>
    public string RequirementLabelPrefix { get; set; } = "requires:";

    /// <summary>The agent of a task that names none, by its name in the workers' settings.</summary>
    public string DefaultAgent { get; set; } = "claude";

    /// <summary>
    /// The model of a task that names none, as <see cref="DefaultAgent"/> takes it: for Claude Code an alias such as
    /// <c>sonnet</c> or a full model id. Without one, the worker's settings decide, and without those the agent; so
    /// they do for a task on another agent, which may not know this model.
    /// </summary>
    public string? DefaultModel { get; set; }

    /// <summary>
    /// The model of a task that names none and works across a workspace: an issue in its root, with members
    /// in the working copy. Such work weighs more than a change in one repository, which is what a task on a
    /// single member is even though it runs under the root. Without one, <see cref="DefaultModel"/>.
    /// </summary>
    public string? WorkspaceModel { get; set; }

    /// <summary>
    /// How a task's branches are named where a repository's catalog entry says nothing: a template of
    /// <see cref="Tasks.BranchNames.Placeholders"/>, such as <c>agent/{issue}-{slug}</c>. A task the template
    /// gives no name, one without an issue for that example, has its branch named by <see cref="Tasks.BranchNames.Fallback"/>
    /// unless a name comes with it.
    /// </summary>
    public string BranchTemplate { get; set; } = "agent/{taskId}";

    /// <summary>How often each forge is written to: opening pull requests, updating issues.</summary>
    public TimeSpan ForgeSyncInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How often issues assigned to the master's forge user are looked for.</summary>
    public TimeSpan IssuePollInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How often open pull requests are checked for merges and reviews.</summary>
    public TimeSpan PullRequestPollInterval { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Token prices by model id, which the cost of every model response is reckoned by as it is recorded. A
    /// model missing here gets no cost. On a subscription the cost is only what the tokens would have cost.
    /// </summary>
    public Dictionary<string, ModelPrice> Pricing { get; set; } = [];

    /// <summary>The MCP server at /mcp, through which an agent such as Claude Code drives tasks.</summary>
    public McpOptions Mcp { get; set; } = new();

    /// <summary>How the master keeps its SSH tunnels to workers' machines; which ones is in its database.</summary>
    public TunnelOptions Tunnels { get; set; } = new();
}

/// <summary>The programs and timing of the master's SSH tunnels.</summary>
public sealed class TunnelOptions
{
    /// <summary>The ssh program; empty for the system's own.</summary>
    public string SshCommand { get; set; } = "";

    /// <summary>The ssh-keygen program; empty for the system's own.</summary>
    public string SshKeygenCommand { get; set; } = "";

    /// <summary>How long after a failed or lost connection the next is tried.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The program set, or else Windows' own OpenSSH rather than whichever the PATH has first, such as Git's.</summary>
    internal static string Program(string command, string name)
    {
        if (!string.IsNullOrWhiteSpace(command))
        {
            return command;
        }

        var own = Path.Combine(Environment.SystemDirectory, "OpenSSH", $"{name}.exe");
        return OperatingSystem.IsWindows() && File.Exists(own) ? own : name;
    }
}

/// <summary>When a worker that went offline is started again.</summary>
public sealed class SupervisorOptions
{
    /// <summary>How often the workers are looked at.</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a command to a worker's machine may take.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(75);

    /// <summary>
    /// How long a worker has to register after a start; doubled with every start after which it did not stay. One that
    /// waits longer for Docker is not started twice, but is told of as not reaching the master until it registers.
    /// </summary>
    public TimeSpan StartDelay { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long after a start a worker still online counts as staying.</summary>
    public TimeSpan StableAfter { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>After how many starts in a row without staying a worker is left to a person.</summary>
    public int MaxStarts { get; set; } = 5;

    /// <summary>How long after a machine did not take the command the next is tried.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>Where the master looks for its own next version. The updater reads the source from the same settings file.</summary>
public sealed class ReleaseOptions
{
    /// <summary>
    /// A folder or an address (https, or http on localhost) with the files deploy/publish.ps1 writes to <c>release</c>;
    /// without one the master is updated by its installer only.
    /// </summary>
    public string? Source { get; set; }

    /// <summary>The file the updater tells its progress in; the installer sets it.</summary>
    public string? StatusPath { get; set; }

    /// <summary>How often it is looked for.</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>How long the steps of a worker's change to another version may take.</summary>
public sealed class UpdateOptions
{
    /// <summary>How often the changes are gone on with.</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>For fetching and trying the version, which gives up by itself after 20 minutes.</summary>
    public TimeSpan PrepareTimeout { get; set; } = TimeSpan.FromMinutes(25);

    /// <summary>For closing the worker, copying its database and starting the new version.</summary>
    public TimeSpan SwitchTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long the new version has to register after that, waiting for Docker included.</summary>
    public TimeSpan RegisterTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long after a machine or NATS could not be reached the step is tried again.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>The master's MCP server.</summary>
public sealed class McpOptions
{
    /// <summary>Whether /mcp is served; like the HTTP API it has no authentication.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often wait_for_task looks at the task it waits for.</summary>
    public TimeSpan WaitPollInterval { get; set; } = TimeSpan.FromSeconds(1);
}

/// <summary>One forge: where it is and how the master's bot user signs in.</summary>
public sealed class ForgeOptions
{
    /// <summary>Kind of forge, by which its adapter is chosen; only <c>forgejo</c> for now.</summary>
    public string Type { get; set; } = "forgejo";

    /// <summary>Web address of the forge, e.g. https://forge.example/.</summary>
    public string Url { get; set; } = "";

    /// <summary>API token of the bot user.</summary>
    public string Token { get; set; } = "";
}

/// <summary>One repository of the catalog.</summary>
public sealed class CatalogRepository
{
    /// <summary>Clone URL the workers fetch from and push to.</summary>
    public string Url { get; set; } = "";

    /// <summary>Branch new task branches start from and pull requests target.</summary>
    public string BaseBranch { get; set; } = "main";

    /// <summary>How this repository's task branches are named; empty for <see cref="MasterOptions.BranchTemplate"/>.</summary>
    public string? BranchTemplate { get; set; }

    /// <summary>Name of the forge in <see cref="MasterOptions.Forges"/>; empty for a repository without one.</summary>
    public string? Forge { get; set; }

    /// <summary>The repository's path on its forge, e.g. <c>team/app</c>.</summary>
    public string? Project { get; set; }

    /// <summary>
    /// The workspace in <see cref="MasterOptions.Workspaces"/> this repository's own tasks run in; when
    /// empty, the workspace whose root it is, if any. A repository with neither is worked on alone.
    /// </summary>
    public string? Workspace { get; set; }

    /// <summary>Components a worker needs for tasks with this repository, by name, such as <c>docker</c> or <c>windows</c>.</summary>
    public List<string> Requires { get; set; } = [];
}

/// <summary>
/// A root repository with member repositories cloned into fixed folders inside it. The root carries
/// what the members share (agent instructions, scripts, docs) and is always part of a task.
/// </summary>
public sealed class CatalogWorkspace
{
    /// <summary>The root repository's name in the catalog.</summary>
    public string Root { get; set; } = "";

    /// <summary>Member repositories by catalog name, each to its folder inside the root, e.g. <c>backend</c>.</summary>
    public Dictionary<string, string> Members { get; set; } = [];

    /// <summary>The members a task in the root gets when it names none.</summary>
    public List<string> DefaultMembers { get; set; } = [];

    /// <summary>Per member, the members its tests need; a task on it gets those too.</summary>
    public Dictionary<string, List<string>> TestDependencies { get; set; } = [];

    /// <summary>Components a worker needs for any task in this workspace, beyond those its repositories require.</summary>
    public List<string> Requires { get; set; } = [];
}
