using System.Text.RegularExpressions;

namespace Skipestro.Master.Tunnels;

/// <summary>
/// The ports a worker on another machine needs: NATS and the catalog's clone URLs, where they
/// name localhost. The same addresses then hold on both machines.
/// </summary>
internal static partial class TunnelPorts
{
    public static IReadOnlyList<int> For(string natsUrl, IEnumerable<CatalogRepository> repositories, IEnumerable<int> further)
    {
        var ports = new SortedSet<int>(further);
        foreach (var url in natsUrl.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            Add(url.Contains("://", StringComparison.Ordinal) ? url : $"nats://{url}");
        }

        foreach (var repository in repositories)
        {
            Add(ScpLike().Match(repository.Url) is { Success: true } match ? $"ssh://{match.Groups["host"].Value}" : repository.Url);
        }

        return [.. ports];

        void Add(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.IsFile || !uri.IsLoopback)
            {
                return;
            }

            var port = uri.Port > 0 ? uri.Port : uri.Scheme switch
            {
                "nats" or "tls" => 4222,
                "ssh" => 22,
                "git" => 9418,
                _ => 0,
            };
            if (port > 0)
            {
                ports.Add(port);
            }
        }
    }

    /// <summary>Whether git reaches the address by SSH.</summary>
    public static bool IsSsh(string url) => url.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) || ScpLike().IsMatch(url);

    /// <summary>Git's short form of an SSH address, <c>git@host:path</c>; a drive letter is no host.</summary>
    [GeneratedRegex(@"\A([^@/\\:]+@)?(?<host>[^@/\\:]{2,}):(?!//)")]
    private static partial Regex ScpLike();
}
