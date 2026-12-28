using System.Text.RegularExpressions;

namespace Skipestro.Master.Catalog;

/// <summary>Which server and which repository there an address git takes leads to, however it is written.</summary>
/// <param name="Host">The server.</param>
/// <param name="Port">Its port.</param>
/// <param name="Web">Whether it is reached over HTTP rather than SSH or git's own protocol.</param>
/// <param name="Path">The repository's path there, without slashes around it and without <c>.git</c>.</param>
internal sealed partial record GitAddress(string Host, int Port, bool Web, string Path)
{
    /// <summary>The parts of an address, or null for one that names no server, such as a folder.</summary>
    public static GitAddress? Of(string url)
    {
        if (ScpLike().Match(url) is { Success: true } match)
        {
            return new GitAddress(match.Groups["host"].Value, 22, false, Trimmed(match.Groups["path"].Value));
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.IsFile || uri.Host.Length == 0)
        {
            return null;
        }

        var web = uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        return new GitAddress(uri.Host, uri.Port > 0 ? uri.Port : uri.Scheme == "git" ? 9418 : 22, web, Trimmed(Uri.UnescapeDataString(uri.AbsolutePath)));
    }

    /// <summary>The address without the password that may be in it, nor over HTTP the user, who may be a token.</summary>
    public static string WithoutSecrets(string url) =>
        Credentials().Replace(url.Trim(), m => m.Groups["web"].Success || !m.Groups["user"].Success ? m.Groups["scheme"].Value : $"{m.Groups["scheme"].Value}{m.Groups["user"].Value}@");

    /// <summary>Whether both may be one server. A server has a port for each way to it, so ports tell only two of a kind apart.</summary>
    public bool IsOnServerOf(GitAddress other) =>
        string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase) && (Web != other.Web || Port == other.Port);

    public bool IsSameAs(GitAddress other) => IsOnServerOf(other) && string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);

    private static string Trimmed(string path)
    {
        var trimmed = path.Trim('/');
        return trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? trimmed[..^4] : trimmed;
    }

    /// <summary>Git's short form of an SSH address, <c>git@host:path</c>; a drive letter is no host.</summary>
    [GeneratedRegex(@"\A([^@/\\:]+@)?(?<host>[^@/\\:]{2,}):(?!//)(?<path>.+)\z")]
    private static partial Regex ScpLike();

    [GeneratedRegex(@"\A(?<scheme>(?<web>https?://)|[a-z+]+://)(?<user>[^@/:]+)?(:[^/]*)?@", RegexOptions.IgnoreCase)]
    private static partial Regex Credentials();
}
