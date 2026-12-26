using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tunnels;

/// <summary>Runs ssh for a tunnel, once per connection, and for the commands the master gives a worker's machine.</summary>
public sealed class TunnelConnection(TunnelKey key, IOptions<MasterOptions> options, ILogger<TunnelConnection> logger)
{
    /// <summary>The name the host keys are filed under, so that the machine's address may change without them.</summary>
    private const string HostKeyAlias = "agentswarm-worker";

    /// <summary>What <c>ssh -v</c> says besides its debug lines when nothing is wrong.</summary>
    private static readonly string[] Chatter = ["debug", "OpenSSH_", "Authenticated to ", "Transferred: ", "Bytes per second: "];

    private readonly Lock _knownHostsLock = new();

    /// <summary>
    /// Connects, calls <paramref name="connected"/> once every port is forwarded, and returns when the connection has
    /// ended, with ssh's last word on why.
    /// </summary>
    public async Task<string> RunAsync(Tunnel tunnel, IReadOnlyList<int> ports, Action connected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tunnel);
        ArgumentNullException.ThrowIfNull(ports);
        ArgumentNullException.ThrowIfNull(connected);
        if (ports.Count == 0)
        {
            return "Nothing to forward: neither NATS nor a repository of the catalog is on localhost.";
        }

        // -v is the only way ssh tells that the ports are forwarded.
        List<string> further =
        [
            "-v", "-N",
            // Without it a connection whose ports are still held by the one just lost would stay up forwarding nothing.
            "-o", "ExitOnForwardFailure=yes",
        ];
        foreach (var port in ports)
        {
            further.AddRange(["-R", string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{port}:127.0.0.1:{port}")]);
        }

        using var process = await StartAsync(tunnel, further, null, cancellationToken);

        // Ends the reading below too: a read from a pipe is not cancelled on every system.
        using var stop = cancellationToken.Register(() => Kill(process));
        try
        {
            ProcessJob.Add(process);
            process.OutputDataReceived += (_, _) => { };
            process.BeginOutputReadLine();

            string? error = null;
            var forwarded = 0;
            while (await process.StandardError.ReadLineAsync(CancellationToken.None) is { } line)
            {
                logger.LogDebug("ssh {Tunnel}: {Line}", tunnel.Name, line);
                if (line.StartsWith("debug1: remote forward success for:", StringComparison.Ordinal) && ++forwarded == ports.Count)
                {
                    connected();
                }
                else if (!string.IsNullOrWhiteSpace(line) && !Chatter.Any(c => line.StartsWith(c, StringComparison.Ordinal)))
                {
                    error = line.Trim();
                }
            }

            await process.WaitForExitAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            return error ?? string.Create(CultureInfo.InvariantCulture, $"ssh ended with exit code {process.ExitCode}.");
        }
        finally
        {
            Kill(process);
        }
    }

    /// <summary>
    /// Gives the worker's machine a command. The master's key gets it no further than to <c>control.ps1</c> there, which
    /// decides what to make of it.
    /// </summary>
    public async Task<CommandResult> RunCommandAsync(Tunnel tunnel, string command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tunnel);
        using var process = await StartAsync(tunnel, [], command, cancellationToken);
        using var stop = cancellationToken.Register(() => Kill(process));
        try
        {
            ProcessJob.Add(process);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var result = new CommandResult(await output, await error, 0);
            await process.WaitForExitAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            return result with { ExitCode = process.ExitCode };
        }
        finally
        {
            Kill(process);
        }
    }

    private async Task<Process> StartAsync(Tunnel tunnel, IEnumerable<string> further, string? command, CancellationToken cancellationToken)
    {
        await key.GetPublicKeyAsync(cancellationToken);
        var knownHosts = Path.Combine(key.Folder, $"{tunnel.Name}.known_hosts");
        var lines = string.Concat(tunnel.HostKeys.Select(k => $"{HostKeyAlias} {k}\n"));
        lock (_knownHostsLock)
        {
            // Left alone while it is right, as another ssh may be reading it.
            if (!File.Exists(knownHosts) || File.ReadAllText(knownHosts) != lines)
            {
                File.WriteAllText(knownHosts, lines);
            }
        }

        var start = new ProcessStartInfo(TunnelOptions.Program(options.Value.Tunnels.SshCommand, "ssh"))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in Arguments(tunnel, further, command, key.PrivateKeyPath, knownHosts))
        {
            start.ArgumentList.Add(argument);
        }

        return Process.Start(start) ?? throw new InvalidOperationException("Could not start ssh.");
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    private static List<string> Arguments(Tunnel tunnel, IEnumerable<string> further, string? command, string privateKey, string knownHosts)
    {
        var target = SshTarget.Parse(tunnel.Target) ?? throw new ArgumentException($"'{tunnel.Target}' is no SSH target.", nameof(tunnel));
        List<string> arguments =
        [
            // No one's ssh configuration applies.
            "-T", "-F", "none",
            "-i", privateKey,
            "-o", "IdentitiesOnly=yes",
            "-o", "BatchMode=yes",
            "-o", "StrictHostKeyChecking=yes",
            "-o", $"HostKeyAlias={HostKeyAlias}",
            // Quoted, as ssh takes several files here, separated by spaces.
            "-o", $"UserKnownHostsFile=\"{knownHosts.Replace('\\', '/')}\"",
            "-o", "ConnectTimeout=10",
            // These two notice a machine that went away without a word.
            "-o", "ServerAliveInterval=15",
            "-o", "ServerAliveCountMax=3",
        ];
        arguments.AddRange(further);
        arguments.AddRange(["-l", target.User, "-p", target.Port.ToString(CultureInfo.InvariantCulture), target.Host]);
        if (command is not null)
        {
            arguments.Add(command);
        }

        return arguments;
    }
}

/// <summary>What came of a command on a worker's machine; ssh itself ends with 255 when it does not get there.</summary>
public sealed record CommandResult(string Output, string Error, int ExitCode);
