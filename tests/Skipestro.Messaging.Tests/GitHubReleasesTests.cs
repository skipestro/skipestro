using System.Net;
using System.Text;
using Skipestro.Messaging.Releases;

namespace Skipestro.Messaging.Tests;

public sealed class GitHubReleasesTests : IDisposable
{
    private const string Address = "https://github.com/acme/skipestro";

    private readonly FakeGitHub _gitHub = new();
    private readonly HttpClient _http;

    public GitHubReleasesTests() => _http = new HttpClient(_gitHub);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _http.Dispose();

    [Theory]
    [InlineData(Address, Address)]
    [InlineData(Address + ".git", Address)]
    [InlineData(Address + "/releases/", Address)]
    [InlineData(Address + "#prereleases", Address + "#prereleases")]
    [InlineData("https://github.com/acme/some.name", "https://github.com/acme/some.name")]
    [InlineData(Address + "/releases/download/release-1.0.0", null)]
    [InlineData("http://github.com/acme/skipestro", null)]
    [InlineData("https://github.com.example/acme/skipestro", null)]
    [InlineData("D:\\releases", null)]
    public void Repository_is_known_by_its_address(string source, string? location) =>
        Assert.Equal(location, GitHubReleases.At(source, _http)?.Location);

    [Fact]
    public async Task Newest_version_is_taken_whatever_the_order_and_other_releases_are_passed_over()
    {
        _gitHub.Answers["releases?per_page=100"] = List(("release-0.9.0", false), ("release-0.10.0", true), ("v7.0.0", false), ("release-x", false));
        _gitHub.Answers["releases/latest"] = """{"tag_name":"release-0.9.0","draft":false,"prerelease":false}""";

        Assert.Equal("0.10.0", await At("#prereleases").LatestAsync(Ct));
        Assert.Equal("0.9.0", await At().LatestAsync(Ct));
        Assert.Equal(2, _gitHub.Asked.Count);
    }

    [Fact]
    public async Task Versions_are_listed_from_all_pages()
    {
        _gitHub.Answers["releases?per_page=100&page=1"] = List([.. Enumerable.Range(0, 100).Select(i => ($"release-0.{i}.0", true))]);
        _gitHub.Answers["releases?per_page=100&page=2"] = List(("release-0.100.0", false), ("release-0.0.1", false));

        var all = await At("#prereleases").ListAsync(Ct);
        Assert.Equal(102, all.Count);
        Assert.Equal(["0.100.0", "0.99.0"], all.Take(2));
        Assert.Equal(["0.100.0", "0.0.1"], await At().ListAsync(Ct));
    }

    [Fact]
    public async Task What_is_missing_or_refused_is_told()
    {
        Assert.Contains("no pre-release", await RefusedAsync(At().LatestAsync(Ct)), StringComparison.Ordinal);
        Assert.Contains("no repository", await RefusedAsync(At().ListAsync(Ct)), StringComparison.Ordinal);

        _gitHub.Limited = true;
        Assert.Contains("no more requests", await RefusedAsync(At("#prereleases").LatestAsync(Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Files_of_a_feed_are_all_of_the_release_found_first()
    {
        using var folder = new TemporaryFolder();
        var file = new ReleaseFile("cli.zip", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("cli"u8)), 3);
        _gitHub.Answers["releases?per_page=100"] = List(("release-1.0.0", true));
        _gitHub.Files["/acme/skipestro/releases/download/release-1.0.0/cli.zip"] = "cli";
        var feed = new ReleaseFeed(Address + "#prereleases", _http);
        var manifest = new ReleaseManifest("1.0.0", [file]);
        await feed.DownloadAsync(manifest, "cli.zip", folder.Path, Ct);

        _gitHub.Answers["releases?per_page=100"] = List(("release-2.0.0", true));
        await feed.DownloadAsync(manifest, "cli.zip", folder.Path, Ct);
        Assert.Single(_gitHub.Asked);
    }

    private GitHubReleases At(string more = "") => GitHubReleases.At(Address + more, _http)!;

    private static async Task<string> RefusedAsync(Task task) => (await Assert.ThrowsAsync<ReleaseException>(() => task)).Message;

    private static string List(params (string Tag, bool PreRelease)[] releases) =>
        $"[{string.Join(',', releases.Select(r => $$"""{"tag_name":"{{r.Tag}}","draft":false,"prerelease":{{(r.PreRelease ? "true" : "false")}}}"""))}]";

    private sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("skipestro-feed-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    /// <summary>The API and the files of the one repository acme/skipestro.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        /// <summary>By what follows the repository in the API's address.</summary>
        public Dictionary<string, string> Answers { get; } = [];

        /// <summary>By path.</summary>
        public Dictionary<string, string> Files { get; } = [];

        /// <summary>What the API was asked.</summary>
        public List<string> Asked { get; } = [];

        public bool Limited { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!;
            if (address.Host == "github.com")
            {
                return Task.FromResult(Answer(Files.GetValueOrDefault(address.AbsolutePath)));
            }

            Assert.StartsWith("https://api.github.com/repos/acme/skipestro/", address.AbsoluteUri, StringComparison.Ordinal);
            Assert.NotEmpty(request.Headers.UserAgent);
            var path = address.PathAndQuery["/repos/acme/skipestro/".Length..];
            Asked.Add(path);
            if (!Limited)
            {
                return Task.FromResult(Answer(Answers.GetValueOrDefault(path)));
            }

            var refusal = new HttpResponseMessage(HttpStatusCode.Forbidden);
            refusal.Headers.Add("x-ratelimit-remaining", "0");
            refusal.Headers.Add("x-ratelimit-reset", "1800000000");
            return Task.FromResult(refusal);
        }

        private static HttpResponseMessage Answer(string? content) => content is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
    }
}
