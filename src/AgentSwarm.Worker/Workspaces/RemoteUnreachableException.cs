using System.Text.RegularExpressions;

namespace AgentSwarm.Worker.Workspaces;

/// <summary>
/// Git could not talk to a repository's remote: no connection, or one that broke. The same command may work
/// later, unlike one the remote refused.
/// </summary>
public sealed partial class RemoteUnreachableException(string message) : InvalidOperationException(message)
{
    /// <summary>
    /// Whether git failed for want of a connection. Git has one exit code for every failure, so its words, ssh's and
    /// curl's decide; what the remote itself says (<c>remote:</c>) does not count.
    /// </summary>
    internal static bool Explains(string gitError) =>
        gitError.Split('\n').Any(line => !line.StartsWith("remote:", StringComparison.Ordinal) && NoConnection().IsMatch(line));

    [GeneratedRegex(
        "connection (refused|reset|was reset|timed out|closed)|connection to .+ closed by remote host|(connect|operation) timed out" +
        "|timeout, server .+ not responding|no route to host|network is (unreachable|down)|broken pipe" +
        "|could not resolve host|temporary failure in name resolution|failed to connect|could not connect to server|requested URL returned error: 5\\d\\d",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoConnection();
}
