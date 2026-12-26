using System.Diagnostics;
using System.Text.Json;

namespace AgentSwarm.Worker.Tests;

/// <summary>Runs the real control.ps1, as sshd does for the master's key, with a batch file for hc.</summary>
public sealed class ControlScriptTests : IDisposable
{
    private const string Live = """{"terminals":[{"address":"t4","name":"agentswarm-worker","state":"live"}]}""";

    private readonly string _root = Directory.CreateTempSubdirectory("agentswarm control ").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ControlScriptTests()
    {
        // Lists what live.json holds; run and keys bring the worker's terminal and end it.
        Write("hc.cmd", """
            @echo off
            echo %*>>"%~dp0calls"
            if "%1"=="ls" type "%~dp0live.json"
            if "%1"=="run" copy /y "%~dp0started.json" "%~dp0live.json" >nul
            if "%1"=="keys" echo {"terminals":[]}>"%~dp0live.json"
            """.ReplaceLineEndings("\r\n"));
        Write("started.json", Live);
        Write("live.json", """{"terminals":[{"address":"t2","agent":"powershell.exe","state":"live"}]}""");
        Write("appsettings.json", JsonSerializer.Serialize(new { Hc = new { Command = Path.Combine(_root, "hc.cmd") } }));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "control.ps1"), Path.Combine(_root, "control.ps1"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Worker_is_started_once_and_stopped()
    {
        Assert.Equal((0, "Started"), await RunAsync("start", "state"));
        var run = Assert.Single(Calls(), c => c.StartsWith("run ", StringComparison.Ordinal));
        Assert.StartsWith("run --bg --no-parent --json --name agentswarm-worker -- pwsh -NoProfile -File ", run, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(_root, "start.ps1"), run, StringComparison.Ordinal);

        Assert.Equal((0, "Running"), await RunAsync("start", "state"));
        Assert.Single(Calls(), c => c.StartsWith("run ", StringComparison.Ordinal));

        Assert.Equal((0, "Stopped"), await RunAsync("stop", "state"));
        Assert.Contains("keys agentswarm-worker ctrl+c", Calls());
        Assert.Equal((0, "Stopped"), await RunAsync("stop", "state"));
    }

    [Theory]
    [InlineData("whoami")]
    [InlineData("start; whoami")]
    [InlineData("START")]
    [InlineData(null)]
    public async Task Nothing_else_is_run(string? command)
    {
        Assert.Equal((1, "This key may only start and stop the worker."), await RunAsync(command, "error"));
        Assert.Empty(Calls());
    }

    [Fact]
    public async Task What_goes_wrong_is_told()
    {
        Write("hc.cmd", "@echo no core here 1>&2\r\n@exit 1\r\n");

        var (exitCode, error) = await RunAsync("start", "error");

        Assert.Equal(1, exitCode);
        Assert.Contains("no core here", error, StringComparison.Ordinal);
    }

    private async Task<(int ExitCode, string? Answer)> RunAsync(string? command, string field)
    {
        var info = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(_root, "control.ps1") })
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["SSH_ORIGINAL_COMMAND"] = command;
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        TestContext.Current.TestOutputHelper?.WriteLine(await output + await error);
        return (process.ExitCode, JsonDocument.Parse(await output).RootElement.GetProperty(field).GetString());
    }

    private string[] Calls()
    {
        var path = Path.Combine(_root, "calls");
        return File.Exists(path) ? File.ReadAllLines(path) : [];
    }

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_root, name), text);
}
