using AgentSwarm.HerdrMods;
using AgentSwarm.Master.Updates;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

public sealed class MasterUpdatesTests : IDisposable
{
    private readonly TestRelease _release = new("2.0.0");
    private readonly MasterOptions _options = new();
    private readonly HttpClient _http = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MasterUpdatesTests() => _options.Releases.Source = _release.Folder;

    public void Dispose()
    {
        _http.Dispose();
        _release.Dispose();
    }

    [Fact]
    public async Task Newer_release_is_told_of()
    {
        using var updates = Create("1.0.0+abc");
        await updates.LookAsync(Ct);

        Assert.Equal(new MasterUpdateView("1.0.0+abc", "2.0.0", null, HerdrMod.Revision), updates.View());
    }

    [Fact]
    public async Task Nothing_is_told_of_without_a_newer_release_that_can_be_trusted()
    {
        Assert.Null(await ProblemAsync("2.0.0+abc"));

        using var other = new TestRelease("2.0.0");
        Assert.Contains("not signed", await ProblemAsync("1.0.0", other.Trust), StringComparison.Ordinal);

        _options.Releases.Source = "http://releases.example/agentswarm";
        Assert.Contains("over https", await ProblemAsync("1.0.0"), StringComparison.Ordinal);

        _options.Releases.Source = "";
        Assert.Contains("Master:Releases:Source", await ProblemAsync("1.0.0"), StringComparison.Ordinal);
    }

    private async Task<string?> ProblemAsync(string current, ReleaseTrust? trust = null)
    {
        using var updates = Create(current, trust);
        await updates.LookAsync(Ct);
        Assert.Null(updates.View().Available);
        return updates.View().Problem;
    }

    private MasterUpdates Create(string current, ReleaseTrust? trust = null) => new(
        Options.Create(_options), trust ?? _release.Trust, _http, TimeProvider.System, NullLogger<MasterUpdates>.Instance)
    {
        Current = current,
    };
}
