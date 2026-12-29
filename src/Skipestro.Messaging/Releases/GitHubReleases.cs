using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skipestro.Messaging.Releases;

/// <summary>
/// The releases of a repository on GitHub, as deploy/release-github.ps1 makes them: one for each version, tagged
/// <c>release-&lt;version&gt;</c>. What GitHub's lists say is not signed; the release that is fetched is.
/// </summary>
public sealed partial class GitHubReleases
{
    private const string TagPrefix = "release-";
    private const string PreReleases = "#prereleases";
    private const int PageSize = 100;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private readonly HttpClient _http;
    private readonly string _repository;
    private readonly bool _preReleases;

    private GitHubReleases(string repository, bool preReleases, HttpClient http)
    {
        (_repository, _preReleases, _http) = (repository, preReleases, http);
        Location = $"https://github.com/{repository}{(preReleases ? PreReleases : "")}";
    }

    /// <summary>
    /// The repository's address. That pre-releases are wanted too is part of it, so that it reaches whoever is told the address.
    /// </summary>
    public string Location { get; }

    /// <summary>The releases at an address; null if it is not that of a repository on GitHub.</summary>
    /// <param name="preReleases">Take pre-releases too, even if the address does not say so.</param>
    public static GitHubReleases? At(string source, HttpClient http, bool preReleases = false)
    {
        var match = Repository().Match(source);
        return match.Success ? new GitHubReleases(match.Groups["repository"].Value, preReleases || match.Groups["pre"].Success, http) : null;
    }

    /// <summary>The address the files of a version are at.</summary>
    public string Address(string version) => $"https://github.com/{_repository}/releases/download/{TagPrefix}{version}";

    /// <summary>The newest version.</summary>
    /// <exception cref="ReleaseException">There is none, or GitHub does not tell.</exception>
    public async Task<string> LatestAsync(CancellationToken cancellationToken)
    {
        // One request in either case, as GitHub allows few without a token. The first page has the newest ones, but in no
        // order GitHub promises.
        var found = _preReleases
            ? await GetAsync<List<ReleaseDto>>($"releases?per_page={PageSize}", cancellationToken)
            : await GetAsync<ReleaseDto>("releases/latest", cancellationToken) is { } latest ? [latest] : null;
        return Versions(found ?? []).FirstOrDefault()
            ?? throw new ReleaseException($"There is no release in {Location}{(_preReleases ? "" : " that is no pre-release")}.");
    }

    /// <summary>The versions there are, the newest first.</summary>
    /// <exception cref="ReleaseException">GitHub does not tell.</exception>
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken)
    {
        List<ReleaseDto> releases = [];
        for (var page = 1; ; page++)
        {
            var found = await GetAsync<List<ReleaseDto>>($"releases?per_page={PageSize}&page={page}", cancellationToken)
                ?? throw new ReleaseException($"There is no repository {Location}, or not for everybody.");
            releases.AddRange(found);
            if (found.Count < PageSize)
            {
                return Versions(releases);
            }
        }
    }

    private List<string> Versions(IEnumerable<ReleaseDto> releases)
    {
        List<SemVersion> versions = [];
        foreach (var release in releases)
        {
            if (!release.Draft && (_preReleases || !release.Prerelease)
                && release.TagName is { } tag && tag.StartsWith(TagPrefix, StringComparison.Ordinal)
                && SemVersion.TryParse(tag[TagPrefix.Length..], out var version))
            {
                versions.Add(version);
            }
        }

        return SemVersion.NewestFirst(versions);
    }

    /// <returns>Null if there is no such thing.</returns>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"https://api.github.com/repos/{_repository}/{path}"));
        // GitHub refuses whoever gives no name.
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Skipestro", null));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            if (Header(response, "x-ratelimit-remaining") == "0" && !response.IsSuccessStatusCode)
            {
                var until = long.TryParse(Header(response, "x-ratelimit-reset"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                    ? $" until {DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime():HH:mm}"
                    : "";
                throw new ReleaseException($"GitHub answers no more requests from this address{until}.");
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ReleaseException($"The versions in {Location} could not be read: {ex.Message}");
        }
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    [GeneratedRegex(@"^https://github\.com/(?<repository>[A-Za-z0-9-]+/[A-Za-z0-9._-]+?)(\.git)?(/releases)?/?(?<pre>#prereleases)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Repository();

    private sealed record ReleaseDto(string? TagName, bool Draft, bool Prerelease);
}
