using Microsoft.Extensions.Configuration;

namespace AgentSwarm.Worker.Tests;

public sealed class AgentOptionsTests
{
    [Fact]
    public void Tools_that_are_set_replace_the_default_ones()
    {
        var options = Bind(("Agent:Model", "opus"), ("Agent:AllowedTools:0", "Grep"));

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
