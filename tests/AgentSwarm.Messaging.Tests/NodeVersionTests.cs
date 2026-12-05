namespace AgentSwarm.Messaging.Tests;

public sealed class NodeVersionTests
{
    [Theory]
    [InlineData("0.35.1+3136ae051b4603c5d712ac76d861e399b72d2042", "0.35.1+3136ae0")]
    [InlineData("0.35.2-agent-abc.0+3136ae051b4603c5", "0.35.2-agent-abc.0+3136ae0")]
    [InlineData("0.35.1+3136ae0", "0.35.1+3136ae0")]
    [InlineData("0.35.1", "0.35.1")]
    public void Brief_version_cuts_the_commit_to_seven_characters(string version, string expected) =>
        Assert.Equal(expected, NodeVersion.Brief(version));

    [Fact]
    public void Current_version_is_the_build_with_its_commit() =>
        Assert.Matches(@"^\d+\.\d+\.\d+.*\+[0-9a-f]+$", NodeVersion.Current);
}
