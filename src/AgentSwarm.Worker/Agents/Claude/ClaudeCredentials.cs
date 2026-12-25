namespace AgentSwarm.Worker.Agents.Claude;

/// <summary>
/// How the agent will sign in to Claude, worked out from what its session starts with: the variables of
/// <see cref="AgentOptions.Environment"/> over the worker's own, then the credentials file that
/// <c>claude</c> keeps after a sign-in of the account the worker runs as. Only the presence of
/// credentials is checked, not whether Claude accepts them.
/// </summary>
internal static class ClaudeCredentials
{
    public const string ApiKeyVariable = "ANTHROPIC_API_KEY";
    public const string TokenVariable = "CLAUDE_CODE_OAUTH_TOKEN";
    public const string ApiKey = "API key";
    public const string SubscriptionToken = "subscription token";
    public const string SubscriptionLogin = "subscription login";
    private const string ConfigFolderVariable = "CLAUDE_CONFIG_DIR";

    /// <summary>
    /// The way Claude Code picks first: an API key wins over a subscription token, which wins over a
    /// stored sign-in. Null for none.
    /// </summary>
    public static string? Detect(AgentOptions agent, Func<string, string?> environment, string userProfile)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(environment);
        if (IsSet(agent, environment, ApiKeyVariable))
        {
            return ApiKey;
        }

        if (IsSet(agent, environment, TokenVariable))
        {
            return SubscriptionToken;
        }

        var folder = Value(agent, environment, ConfigFolderVariable);
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = Path.Combine(userProfile, ".claude");
        }

        return File.Exists(Path.Combine(folder, ".credentials.json")) ? SubscriptionLogin : null;
    }

    /// <summary>Whether both an API key and a subscription token are given, of which only the key is used.</summary>
    public static bool HasKeyAndToken(AgentOptions agent, Func<string, string?> environment) =>
        IsSet(agent, environment, ApiKeyVariable) && IsSet(agent, environment, TokenVariable);

    private static bool IsSet(AgentOptions agent, Func<string, string?> environment, string name) =>
        !string.IsNullOrWhiteSpace(Value(agent, environment, name));

    private static string? Value(AgentOptions agent, Func<string, string?> environment, string name) =>
        agent.Environment.TryGetValue(name, out var value) ? value : environment(name);
}
