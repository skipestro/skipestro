using AgentSwarm.Contracts;

namespace AgentSwarm.Worker.Agents;

/// <summary>
/// How the agent will sign in to Claude, worked out from what the sidecar starts with: the variables of
/// <see cref="SidecarOptions.Environment"/> over the worker's own, then the credentials file that
/// <c>claude</c> keeps after a sign-in of the account the worker runs as. Only the presence of
/// credentials is checked, not whether Claude accepts them.
/// </summary>
internal static class AgentCredentials
{
    public const string ApiKeyVariable = "ANTHROPIC_API_KEY";
    public const string TokenVariable = "CLAUDE_CODE_OAUTH_TOKEN";
    private const string ConfigFolderVariable = "CLAUDE_CONFIG_DIR";

    /// <summary>
    /// The way Claude Code picks first: an API key wins over a subscription token, which wins over a
    /// stored sign-in.
    /// </summary>
    public static AgentAuth Detect(SidecarOptions sidecar, Func<string, string?> environment, string userProfile)
    {
        ArgumentNullException.ThrowIfNull(sidecar);
        ArgumentNullException.ThrowIfNull(environment);
        if (IsSet(sidecar, environment, ApiKeyVariable))
        {
            return AgentAuth.ApiKey;
        }

        if (IsSet(sidecar, environment, TokenVariable))
        {
            return AgentAuth.SubscriptionToken;
        }

        var folder = Value(sidecar, environment, ConfigFolderVariable);
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = Path.Combine(userProfile, ".claude");
        }

        return File.Exists(Path.Combine(folder, ".credentials.json")) ? AgentAuth.SubscriptionLogin : AgentAuth.None;
    }

    /// <summary>Whether both an API key and a subscription token are given, of which only the key is used.</summary>
    public static bool HasKeyAndToken(SidecarOptions sidecar, Func<string, string?> environment) =>
        IsSet(sidecar, environment, ApiKeyVariable) && IsSet(sidecar, environment, TokenVariable);

    private static bool IsSet(SidecarOptions sidecar, Func<string, string?> environment, string name) =>
        !string.IsNullOrWhiteSpace(Value(sidecar, environment, name));

    private static string? Value(SidecarOptions sidecar, Func<string, string?> environment, string name) =>
        sidecar.Environment.TryGetValue(name, out var value) ? value : environment(name);
}
