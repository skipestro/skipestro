using System.Text.RegularExpressions;
using AgentSwarm.Contracts;

namespace AgentSwarm.Master.Tunnels;

/// <summary>
/// An SSH connection the master keeps to a worker's machine, which forwards ports of that machine's localhost to the
/// same ports here. <paramref name="Name"/> is the worker's id, <paramref name="Target"/> is <c>user@host</c> or
/// <c>user@host:port</c>, <paramref name="HostKeys"/> are the machine's public host keys (<c>type base64</c>), the only
/// ones accepted, and <paramref name="Ports"/> those to forward besides the ones the master's settings call for.
/// </summary>
public sealed record Tunnel(string Name, string Target, IReadOnlyList<string> HostKeys, IReadOnlyList<int> Ports);

/// <summary>Request body of PUT /tunnels/{name}; see <see cref="Tunnel"/>.</summary>
public sealed record TunnelRequest(string? Target, IReadOnlyList<string>? HostKeys, IReadOnlyList<int>? Ports = null)
{
    /// <summary>What is wrong with the request, by field; empty if nothing is.</summary>
    public Dictionary<string, string[]> Validate(string name)
    {
        var errors = new Dictionary<string, string[]>();
        if (!Subjects.IsValidToken(name))
        {
            errors["name"] = [$"'{name}' may contain only letters, digits, '-' and '_', as a worker's id does."];
        }

        if (Target is null || SshTarget.Parse(Target) is null)
        {
            errors["target"] = [$"'{Target}' is not user@host or user@host:port."];
        }

        if (HostKeys is not { Count: > 0 })
        {
            errors["hostKeys"] = ["The machine's public host keys are needed: nobody is there to be asked whether to trust it."];
        }
        else if (HostKeys.Where(k => k is null || !SshTarget.IsHostKey(k)).ToList() is { Count: > 0 } wrong)
        {
            errors["hostKeys"] = [$"'{wrong[0]}' is not a public host key: its type and the key, such as 'ssh-ed25519 AAAA...'."];
        }

        if (Ports?.Any(p => p is < 1 or > 65535) == true)
        {
            errors["ports"] = ["A port is a number from 1 to 65535."];
        }

        return errors;
    }
}

/// <summary>A machine as ssh takes it.</summary>
internal sealed partial record SshTarget(string User, string Host, int Port)
{
    public static SshTarget? Parse(string target)
    {
        var match = Pattern().Match(target);
        if (!match.Success)
        {
            return null;
        }

        var port = 22;
        if (match.Groups["port"] is { Success: true } given && (!int.TryParse(given.Value, out port) || port is < 1 or > 65535))
        {
            return null;
        }

        return new SshTarget(match.Groups["user"].Value, match.Groups["host"].Value, port);
    }

    public static bool IsHostKey(string key) => HostKeyPattern().IsMatch(key);

    // Neither part may start with a dash, which ssh would take for an option.
    [GeneratedRegex(@"\A(?<user>[^\s@:-][^\s@:]*)@(?<host>[A-Za-z0-9][A-Za-z0-9.-]*)(:(?<port>[0-9]{1,5}))?\z")]
    private static partial Regex Pattern();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9@.-]* [A-Za-z0-9+/]+={0,2}\z")]
    private static partial Regex HostKeyPattern();
}

/// <summary>How a tunnel is doing.</summary>
public enum TunnelState
{
    /// <summary>Not up yet, and nothing has gone wrong so far.</summary>
    Connecting,

    /// <summary>All ports are forwarded.</summary>
    Connected,

    /// <summary>The last attempt failed or the connection was lost; the master keeps trying.</summary>
    Down,
}

/// <summary>
/// A tunnel with all the ports it forwards, those among them it was given itself, its state, since when it is in it, and ssh's last word on why it is down.
/// </summary>
public sealed record TunnelView(
    string Name, string Target, IReadOnlyList<int> Ports, IReadOnlyList<int> FurtherPorts, TunnelState State, DateTimeOffset Since, string? Error);
