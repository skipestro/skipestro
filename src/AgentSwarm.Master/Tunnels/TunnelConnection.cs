using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tunnels;

/// <summary>Runs ssh for a tunnel, once per connection.</summary>
public sealed class TunnelConnection(TunnelKey key, IOptions<MasterOptions> options, ILogger<TunnelConnection> logger)
{
    /// <summary>The name the host keys are filed under, so that the machine's address may change without them.</summary>
    private const string HostKeyAlias = "agentswarm-worker";

    /// <summary>What <c>ssh -v</c> says besides its debug lines when nothing is wrong.</summary>
    private static readonly string[] Chatter = ["debug", "OpenSSH_", "Authenticated to ", "Transferred: ", "Bytes per second: "];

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

        await key.GetPublicKeyAsync(cancellationToken);
        var knownHosts = Path.Combine(key.Folder, $"{tunnel.Name}.known_hosts");
        await File.WriteAllLinesAsync(knownHosts, tunnel.HostKeys.Select(k => $"{HostKeyAlias} {k}"), cancellationToken);

        var start = new ProcessStartInfo(TunnelOptions.Program(options.Value.Tunnels.SshCommand, "ssh"))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in Arguments(tunnel, ports, key.PrivateKeyPath, knownHosts))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start ssh.");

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

    internal static IReadOnlyList<string> Arguments(Tunnel tunnel, IReadOnlyList<int> ports, string privateKey, string knownHosts)
    {
        var target = SshTarget.Parse(tunnel.Target) ?? throw new ArgumentException($"'{tunnel.Target}' is no SSH target.", nameof(tunnel));
        List<string> arguments =
        [
            // -v is the only way ssh tells that the ports are forwarded. No one's ssh configuration applies.
            "-v", "-N", "-T", "-F", "none",
            "-i", privateKey,
            "-o", "IdentitiesOnly=yes",
            "-o", "BatchMode=yes",
            "-o", "StrictHostKeyChecking=yes",
            "-o", $"HostKeyAlias={HostKeyAlias}",
            // Quoted, as ssh takes several files here, separated by spaces.
            "-o", $"UserKnownHostsFile=\"{knownHosts.Replace('\\', '/')}\"",
            "-o", "ConnectTimeout=10",
            // Without it a connection whose ports are still held by the one just lost would stay up forwarding nothing;
            // the next two notice a machine that went away without a word.
            "-o", "ExitOnForwardFailure=yes",
            "-o", "ServerAliveInterval=15",
            "-o", "ServerAliveCountMax=3",
        ];
        foreach (var port in ports)
        {
            arguments.AddRange(["-R", string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{port}:127.0.0.1:{port}")]);
        }

        arguments.AddRange(["-l", target.User, "-p", target.Port.ToString(CultureInfo.InvariantCulture), target.Host]);
        return arguments;
    }
}
