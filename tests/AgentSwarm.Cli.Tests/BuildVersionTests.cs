using System.Text.Json;
using AgentSwarm.Messaging.Releases;

namespace AgentSwarm.Cli.Tests;

/// <summary>Runs the function by which publish.ps1 names a build.</summary>
public sealed class BuildVersionTests
{
    [Fact]
    public async Task Build_with_changes_lies_between_its_commit_and_the_next()
    {
        var branch = new { SemVer = "0.114.0-feat-x.3", Major = 0, Minor = 114, Patch = 0, PreReleaseTag = "feat-x.3" };
        var master = new { SemVer = "0.113.1", Major = 0, Minor = 113, Patch = 1, PreReleaseTag = "" };

        // The second is later, though its own clock says earlier.
        var built = await RunAsync(
            (branch, false, "2026-12-27T20:15:30Z"),
            (branch, true, "2026-12-27T20:15:30Z"),
            (branch, true, "2026-12-27T18:15:31-03:00"),
            (master, false, "2026-12-27T20:15:30Z"),
            (master, true, "2026-12-27T20:15:30Z"));

        Assert.Equal(
            ["0.114.0-feat-x.3", "0.114.0-feat-x.3.wip-20261227-201530", "0.114.0-feat-x.3.wip-20261227-211531", "0.113.1", "0.113.2-wip-20261227-201530"],
            built);
        AssertOrdered(built[0], built[1], built[2], "0.114.0-feat-x.4", "0.114.0-feat-x.10", "0.114.0");
        AssertOrdered(built[3], built[4], "0.113.2", "0.114.0-feat-x.1");
    }

    private static void AssertOrdered(params string[] versions)
    {
        foreach (var (older, newer) in versions.Zip(versions.Skip(1)))
        {
            Assert.True(SemVersion.IsOlder(older, newer), $"{older} is not older than {newer}.");
        }
    }

    private static async Task<string[]> RunAsync(params (object GitVersion, bool Changed, string Time)[] builds)
    {
        var script = $". {RemoteScripts.Quote(Path.Combine(AppContext.BaseDirectory, "BuildVersion.ps1"))}\n" + string.Join(
            '\n',
            builds.Select(b =>
                $"Get-BuildVersion ({RemoteScripts.Quote(JsonSerializer.Serialize(b.GitVersion))} | ConvertFrom-Json) ${b.Changed} ([DateTimeOffset]'{b.Time}').UtcDateTime"));
        var result = await new SystemPrograms().RunAsync(
            "pwsh", ["-NoProfile", "-NonInteractive", "-Command", script], TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, result.Error);
        return result.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }
}
