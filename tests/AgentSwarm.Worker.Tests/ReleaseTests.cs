using AgentSwarm.Messaging.Releases;
using AgentSwarm.Tests.Shared;

namespace AgentSwarm.Worker.Tests;

public sealed class ReleaseTests
{
    [Theory]
    [InlineData("0.72.0", "0.73.0")]
    [InlineData("0.9.0", "0.10.0")]
    [InlineData("0.73.0-feat-x.1", "0.73.0")]
    [InlineData("0.73.0-feat-x.9", "0.73.0-feat-x.10")]
    [InlineData("0.72.0+abc", "0.72.1+aaa")]
    public void Versions_are_ordered(string older, string newer)
    {
        Assert.True(SemVersion.IsOlder(older, newer));
        Assert.False(SemVersion.IsOlder(newer, older));
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.0.0-../../x")]
    [InlineData("..")]
    [InlineData(null)]
    public void What_is_no_version_is_older_than_nothing(string? value)
    {
        Assert.False(SemVersion.TryParse(value, out _));
        Assert.False(SemVersion.IsOlder(value, "9.0.0"));
    }

    [Fact]
    public void What_follows_the_plus_makes_no_other_version() => Assert.True(SemVersion.AreSame("0.72.0+aaa", "0.72.0"));

    [Fact]
    public async Task Release_is_read_only_with_the_key_that_signed_it_and_untouched()
    {
        using var release = new TestRelease("2.0.0");
        using var other = new TestRelease("2.0.0");

        var manifest = release.Trust.Read(release.Manifest, release.Signature);
        var worker = manifest.Find(ReleaseManifest.Worker)!;
        await ReleaseTrust.CheckAsync(worker, Path.Combine(release.Folder, worker.Name), TestContext.Current.CancellationToken);

        Assert.Equal("2.0.0", manifest.Version);
        Assert.Throws<ReleaseException>(() => other.Trust.Read(release.Manifest, release.Signature));
        Assert.Throws<ReleaseException>(() => new ReleaseTrust(null).Read(release.Manifest, release.Signature));
        Assert.Throws<ReleaseException>(() => release.Trust.Read([.. release.Manifest, (byte)' '], release.Signature));
        Assert.Throws<ReleaseException>(() => release.Trust.Read(release.Manifest, "not base64"));
        release.Tamper();
        await Assert.ThrowsAsync<ReleaseException>(
            () => ReleaseTrust.CheckAsync(worker, Path.Combine(release.Folder, worker.Name), TestContext.Current.CancellationToken));
    }
}
