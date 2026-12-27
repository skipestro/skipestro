using System.Text;

namespace AgentSwarm.Cli.Masters;

/// <summary>deploy/install-master.ps1, which sees to the services, the rights and NATS.</summary>
internal interface IInstallScript
{
    /// <summary>Runs it from a folder; throws with its reason if it fails.</summary>
    /// <param name="folder">Only administrators can write there, as the script runs with their rights.</param>
    Task RunAsync(string folder, IReadOnlyList<string> arguments, Action<string> report);
}

/// <summary>The script as it is within this program, so that it always is of the version of the master it installs.</summary>
internal sealed class InstallScript(IPrograms programs) : IInstallScript
{
    private const string Main = "install-master.ps1";

    public async Task RunAsync(string folder, IReadOnlyList<string> arguments, Action<string> report)
    {
        foreach (var name in (string[])[Main, "NodeSetup.ps1"])
        {
            await using var resource = typeof(InstallScript).Assembly.GetManifestResourceStream(name)!;
            await using var file = File.Create(Path.Combine(folder, name));
            await resource.CopyToAsync(file);
        }

        // Parameters are named, all others are values.
        var call = string.Join(' ', arguments.Select(a => a.StartsWith('-') ? a : RemoteScripts.Quote(a)));
        var command =
            $$"""
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            $ProgressPreference = 'SilentlyContinue'
            try { & {{RemoteScripts.Quote(Path.Combine(folder, Main))}} {{call}} }
            catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }
            exit 0
            """;
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        var result = await programs.RunWithInputAsync(
            File.Exists(installed) ? installed : "pwsh",
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-OutputFormat", "Text", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command))],
            "",
            report,
            CancellationToken.None);
        if (result.ExitCode != 0)
        {
            throw new CliException(result.Error.Trim() is { Length: > 0 } reason ? reason : $"{Main} failed (exit code {result.ExitCode}).");
        }
    }
}
