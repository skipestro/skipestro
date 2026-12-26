using System.Diagnostics;
using System.Text.Json;

namespace AgentSwarm.Worker.Tests;

/// <summary>Runs the real start.ps1 with batch files for workers.</summary>
public sealed class StartScriptTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("agentswarm start ").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public StartScriptTests()
    {
        File.WriteAllText(Path.Combine(_root, "appsettings.json"), JsonSerializer.Serialize(new { Hc = new { Environment = new { DOCKER_HOST = "tcp://here" } } }));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "start.ps1"), Path.Combine(_root, "start.ps1"));
        Version("1.0.0", 5);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Only_version_is_run_with_the_settings_and_its_exit_code_passed_on()
    {
        var (exitCode, output) = await StartAsync();

        Assert.Equal(5, exitCode);
        Assert.Contains($"1.0.0 {Path.Combine(_root, "appsettings.json")} tcp://here", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_of_several_has_to_be_named()
    {
        Version("2.0.0", 6);

        var (exitCode, output) = await StartAsync();
        Assert.Equal(1, exitCode);
        Assert.Contains("-Version", output, StringComparison.Ordinal);

        Assert.Equal(6, (await StartAsync("-Version", "2.0.0")).ExitCode);
    }

    private async Task<(int ExitCode, string Output)> StartAsync(params string[] further)
    {
        var info = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in (string[])["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(_root, "start.ps1"), "-Program", "worker.cmd", .. further])
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        return (process.ExitCode, await output + await error);
    }

    private void Version(string version, int exitCode)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "versions", version)).FullName;
        File.WriteAllText(Path.Combine(folder, "worker.cmd"), $"@echo {version} %AGENTSWARM_CONFIG% %DOCKER_HOST%\r\n@exit {exitCode}\r\n");
    }
}
