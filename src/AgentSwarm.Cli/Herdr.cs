using System.Text.Json;

namespace AgentSwarm.Cli;

/// <summary>A machine added to this user's Herdr.</summary>
internal sealed record HerdrMachine(string Name, string? Target);

/// <summary>This user's herdr-core, through <c>hc</c>.</summary>
internal sealed class Herdr(IPrograms programs, string command)
{
    /// <summary>The <c>hc</c> of its installer if it is there, since a terminal from before that lacks it on its PATH.</summary>
    public static string DefaultCommand()
    {
        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "herdr-core", "hc.exe");
        return File.Exists(installed) ? installed : "hc";
    }

    public async Task<HerdrMachine?> FindAsync(string target, CancellationToken cancellationToken)
    {
        var result = await programs.RunAsync(command, ["machine", "ls", "--json"], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new CliException($"hc machine ls failed: {Ssh.Told(result)}");
        }

        using var list = JsonDocument.Parse(result.Output);
        return list.RootElement.GetProperty("machines").EnumerateArray()
            .Select(m => new HerdrMachine(m.GetProperty("name").GetString()!, m.TryGetProperty("target", out var t) ? t.GetString() : null))
            .FirstOrDefault(m => string.Equals(m.Target, target, StringComparison.OrdinalIgnoreCase));
    }

    public async Task AddAsync(string target, CancellationToken cancellationToken)
    {
        if (await programs.RunHereAsync(command, ["machine", "add", "--install", target], cancellationToken) != 0)
        {
            throw new CliException($"Herdr could not add {target}.");
        }
    }

    /// <summary>Starts the worker in a terminal of its machine's Herdr, where it is closed with Ctrl+C.</summary>
    public async Task StartWorkerAsync(HerdrMachine machine, string startScript, CancellationToken cancellationToken)
    {
        var result = await programs.RunAsync(
            command,
            ["run", "--bg", "--no-parent", "--on", machine.Name, "--name", "agentswarm-worker", "--", "pwsh", "-NoProfile", "-File", startScript],
            cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new CliException($"Herdr could not start the worker: {Ssh.Told(result)}");
        }
    }
}
