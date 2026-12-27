namespace AgentSwarm.Forges;

/// <summary>Where one configured forge is and how the master's bot user signs in.</summary>
public sealed record ForgeSettings(string Url, string Token);

/// <summary>One configured forge, connected to as the master's bot user.</summary>
public interface IForgeConnection : IDisposable
{
    IIssueTracker Issues { get; }

    IForge Forge { get; }
}

/// <summary>Connects to the forges of one kind. Each adapter registers one.</summary>
public interface IForgeFactory
{
    /// <summary>The kind as a forge's settings name it, e.g. <c>forgejo</c>; case does not matter.</summary>
    string Type { get; }

    IForgeConnection Connect(ForgeSettings settings);
}
