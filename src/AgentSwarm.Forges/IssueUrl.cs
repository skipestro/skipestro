using System.Globalization;

namespace AgentSwarm.Forges;

/// <summary>Reads the addresses of issues on forges where they are <c>&lt;site&gt;/&lt;owner&gt;/&lt;repository&gt;/issues/&lt;number&gt;</c>.</summary>
public static class IssueUrl
{
    /// <summary>The issue <paramref name="url"/> leads to, also to a comment there, or null if it is no issue on <paramref name="site"/>.</summary>
    public static IssueAddress? Read(Uri site, string url)
    {
        ArgumentNullException.ThrowIfNull(site);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || address.Scheme is not ("http" or "https")
            || !string.Equals(address.Host, site.Host, StringComparison.OrdinalIgnoreCase)
            || address.Port != site.Port)
        {
            return null;
        }

        var root = site.AbsolutePath.TrimEnd('/') + "/";
        if (!address.AbsolutePath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return address.AbsolutePath[root.Length..].TrimEnd('/').Split('/') is [{ Length: > 0 } owner, { Length: > 0 } repository, "issues", var number]
            && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? new IssueAddress($"{owner}/{repository}", parsed)
            : null;
    }
}
