using AgentSwarm.Master.Components;
using AgentSwarm.Master.Tasks;

namespace AgentSwarm.Master.Tests;

public sealed class FormatTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, "0")]
    [InlineData(999, "999")]
    [InlineData(1_000, "1k")]
    [InlineData(12_345, "12.3k")]
    [InlineData(999_949, "999.9k")]
    [InlineData(999_999, "1M")]
    [InlineData(1_000_000, "1M")]
    [InlineData(2_000_000, "2M")]
    [InlineData(2_345_678, "2.3M")]
    public void Tokens_are_rounded_to_thousands_and_millions(long count, string expected) =>
        Assert.Equal(expected, Format.Tokens(count));

    [Fact]
    public void Tokens_of_nothing_is_a_dash() => Assert.Equal("–", Format.Tokens(null));
    [Theory]
    [InlineData(20, "just now")]
    [InlineData(5 * 60, "5 min ago")]
    [InlineData(3 * 3600 + 59, "3 h ago")]
    [InlineData(2 * 86400 + 7200, "2 d ago")]
    public void Ago_rounds_down_to_the_largest_unit(int seconds, string expected) =>
        Assert.Equal(expected, Format.Ago(Now.AddSeconds(-seconds), Now));

    [Theory]
    [InlineData(45, "45 s")]
    [InlineData(12 * 60 + 30, "12 min")]
    [InlineData(2 * 3600 + 5 * 60, "2 h 5 min")]
    public void Duration_names_its_largest_units(int seconds, string expected) =>
        Assert.Equal(expected, Format.Duration(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData("http://forge/owner/repo/issues/57", "#57")]
    [InlineData("http://forge/owner/repo/issues/57/", "#57")]
    [InlineData("http://forge/owner/repo", null)]
    [InlineData(null, null)]
    public void Issue_number_comes_from_the_end_of_its_address(string? url, string? expected) =>
        Assert.Equal(expected, Format.IssueNumber(url));

    [Fact]
    public void Task_filter_shows_open_tasks_unless_told_otherwise()
    {
        Assert.Same(TaskFilter.Open, TaskFilter.Find(null));
        Assert.Same(TaskFilter.Open, TaskFilter.Find("nonsense"));
        Assert.Same(TaskFilter.Finished, TaskFilter.Find("finished"));
        Assert.True(TaskFilter.Open.Matches(SwarmTaskStatus.InReview));
        Assert.False(TaskFilter.Open.Matches(SwarmTaskStatus.Draft));
        Assert.False(TaskFilter.Open.Matches(SwarmTaskStatus.Failed));
        Assert.True(TaskFilter.All.Matches(SwarmTaskStatus.Failed));
    }

    [Fact]
    public void Task_filter_counts_the_tasks_it_matches()
    {
        var counts = new Dictionary<string, int>
        {
            [SwarmTaskStatus.Running] = 2,
            [SwarmTaskStatus.InReview] = 1,
            [SwarmTaskStatus.Done] = 4,
        };

        Assert.Equal(3, TaskFilter.Open.CountIn(counts));
        Assert.Equal(1, TaskFilter.Review.CountIn(counts));
        Assert.Equal(7, TaskFilter.All.CountIn(counts));
    }
}
