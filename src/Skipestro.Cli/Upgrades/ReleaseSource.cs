using Skipestro.Messaging.Releases;

namespace Skipestro.Cli.Upgrades;

/// <summary>
/// Where versions of Skipestro are found: a repository on GitHub, which has several, or a folder or another address with the one
/// release deploy/publish.ps1 wrote. What a list of versions says is not signed; the release that is fetched is.
/// </summary>
internal sealed class ReleaseSource
{
    private readonly HttpClient _http;
    private readonly GitHubReleases? _gitHub;

    /// <param name="source">As the person gave it.</param>
    /// <param name="preReleases">Take pre-releases on GitHub too, even if the address does not say so.</param>
    public ReleaseSource(string source, HttpClient http, bool preReleases = false)
    {
        _http = http;
        _gitHub = GitHubReleases.At(source, http, preReleases);
        if (_gitHub is null && preReleases)
        {
            throw new CliException($"Only a repository on GitHub has pre-releases, such as https://github.com/owner/name, not {source}.");
        }

        Location = _gitHub?.Location ?? (IsAddress(source) ? source.TrimEnd('/') : Path.GetFullPath(source));
    }

    /// <summary>The folder's full path, or the address without a version, to be used again from anywhere.</summary>
    public string Location { get; }

    /// <summary>Where a master is to look for newer versions; null for a folder, which its service may not be able to read.</summary>
    public string? ForMaster => IsAddress(Location) ? Location : null;

    /// <summary>The release of a version, or the latest one.</summary>
    public ReleaseFeed Feed(string? version) => new(_gitHub is not null && version is not null ? _gitHub.Address(version) : Location, _http);

    /// <summary>The versions there are, the newest first.</summary>
    public async Task<IReadOnlyList<string>> ListAsync(ReleaseTrust trust, CancellationToken cancellationToken) => _gitHub is not null
        ? await _gitHub.ListAsync(cancellationToken)
        : [(await Feed(null).ReadAsync(trust, cancellationToken)).Version.Split('+')[0]];

    private static bool IsAddress(string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri) && !uri.IsFile;
}
