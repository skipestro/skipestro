using AgentSwarm.Contracts;
using AgentSwarm.Worker.Agents;
using AgentSwarm.Worker.Agents.Claude;

namespace AgentSwarm.Worker.Tests;

public sealed class ClaudeCredentialsTests : IDisposable
{
    private readonly string _profile = Path.Combine(Path.GetTempPath(), "agentswarm-tests", Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _environment = [];

    public ClaudeCredentialsTests() => Directory.CreateDirectory(_profile);

    public void Dispose() => Directory.Delete(_profile, recursive: true);

    [Fact]
    public void Api_key_wins_over_a_subscription_token_and_both_are_noticed()
    {
        var agent = Agent(("ANTHROPIC_API_KEY", "sk-ant-x"), ("CLAUDE_CODE_OAUTH_TOKEN", "sk-ant-oat-y"));

        Assert.Equal(AgentAuth.ApiKey, Detect(agent));
        Assert.True(ClaudeCredentials.HasKeyAndToken(agent, Lookup));
    }

    [Fact]
    public void Subscription_token_may_come_from_the_worker_environment()
    {
        _environment["CLAUDE_CODE_OAUTH_TOKEN"] = "sk-ant-oat-y";

        Assert.Equal(AgentAuth.SubscriptionToken, Detect(Agent()));
        Assert.False(ClaudeCredentials.HasKeyAndToken(Agent(), Lookup));
    }

    [Fact]
    public void Empty_variable_in_the_settings_hides_the_worker_one()
    {
        _environment["ANTHROPIC_API_KEY"] = "sk-ant-x";

        Assert.Equal(AgentAuth.None, Detect(Agent(("ANTHROPIC_API_KEY", ""))));
    }

    [Fact]
    public void Stored_sign_in_is_found_in_the_profile_or_the_configured_folder()
    {
        Assert.Equal(AgentAuth.None, Detect(Agent()));

        Directory.CreateDirectory(Path.Combine(_profile, ".claude"));
        File.WriteAllText(Path.Combine(_profile, ".claude", ".credentials.json"), "{}");
        Assert.Equal(AgentAuth.SubscriptionLogin, Detect(Agent()));

        Assert.Equal(AgentAuth.None, Detect(Agent(("CLAUDE_CONFIG_DIR", Path.Combine(_profile, "elsewhere")))));
    }

    private AgentAuth Detect(AgentOptions agent) => ClaudeCredentials.Detect(agent, Lookup, _profile);

    private string? Lookup(string name) => _environment.GetValueOrDefault(name);

    private static AgentOptions Agent(params (string Name, string Value)[] variables)
    {
        var options = new AgentOptions();
        foreach (var (name, value) in variables)
        {
            options.Environment[name] = value;
        }

        return options;
    }
}
