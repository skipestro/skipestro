using Microsoft.Extensions.Configuration;

namespace AgentSwarm.Worker.Tests;

public sealed class AgentOptionsTests
{
    [Fact]
    public void Settings_from_before_the_agent_section_still_count()
    {
        var options = Bind(
            ("Sidecar:Environment:CLAUDE_CODE_OAUTH_TOKEN", "token"),
            ("Sidecar:Model", "haiku"),
            ("Sidecar:PermissionMode", "dontAsk"),
            ("Sidecar:AllowedTools:0", "Read"));

        Assert.Equal("token", options.Environment["CLAUDE_CODE_OAUTH_TOKEN"]);
        Assert.Equal("haiku", options.Model);
        Assert.Equal("dontAsk", options.PermissionMode);
        Assert.Equal(["Read"], options.AllowedTools);
    }

    [Fact]
    public void Agent_section_wins_over_the_older_one()
    {
        var options = Bind(
            ("Sidecar:Model", "haiku"),
            ("Sidecar:AllowedTools:0", "Read"),
            ("Agent:Model", "opus"),
            ("Agent:AllowedTools:0", "Grep"));

        Assert.Equal("opus", options.Model);
        Assert.Equal(["Grep"], options.AllowedTools);
    }

    [Fact]
    public void Without_settings_the_tools_of_a_coding_task_are_allowed()
    {
        var options = Bind();

        Assert.Equal("acceptEdits", options.PermissionMode);
        Assert.Contains("Bash", options.AllowedTools);
    }

    private static AgentOptions Bind(params (string Key, string Value)[] settings)
    {
        var options = new AgentOptions();
        options.Bind(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value))
            .Build());
        return options;
    }
}
