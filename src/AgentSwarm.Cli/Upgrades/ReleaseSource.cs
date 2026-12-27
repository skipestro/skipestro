using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentSwarm.Messaging.Releases;

namespace AgentSwarm.Cli.Upgrades;

/// <summary>
/// Where versions of AgentSwarm are found: a generic package of Forgejo, which has several, or a folder or another address with
/// the one release deploy/publish.ps1 wrote. What a list of versions says is not signed; the release that is fetched is.
/// </summary>
internal sealed partial class ReleaseSource
{
    private const string Latest = "latest";
    private const int PageSize = 50;

    private readonly HttpClient _http;
    private readonly Match _package;

    /// <param name="source">As the person gave it.</param>
    public ReleaseSource(string source, HttpClient http)
    {
        _http = http;
        var address = Uri.TryCreate(source, UriKind.Absolute, out var uri) && !uri.IsFile;
        Location = address ? source.TrimEnd('/') : Path.GetFullPath(source);
        _package = Package().Match(address ? Location : "");
        if (_package.Success)
        {
            Location = _package.Groups["base"].Value;
        }
    }

    /// <summary>The folder's full path, or the address without a version, to be used again from anywhere.</summary>
    public string Location { get; }

    /// <summary>Whether it has more than the one release.</summary>
    public bool HasVersions => _package.Success;

    /// <summary>Where a master is to look for newer versions; null for a folder, which its service may not be able to read.</summary>
    public string? ForMaster => HasVersions ? $"{Location}/{Latest}" : Uri.TryCreate(Location, UriKind.Absolute, out var uri) && !uri.IsFile ? Location : null;

    /// <summary>The release of a version, or the latest one.</summary>
    public ReleaseFeed Feed(string? version) => new(HasVersions ? $"{Location}/{version ?? Latest}" : Location, _http);

    /// <summary>The versions there are, the newest first.</summary>
    public async Task<IReadOnlyList<string>> ListAsync(ReleaseTrust trust, CancellationToken cancellationToken)
    {
        if (!HasVersions)
        {
            return [(await Feed(null).ReadAsync(trust, cancellationToken)).Version.Split('+')[0]];
        }

        var name = _package.Groups["name"].Value;
        var versions = new List<SemVersion>();
        try
        {
            for (var page = 1; ; page++)
            {
                var address = $"{_package.Groups["host"].Value}/api/v1/packages/{_package.Groups["owner"].Value}?type=generic&q={name}&limit={PageSize}&page={page}";
                var found = await _http.GetFromJsonAsync<List<PackageDto>>(new Uri(address), cancellationToken) ?? [];
                foreach (var package in found.Where(p => p.Name == name))
                {
                    if (SemVersion.TryParse(package.Version, out var version))
                    {
                        versions.Add(version);
                    }
                }

                if (found.Count < PageSize)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new CliException($"The versions in {Location} could not be listed: {ex.Message}");
        }

        versions.Sort((a, b) => SemVersion.IsOlder(a.Text, b.Text) ? 1 : SemVersion.IsOlder(b.Text, a.Text) ? -1 : 0);
        return [.. versions.Select(v => v.Text)];
    }

    // With or without the version, as the master's settings have the address of the latest.
    [GeneratedRegex(@"^(?<base>(?<host>https?://.+)/api/packages/(?<owner>[^/]+)/generic/(?<name>[^/]+))(/[^/]+)?$")]
    private static partial Regex Package();

    private sealed record PackageDto(string? Name, string? Version);
}
