using AgentSwarm.Worker.Agents;
using Microsoft.Extensions.Configuration;

namespace AgentSwarm.Worker.Tests;

public sealed class AgentsOptionsTests
{
    [Fact]
    public void Each_section_is_an_agent_with_its_own_settings()
    {
        var agents = Bind("""{"Agents":{"Claude":{"Model":"opus","AllowedTools":["Grep"],"Environment":{"A":"b"}}}}""");

        var claude = Assert.Single(agents.ByName);
        Assert.Equal("claude", claude.Key);
        Assert.Equal("opus", claude.Value.Model);
        Assert.Equal(["Grep"], claude.Value.AllowedTools);
        Assert.Equal("b", claude.Value.Environment["A"]);
    }

    [Fact]
    public void Agent_without_settings_counts_as_set_up()
    {
        Assert.Equal(["claude"], Bind("""{"Agents":{"claude":{}}}""").ByName.Keys);
        Assert.Empty(Bind("{}").ByName);
    }

    private static AgentsOptions Bind(string json)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var agents = new AgentsOptions();
        agents.Bind(new ConfigurationBuilder().AddJsonStream(stream).Build());
        return agents;
    }
}
