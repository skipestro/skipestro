namespace AgentSwarm.Forges;

/// <summary>Where one configured forge is, how the master's bot user signs in, and how often to look at it.</summary>
public sealed record ForgeSettings(string Url, string Token, TimeSpan IssuePollInterval, TimeSpan PullRequestPollInterval);

/// <summary>One configured forge, connected to as the master's bot user. Disposing of it closes <paramref name="client"/>.</summary>
public sealed class ForgeConnection(IIssueTracker issues, IForge forge, IForgeWatcher watcher, IDisposable client) : IDisposable
{
    public IIssueTracker Issues { get; } = issues;

    public IForge Forge { get; } = forge;

    public IForgeWatcher Watcher { get; } = watcher;

    public void Dispose() => client.Dispose();
}

/// <summary>Connects to the forges of one kind. Each adapter registers one.</summary>
public interface IForgeFactory
{
    /// <summary>The kind as a forge's settings name it, e.g. <c>forgejo</c>; case does not matter.</summary>
    string Type { get; }

    ForgeConnection Connect(ForgeSettings settings);
}
