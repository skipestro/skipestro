using System.Diagnostics;
using System.Text.Json;

namespace AgentSwarm.Worker.Tests;

/// <summary>Runs the real control.ps1, as sshd does for the master's key, with a batch file for hc.</summary>
public sealed class ControlScriptTests : IDisposable
{
    private const string NoBatchFiles = "The batch file standing in for hc runs on Windows only.";
    private const string Live = """{"terminals":[{"address":"t4","name":"agentswarm-worker","state":"live"}]}""";

    private readonly string _root = Directory.CreateTempSubdirectory("agentswarm control ").FullName;

    // Whether the last answer said that the worker was left as it was.
    private bool _unchanged;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ControlScriptTests()
    {
        // Lists what live.json holds; run and keys bring the worker's terminal and end it. To a batch file the = in the
        // label separates arguments, so the version is the ninth.
        Write("hc.cmd", """
            @echo off
            echo %*>>"%~dp0calls"
            if "%1"=="ls" type "%~dp0live.json"
            if "%1"=="get" type "%~dp0get.json"
            if "%1"=="run" copy /y "%~dp0started.json" "%~dp0live.json" >nul
            if "%1"=="run" echo {"labels":{"%8":"%9"}}>"%~dp0get.json"
            if "%1"=="keys" echo {"terminals":[]}>"%~dp0live.json"
            """.ReplaceLineEndings("\r\n"));
        Write("started.json", Live);
        Write("live.json", """{"terminals":[{"address":"t2","agent":"powershell.exe","state":"live"}]}""");
        Write("appsettings.json", JsonSerializer.Serialize(new
        {
            Worker = new { DatabasePath = Path.Combine(_root, "worker.db") },
            Hc = new { Command = Path.Combine(_root, "hc.cmd") },
        }));
        Write("worker.db", "data of 1.0.0");
        Version("1.0.0");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "control.ps1"), Path.Combine(_root, "control.ps1"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Worker_is_started_once_and_stopped()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NoBatchFiles);
        Assert.Equal((0, "Started"), await RunAsync("start", "state"));
        var run = Assert.Single(Calls(), c => c.StartsWith("run ", StringComparison.Ordinal));
        Assert.StartsWith("run --bg --no-parent --json --name agentswarm-worker --label agentswarm.version=1.0.0 -- pwsh -NoProfile -File ", run, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(_root, "start.ps1"), run, StringComparison.Ordinal);

        Assert.Equal((0, "Running"), await RunAsync("start", "state"));
        Assert.Single(Calls(), c => c.StartsWith("run ", StringComparison.Ordinal));

        Assert.Equal((0, "Stopped"), await RunAsync("stop", "state"));
        Assert.Contains("keys agentswarm-worker ctrl+c", Calls());
        Assert.Equal((0, "Stopped"), await RunAsync("stop", "state"));
    }

    [Fact]
    public async Task Version_is_changed_once_with_a_copy_of_the_database_kept()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NoBatchFiles);
        await RunAsync("start 1.0.0", "state");
        Version("2.0.0");
        Write("versions/2.0.0/start.ps1", "# newer script");
        Write("worker.db-wal", "log of 1.0.0");

        Assert.Equal((0, "Started"), await RunAsync("switch 2.0.0", "state"));
        Assert.Equal(["ls", "get", "ls", "keys", "ls", "run"], Calls().Select(c => c.Split(' ')[0]).TakeLast(6));
        Assert.EndsWith("-Version 2.0.0", Calls()[^1], StringComparison.Ordinal);
        Assert.Equal("data of 1.0.0", Read("backup/2.0.0/worker.db"));
        Assert.Equal("log of 1.0.0", Read("backup/2.0.0/worker.db-wal"));
        Assert.Equal("# newer script", Read("start.ps1"));
        Assert.Equal((0, "Running"), await RunAsync("switch 2.0.0", "state"));

        // Told again after it went down with the database changed already.
        Write("worker.db", "data of 2.0.0");
        await RunAsync("stop", "state");
        Assert.Equal((0, "Started"), await RunAsync("switch 2.0.0", "state"));
        Assert.Equal("data of 1.0.0", Read("backup/2.0.0/worker.db"));
    }

    [Fact]
    public async Task Version_that_is_not_there_is_not_changed_to()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NoBatchFiles);
        await RunAsync("start", "state");

        Assert.Equal((1, "Version 2.0.0 is not installed."), await RunAsync("switch 2.0.0", "error"));
        Assert.True(_unchanged);
        Assert.DoesNotContain("keys agentswarm-worker ctrl+c", Calls());
        Version("2.0.0");
        await RunAsync("stop", "state");
        var (exitCode, error) = await RunAsync("start 3.0.0", "error");
        Assert.Equal(1, exitCode);
        Assert.Contains("1.0.0, 2.0.0", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("whoami")]
    [InlineData("switch")]
    [InlineData("switch ../../x")]
    [InlineData("prepare 2.0.0 1.0.0 x")]
    [InlineData("start 1.0.0\nwhoami")]
    [InlineData("start; whoami")]
    [InlineData("START")]
    [InlineData(null)]
    public async Task Nothing_else_is_run(string? command)
    {
        Assert.Equal((1, "This key may only start, stop and update the worker."), await RunAsync(command, "error"));
        Assert.Empty(Calls());
    }

    [Fact]
    public async Task What_goes_wrong_is_told()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NoBatchFiles);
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
        var answer = JsonDocument.Parse(await output).RootElement;
        _unchanged = answer.TryGetProperty("unchanged", out var unchanged) && unchanged.GetBoolean();
        return (process.ExitCode, answer.GetProperty(field).GetString());
    }

    private string[] Calls()
    {
        var path = Path.Combine(_root, "calls");
        return File.Exists(path) ? File.ReadAllLines(path) : [];
    }

    private void Version(string version)
    {
        Directory.CreateDirectory(Path.Combine(_root, "versions", version));
        Write($"versions/{version}/start.ps1", "# script");
    }

    private string Read(string name) => File.ReadAllText(Path.Combine(_root, name));

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_root, name), text);
}
