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

    /// <summary>Repositories worked on together, by name: a root repository with members inside it.</summary>
    public Dictionary<string, CatalogWorkspace> Workspaces { get; set; } = [];

    /// <summary>The forges the catalog refers to, by name.</summary>
    public Dictionary<string, ForgeOptions> Forges { get; set; } = [];

    /// <summary>Labels that carry a task's state on its issue.</summary>
    public IssueLabels Labels { get; set; } = new();

    /// <summary>How often the forge work runs: opening pull requests, updating issues.</summary>
    public TimeSpan ForgeSyncInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How often ready issues are looked for.</summary>
    public TimeSpan IssuePollInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How often open pull requests are checked for merges and reviews.</summary>
    public TimeSpan PullRequestPollInterval { get; set; } = TimeSpan.FromMinutes(2);
}

/// <summary>One forge: where it is and how the master's bot user signs in.</summary>
public sealed class ForgeOptions
{
    /// <summary>Kind of forge; only <c>forgejo</c> for now.</summary>
    public string Type { get; set; } = "forgejo";

    /// <summary>Web address of the forge, e.g. https://forge.example/.</summary>
    public string Url { get; set; } = "";

    /// <summary>API token of the bot user.</summary>
    public string Token { get; set; } = "";
}

/// <summary>Names of the labels that carry a task's state on its issue.</summary>
public sealed class IssueLabels
{
    public string Ready { get; set; } = "agent:ready";
    public string InProgress { get; set; } = "agent:in-progress";
    public string Review { get; set; } = "agent:review";
    public string Failed { get; set; } = "agent:failed";

    /// <summary>
    /// Prefix of the labels that pick a workspace task's members: <c>repo:backend</c> on an issue
    /// asks for the member <c>backend</c>.
    /// </summary>
    public string MemberPrefix { get; set; } = "repo:";

    /// <summary>All of them but <see cref="Ready"/>, which only a human sets.</summary>
    public IReadOnlyList<string> All => [Ready, InProgress, Review, Failed];
}

/// <summary>One repository of the catalog.</summary>
public sealed class CatalogRepository
{
    /// <summary>Clone URL the workers fetch from and push to.</summary>
    public string Url { get; set; } = "";

    /// <summary>Branch new task branches start from and pull requests target.</summary>
    public string BaseBranch { get; set; } = "main";

    /// <summary>Name of the forge in <see cref="MasterOptions.Forges"/>; empty for a repository without one.</summary>
    public string? Forge { get; set; }

    /// <summary>The repository's path on its forge, e.g. <c>team/app</c>.</summary>
    public string? Project { get; set; }

    /// <summary>
    /// The workspace in <see cref="MasterOptions.Workspaces"/> this repository's own tasks run in; when
    /// empty, the workspace whose root it is, if any. A repository with neither is worked on alone.
    /// </summary>
    public string? Workspace { get; set; }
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
}
