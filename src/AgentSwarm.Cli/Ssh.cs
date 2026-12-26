using System.Text;
using System.Text.Json;

namespace AgentSwarm.Cli;

/// <summary>Where ssh really goes for a target, after the person's own ssh configuration, which the master does not see.</summary>
internal sealed record SshDestination(string User, string Host, int Port)
{
    public override string ToString() => Port == 22 ? $"{User}@{Host}" : $"{User}@{Host}:{Port}";
}

/// <summary>Reaches worker machines as the person at the terminal does, with their keys and configuration.</summary>
internal sealed class Ssh(IPrograms programs)
{
    /// <summary>Runs PowerShell on the machine and returns what it wrote.</summary>
    /// <param name="target">As ssh takes it, or <c>user@host:port</c>.</param>
    public Task<ProgramResult> TryRunAsync(string target, string script, CancellationToken cancellationToken) =>
        programs.RunAsync(
            "ssh",
            PowerShellArguments(target, $"$ProgressPreference = 'SilentlyContinue'; $ErrorActionPreference = 'Stop'\n{script}"),
            cancellationToken);

    /// <summary>The arguments that have ssh run PowerShell on a machine.</summary>
    /// <param name="batch">Whether ssh is to fail rather than ask for a password.</param>
    public static IReadOnlyList<string> PowerShellArguments(string target, string script, bool batch = true)
    {
        // Encoded, so that neither shell on the way takes the quotes apart.
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return
        [
            "-T", "-o", $"BatchMode={(batch ? "yes" : "no")}", "-o", "ConnectTimeout=10", .. TargetArguments(target),
            $"pwsh -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand {encoded}",
        ];
    }

    public async Task<string> RunAsync(string target, string script, CancellationToken cancellationToken)
    {
        var result = await TryRunAsync(target, script, cancellationToken);
        return result.ExitCode == 0
            ? result.Output
            : throw new CliException($"A command on {target} failed (exit code {result.ExitCode}): {Told(result)}");
    }

    public static RemoteMachine ReadMachine(string output) =>
        JsonSerializer.Deserialize<RemoteMachine>(output) ?? throw new CliException($"The machine answered '{output}'.");

    public async Task<SshDestination> ResolveAsync(string target, CancellationToken cancellationToken)
    {
        var result = await programs.RunAsync("ssh", ["-G", target], cancellationToken);
        var settings = result.Output
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(' ', 2))
            .Where(parts => parts.Length == 2)
            .ToLookup(parts => parts[0], parts => parts[1]);
        return settings["user"].FirstOrDefault() is { } user
            && settings["hostname"].FirstOrDefault() is { } host
            && int.TryParse(settings["port"].FirstOrDefault(), out var port)
            ? new SshDestination(user, host, port)
            : throw new CliException($"ssh does not know '{target}': {Told(result)}");
    }

    /// <summary>The host keys the person's ssh trusts for a machine; the master is to trust the same ones.</summary>
    public async Task<IReadOnlyList<string>> KnownHostKeysAsync(SshDestination destination, CancellationToken cancellationToken)
    {
        var name = destination.Port == 22 ? destination.Host : $"[{destination.Host}]:{destination.Port}";
        var result = await programs.RunAsync("ssh-keygen", ["-F", name], cancellationToken);
        var keys = result.Output
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            // Comments, and keys marked as revoked or as an authority's.
            .Where(line => line[0] is not ('#' or '@'))
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length >= 3)
            .Select(parts => $"{parts[1]} {parts[2]}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return keys.Count > 0
            ? keys
            : throw new CliException($"~/.ssh/known_hosts has no host key for {name}: connect once with ssh and accept it, then run this again.");
    }

    public static string Told(ProgramResult result) =>
        result.Error.Trim() is { Length: > 0 } error ? error : result.Output.Trim();

    private static string[] TargetArguments(string target)
    {
        var colon = target.LastIndexOf(':');
        return colon > 0 ? ["-p", target[(colon + 1)..], target[..colon]] : [target];
    }
}
