using Skipestro.Master.Usage;

namespace Skipestro.Master;

/// <summary>Settings of the master node, section "Master".</summary>
public sealed class MasterOptions
{
    public const string Section = "Master";

    /// <summary>Sender id of the master's messages.</summary>
    public string NodeId { get; set; } = "master";

    public string DatabasePath { get; set; } = "data/master.db";

    /// <summary>
    /// The file with the key of the API (<see cref="ApiKey"/>); by default in a folder of its own beside the database. The installer names
    /// one that the person at the machine can read too.
    /// </summary>
    public string? ApiKeyPath { get; set; }

    public string NatsUrl { get; set; } = "nats://localhost:4222";

    /// <summary>Who NATS lets in, which the master decides where it is given the server's file for it.</summary>
    public NatsAccessOptions NatsAccess { get; set; } = new();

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

    /// <summary>
    /// The repository catalog: the name tasks and workers use, to where the repository lives. Like the workspaces and forges it is
    /// only taken over into the database, once (<see cref="Catalog.CatalogService"/>); what counts is there.
    /// </summary>
    public Dictionary<string, CatalogRepository> Repositories { get; set; } = [];

    /// <summary>Repositories worked on together, by name: a root repository with members inside it.</summary>
    public Dictionary<string, CatalogWorkspace> Workspaces { get; set; } = [];

    /// <summary>The forges the catalog refers to, by name.</summary>
    public Dictionary<string, ForgeOptions> Forges { get; set; } = [];

    /// <summary>
    /// The label that has an open issue taken as a draft, once; case does not matter. Empty for none: issues are then
    /// only taken one by one, on request.
    /// </summary>
    public string ImportLabel { get; set; } = "";

    /// <summary>
    /// Prefix of the issue label that puts the task on another repository than the issue's: <c>repo:backend</c>.
    /// </summary>
    public string RepositoryLabelPrefix { get; set; } = "repo:";

    /// <summary>
    /// Prefix of the issue label that puts the task on a whole workspace, <c>workspace:shop</c>, which must have the
    /// issue's repository in it.
    /// </summary>
    public string WorkspaceLabelPrefix { get; set; } = "workspace:";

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
    /// The model of a task on a workspace that names none, since such work weighs more than a change in one
    /// repository. Without one, <see cref="DefaultModel"/>.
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

    /// <summary>How often the issues of tasks, and those with <see cref="ImportLabel"/>, are looked at.</summary>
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

/// <summary>Where the master writes who may do what in NATS, and the key it hands out with it.</summary>
public sealed class NatsAccessOptions
{
    /// <summary>
    /// The file the server's configuration includes. Without one the server lets everybody in who reaches it and the master uses no key,
    /// as in development.
    /// </summary>
    public string? File { get; set; }

    /// <summary>
    /// The key <c>skipestro components</c> connects with, which the master makes; by default beside the database. The installer names a
    /// file that the person at the machine can read too.
    /// </summary>
    public string? ComponentsKeyPath { get; set; }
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
    /// A repository on GitHub, with <c>#prereleases</c> after its address if these count too, or a folder or an address (https, or
    /// http on localhost) with the files deploy/publish.ps1 writes to <c>release</c>;
    /// without one the master tells of no newer version.
    /// </summary>
    public string? Source { get; set; }

    /// <summary>How often it is looked for. GitHub answers an address 60 times in an hour.</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromMinutes(10);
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

/// <summary>One forge: where it is and how the master signs in.</summary>
public sealed class ForgeOptions
{
    /// <summary>Kind of forge, by which its adapter is chosen: <c>forgejo</c> or <c>github</c>.</summary>
    public string Type { get; set; } = "forgejo";

    /// <summary>Web address of the forge, e.g. https://forge.example/.</summary>
    public string Url { get; set; } = "";

    /// <summary>API token of the bot user, or the private key of the app <see cref="AppId"/> names, in PEM.</summary>
    public string Token { get; set; } = "";

    /// <summary>The app the master signs in as, on forges that have such; empty for a user.</summary>
    public string? AppId { get; set; }

    /// <summary>
    /// The name the agent's commits are by in the repositories on this forge. Without it and <see cref="AuthorEmail"/> they are by
    /// <see cref="Contracts.CommitAuthor.Default"/>.
    /// </summary>
    public string? AuthorName { get; set; }

    /// <summary>The address those commits are by. The forge tells by it alone whose they are.</summary>
    public string? AuthorEmail { get; set; }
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

    /// <summary>Components a worker needs for tasks with this repository, by name, such as <c>docker</c> or <c>windows</c>.</summary>
    public List<string> Requires { get; set; } = [];
}

/// <summary>
/// A root repository with member repositories cloned into fixed folders inside it. The root carries
/// what the members share (agent instructions, scripts, docs). A task on the workspace gets all of them; for another
/// set of repositories there is another workspace, and a repository may be in several.
/// </summary>
public sealed class CatalogWorkspace
{
    /// <summary>The root repository's name in the catalog.</summary>
    public string Root { get; set; } = "";

    /// <summary>Member repositories by catalog name, each to its folder inside the root, e.g. <c>backend</c>.</summary>
    public Dictionary<string, string> Members { get; set; } = [];

    /// <summary>Components a worker needs for a task on this workspace, beyond those its repositories require.</summary>
    public List<string> Requires { get; set; } = [];
}
