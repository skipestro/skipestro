namespace Skipestro.Cli.Tests;

/// <summary>Runs the scripts for the worker's machine here, on a file of the test's own.</summary>
public sealed class RemoteScriptsTests : IDisposable
{
    private const string Key = "ssh-ed25519 AAAAmaster+key/1 skipestro-master";
    private const string Line = $"{RemoteScripts.KeyOptions} {Key}";

    private readonly string _folder = Directory.CreateTempSubdirectory("it's").FullName;

    private string AuthorizedKeys => Path.Combine(_folder, ".ssh", "authorized_keys");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Key_is_let_in_once_beside_the_others_and_taken_off_again()
    {
        await RunAsync(RemoteScripts.AddKey(Key, RemoteScripts.Quote(AuthorizedKeys)));
        Assert.Equal([Line], await ReadAsync());

        // A last line without its end, and the key let in without limits.
        await File.WriteAllTextAsync(AuthorizedKeys, $"# mine\nssh-rsa AAAAme me@home\n{Key}", TestContext.Current.CancellationToken);
        await RunAsync(RemoteScripts.AddKey(Key, RemoteScripts.Quote(AuthorizedKeys)));
        await RunAsync(RemoteScripts.AddKey(Key, RemoteScripts.Quote(AuthorizedKeys)));
        Assert.Equal(["# mine", "ssh-rsa AAAAme me@home", Line], await ReadAsync());

        await RunAsync(RemoteScripts.RemoveKey(Key, RemoteScripts.Quote(AuthorizedKeys)));
        Assert.Equal(["# mine", "ssh-rsa AAAAme me@home"], await ReadAsync());
    }

    [Fact]
    public async Task Machine_tells_the_worker_there_and_its_key_for_NATS()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Workers' machines run Windows.");
        var root = Path.Combine(_folder, "Skipestro", "Worker");
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "versions", "1.2.0"));
        var inspect = $"$env:LOCALAPPDATA = {RemoteScripts.Quote(_folder)}\n{RemoteScripts.Inspect}";
        Assert.Equal((null, null), Read(await RunAsync(inspect)));

        await File.WriteAllTextAsync(Path.Combine(root, "versions", "1.2.0", "Skipestro.Worker.exe"), "", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(root, "appsettings.json"),
            System.Text.Json.JsonSerializer.Serialize(new { Worker = new { Id = "w1", DatabasePath = Path.Combine(data, "worker.db") } }),
            TestContext.Current.CancellationToken);
        Assert.Equal(("w1", null), Read(await RunAsync(inspect)));

        await File.WriteAllTextAsync(Path.Combine(data, "nats.key.pub"), "UKEY", TestContext.Current.CancellationToken);
        Assert.Equal(("w1", "UKEY"), Read(await RunAsync(inspect)));

        static (string?, string?) Read(string output)
        {
            var machine = Ssh.ReadMachine(output);
            return (machine.WorkerId, machine.NatsKey);
        }
    }

    private Task<string[]> ReadAsync() => File.ReadAllLinesAsync(AuthorizedKeys, TestContext.Current.CancellationToken);

    private static async Task<string> RunAsync(string script)
    {
        var result = await new SystemPrograms().RunAsync(
            "pwsh", ["-NoProfile", "-NonInteractive", "-Command", $"$ErrorActionPreference = 'Stop'\n{script}"], TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, $"pwsh ended with exit code {result.ExitCode}: {result.Error}{result.Output}");
        return result.Output;
    }
}
