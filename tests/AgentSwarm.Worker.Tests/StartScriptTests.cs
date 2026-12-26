using System.Diagnostics;
using System.Text.Json;

namespace AgentSwarm.Worker.Tests;

/// <summary>Runs the real start.ps1 with batch files for workers.</summary>
public sealed class StartScriptTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("agentswarm-start-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public StartScriptTests()
    {
        Directory.CreateDirectory(At("data"));
        Write("data/worker.db", "old data");
        Write("appsettings.json", JsonSerializer.Serialize(new { Worker = new { DatabasePath = At("data/worker.db") } }));
        Write("current", "1.0.0");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "start.ps1"), At("start.ps1"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // Asks for 2.0.0 the first time it runs and ends with 7 the next.
    private const string Old = """
        echo 1.0.0>>"%AGENTSWARM_LAUNCHER%\ran"
        if exist "%AGENTSWARM_LAUNCHER%\asked" exit 7
        echo x>"%AGENTSWARM_LAUNCHER%\asked"
        echo 2.0.0>"%AGENTSWARM_LAUNCHER%\next"
        exit 75
        """;

    [Fact]
    public async Task Version_the_master_takes_in_stays_with_what_it_wrote()
    {
        Version("0.9.0", "exit 1");
        Version("1.0.0", Old);
        Version("2.0.0", """
            echo 2.0.0>>"%AGENTSWARM_LAUNCHER%\ran"
            echo new data>"%AGENTSWARM_LAUNCHER%\data\worker.db"
            echo x>"%AGENTSWARM_LAUNCHER%\accepted"
            ping -n 3 127.0.0.1 >nul
            exit 5
            """);
        Write("versions/2.0.0/start.ps1", "# newer script");

        Assert.Equal(5, await StartAsync());

        Assert.Equal(["1.0.0", "2.0.0"], await RanAsync());
        Assert.Equal("2.0.0", Read("current"));
        Assert.Equal("new data", Read("data/worker.db"));
        Assert.Equal("# newer script", Read("start.ps1"));
        Assert.Equal(["1.0.0", "2.0.0"], Directory.GetDirectories(At("versions")).Select(Path.GetFileName).Order());
        AssertNothingLeft();
        Assert.False(File.Exists(At("failed.json")));
    }

    [Fact]
    public async Task Version_that_ends_on_trial_gives_way_to_the_last_one_and_its_data()
    {
        Version("1.0.0", Old);
        Version("2.0.0", """
            echo 2.0.0>>"%AGENTSWARM_LAUNCHER%\ran"
            echo new data>"%AGENTSWARM_LAUNCHER%\data\worker.db"
            echo x>"%AGENTSWARM_LAUNCHER%\data\worker.db-wal"
            exit 3
            """);

        Assert.Equal(7, await StartAsync());

        Assert.Equal(["1.0.0", "2.0.0", "1.0.0"], await RanAsync());
        Assert.Contains("exit code 3", AssertWentBack(), StringComparison.Ordinal);
        Assert.False(File.Exists(At("data/worker.db-wal")));
    }

    [Fact]
    public async Task Version_the_master_does_not_take_in_is_stopped()
    {
        Version("1.0.0", Old);
        Version("2.0.0", "ping -n 60 127.0.0.1 >nul");

        Assert.Equal(7, await StartAsync());

        Assert.Contains("after 3 seconds", AssertWentBack(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Version_that_is_not_there_changes_nothing()
    {
        Version("1.0.0", Old);

        Assert.Equal(7, await StartAsync());

        Assert.Contains("could not be started", AssertWentBack(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Trial_cut_short_is_undone_on_the_next_start()
    {
        Version("1.0.0", """
            type "%AGENTSWARM_LAUNCHER%\data\worker.db">"%AGENTSWARM_LAUNCHER%\seen"
            exit 7
            """);
        Write("data/worker.db", "new data");
        Directory.CreateDirectory(At("backup"));
        Write("backup/worker.db", "old data");
        Write("trial", "2.0.0");
        Write("next", "2.0.0");

        Assert.Equal(7, await StartAsync());

        Assert.Equal("old data", Read("seen"));
        AssertNothingLeft();
    }

    private string AssertWentBack()
    {
        Assert.Equal("1.0.0", Read("current"));
        Assert.Equal("old data", Read("data/worker.db"));
        AssertNothingLeft();
        var failure = JsonDocument.Parse(Read("failed.json")).RootElement;
        Assert.Equal("2.0.0", failure.GetProperty("version").GetString());
        Assert.Equal(DateTimeOffset.UtcNow, failure.GetProperty("at").GetDateTimeOffset(), TimeSpan.FromMinutes(1));

        // As the worker reads it.
        Assert.Equal("2.0.0", new Updates.Launcher(_root).ReadFailure()!.Version);
        return failure.GetProperty("error").GetString()!;
    }

    private void AssertNothingLeft() =>
        Assert.All(["trial", "next", "accepted", "backup"], name => Assert.False(Path.Exists(At(name)), name));

    private async Task<int> StartAsync()
    {
        var info = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", At("start.ps1"), "-Program", "worker.cmd", "-TrialSeconds", "3" })
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        TestContext.Current.TestOutputHelper?.WriteLine(await output + await error);
        return process.ExitCode;
    }

    private async Task<IEnumerable<string>> RanAsync() => (await File.ReadAllLinesAsync(At("ran"), Ct)).Select(l => l.Trim());

    private void Version(string version, string script)
    {
        Directory.CreateDirectory(At($"versions/{version}"));
        Write($"versions/{version}/worker.cmd", "@echo off\r\n" + script.ReplaceLineEndings("\r\n") + "\r\n");
    }

    private string At(string path) => Path.Combine(_root, path);

    private string Read(string path) => File.ReadAllText(At(path)).Trim();

    private void Write(string path, string text) => File.WriteAllText(At(path), text);
}
