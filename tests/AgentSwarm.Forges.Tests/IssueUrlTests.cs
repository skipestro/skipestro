namespace AgentSwarm.Forges.Tests;

public sealed class IssueUrlTests
{
    [Theory]
    [InlineData("https://github.com", "https://github.com/team/app/issues/7")]
    [InlineData("https://github.com/", "https://GitHub.com/team/app/issues/7/?x=1#issuecomment-5")]
    [InlineData("http://localhost:3300/", "http://localhost:3300/team/app/issues/7")]
    [InlineData("https://example.com/git/", "https://example.com/git/team/app/issues/7")]
    public void Issue_is_read_from_its_address(string site, string url) =>
        Assert.Equal(new IssueAddress("team/app", 7), IssueUrl.Read(new Uri(site), url));

    [Theory]
    [InlineData("https://github.com", "https://git.example/team/app/issues/7")]
    [InlineData("http://localhost:3300", "http://localhost:3301/team/app/issues/7")]
    [InlineData("https://github.com", "https://github.com/team/app/pull/7")]
    [InlineData("https://github.com", "https://github.com/team/app/issues")]
    [InlineData("https://github.com", "https://github.com/team/app/issues/new")]
    [InlineData("https://github.com", "https://github.com/app/issues/7")]
    [InlineData("https://example.com/git/", "https://example.com/team/app/issues/7")]
    [InlineData("https://github.com", "team/app/issues/7")]
    [InlineData("https://github.com", "")]
    public void Other_addresses_are_no_issue(string site, string url) => Assert.Null(IssueUrl.Read(new Uri(site), url));
}
