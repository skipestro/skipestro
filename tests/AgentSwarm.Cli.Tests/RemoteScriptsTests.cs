namespace AgentSwarm.Cli.Tests;

/// <summary>Runs the scripts for the worker's machine here, on a file of the test's own.</summary>
public sealed class RemoteScriptsTests : IDisposable
{
    private const string Key = "ssh-ed25519 AAAAmaster+key/1 agentswarm-master";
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

    private Task<string[]> ReadAsync() => File.ReadAllLinesAsync(AuthorizedKeys, TestContext.Current.CancellationToken);

    private static async Task RunAsync(string script)
    {
        var result = await new SystemPrograms().RunAsync(
            "pwsh", ["-NoProfile", "-NonInteractive", "-Command", $"$ErrorActionPreference = 'Stop'\n{script}"], TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, result.Error);
    }
}
