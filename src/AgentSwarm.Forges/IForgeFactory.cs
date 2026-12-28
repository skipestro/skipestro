namespace AgentSwarm.Forges;

/// <summary>
/// Where one configured forge is, how the master signs in, and how often to look at it. It signs in as its bot user, with the user's
/// token, or as the app <paramref name="AppId"/> names, on forges that have such, with the app's private key as <paramref name="Token"/>.
/// </summary>
public sealed record ForgeSettings(string Url, string Token, TimeSpan IssuePollInterval, TimeSpan PullRequestPollInterval, string? AppId = null);

/// <summary>One configured forge, connected to as the master's bot. Disposing of it closes <paramref name="client"/>.</summary>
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

    /// <summary>Why nobody can sign in with this, as far as it can be told without asking the forge, or null.</summary>
    /// <param name="token">The token of a user, or the private key of the app.</param>
    /// <param name="appId">The app to sign in as; null for a user.</param>
    string? SignInError(string token, string? appId);

    ForgeConnection Connect(ForgeSettings settings);
}
