using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Skipestro.Forges.Forgejo;
using Skipestro.Forges.GitHub;
using Skipestro.Tests.Shared;

namespace Skipestro.Forges.Tests;

/// <summary>How the adapter signs in as a GitHub App.</summary>
public sealed class GitHubAppTests : IDisposable
{
    private const string Installations = "GET /app/installations?per_page=100";
    private const string Tokens = "POST /app/installations/7/access_tokens";
    private const string Projects = "GET /installation/repositories?per_page=100&page=1";

    private readonly RSA _key = RSA.Create(2048);
    private readonly FakeGitHub _gitHub = new();
    private readonly ManualClock _clock = new();
    private readonly GitHubAdapter _adapter;

    public GitHubAppTests()
    {
        _adapter = new GitHubAdapter(new Uri("https://github.com"), _key.ExportRSAPrivateKeyPem(), _clock, "42", _gitHub);
        _gitHub.On(Installations, """[{"id":7,"account":{"login":"team"},"suspended_at":null}]""");
        _gitHub.On(Tokens, Token("first"), Token("second", minutes: 120));
        _gitHub.On(Projects, """{"total_count":0,"repositories":[]}""");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _adapter.Dispose();
        _gitHub.Dispose();
        _key.Dispose();
    }

    [Fact]
    public async Task Token_is_asked_for_with_the_key_and_serves_until_shortly_before_it_ends()
    {
        await _adapter.GetProjectsAsync(Ct);
        _clock.Now += TimeSpan.FromMinutes(54);
        await _adapter.GetProjectsAsync(Ct);

        Assert.Equal(["/app/installations", "/app/installations/7/access_tokens", "/installation/repositories", "/installation/repositories"], Asked());
        Assert.All(_gitHub.Requests[2..], r => Assert.Equal("Bearer first", r.Authorization));
        var parts = _gitHub.Requests[1].Authorization!["Bearer ".Length..].Split('.');
        Assert.True(_key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(parts[1]))!;
        var now = _clock.Now.AddMinutes(-54).ToUnixTimeSeconds();
        Assert.Equal(("42", now - 60, now + 540), ((string?)claims["iss"], (long)claims["iat"]!, (long)claims["exp"]!));

        _clock.Now += TimeSpan.FromMinutes(2);
        await _adapter.GetProjectsAsync(Ct);
        Assert.Equal("Bearer second", _gitHub.Requests[^1].Authorization);
    }

    [Fact]
    public async Task Requests_at_once_share_a_token()
    {
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _adapter.GetProjectsAsync(Ct)));

        Assert.Single(Asked(), p => p.EndsWith("/access_tokens", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Request_whose_token_is_refused_goes_out_again_with_a_new_one_and_its_body_but_once_only()
    {
        const string comments = "POST /repos/team/app/issues/5/comments";
        _gitHub.On(comments, """{"message":"Bad credentials"}""", HttpStatusCode.Unauthorized);

        var failure = await Assert.ThrowsAsync<ForgeException>(() => _adapter.CommentPullRequestAsync("team/app", 5, "Hi", Ct));

        Assert.Contains("401", failure.Message, StringComparison.Ordinal);
        Assert.Equal(
            [("Bearer first", """{"body":"Hi"}"""), ("Bearer second", """{"body":"Hi"}""")],
            _gitHub.Requests.Where(r => r.Url.EndsWith("/comments", StringComparison.Ordinal)).Select(r => (r.Authorization!, r.Body)));
    }

    [Fact]
    public async Task Projects_are_those_the_app_is_installed_for_though_GitHub_says_it_may_not_push()
    {
        _gitHub.On(Projects, new JsonObject { ["repositories"] = new JsonArray([.. Enumerable.Range(1, 100).Select(n => (JsonNode)Project($"app{n}", archived: n > 1))]) }.ToJsonString());
        _gitHub.On(Projects.Replace("&page=1", "&page=2", StringComparison.Ordinal), new JsonObject { ["repositories"] = new JsonArray(Project("web")) }.ToJsonString());

        // Workers get a token for HTTPS, so that is the way they are to go.
        Assert.Equal(
            [("team/app1", "https://github.com/team/app1.git"), ("team/web", "https://github.com/team/web.git")],
            (await _adapter.GetProjectsAsync(Ct)).Select(p => (p.Project, p.Url)));
    }

    [Fact]
    public async Task Rights_the_app_lacks_are_named()
    {
        _gitHub.On(Tokens, Token("first", permissions: """{"contents":"write","issues":"read"}"""));

        var failure = await Assert.ThrowsAsync<ForgeException>(() => _adapter.GetProjectsAsync(Ct));

        Assert.Contains("write: issues, pull_requests.", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]", "installed nowhere")]
    [InlineData("""[{"id":7,"account":{"login":"team"},"suspended_at":"2026-01-01T00:00:00Z"}]""", "for team is suspended")]
    [InlineData("""[{"id":7,"account":{"login":"team"}},{"id":8,"account":{"login":"other"}}]""", "one only: team, other.")]
    public async Task App_that_has_not_one_installation_in_use_cannot_work(string installations, string reason)
    {
        _gitHub.On(Installations, installations);

        var failure = await Assert.ThrowsAsync<ForgeException>(() => _adapter.GetProjectsAsync(Ct));

        Assert.Contains(reason, failure.Message, StringComparison.Ordinal);
        Assert.Single(_gitHub.Requests);
    }

    [Theory]
    [InlineData("""{"contents":"write","issues":"write"}""", """{"repositories":["app"],"permissions":{"contents":"write"}}""")]
    [InlineData("""{"contents":"write","workflows":"write"}""", """{"repositories":["app"],"permissions":{"contents":"write","workflows":"write"}}""")]
    public async Task Git_signs_in_with_a_token_for_one_repository_and_its_code_alone(string permissions, string asked)
    {
        _gitHub.On(Installations, Installed(permissions));

        var signIn = await _adapter.SignInToGitAsync("Team/app", Ct);

        Assert.Equal(new GitSignIn("https://github.com", "x-access-token", "first"), signIn);
        Assert.Equal(asked, _gitHub.Requests[^1].Body);
        Assert.DoesNotContain("first", $"{signIn}", StringComparison.Ordinal);

        // The next command gets one of its own.
        Assert.Equal("second", (await _adapter.SignInToGitAsync("team/app", Ct))!.Password);
    }

    [Theory]
    [InlineData("""{"contents":"write"}""", "other/app", "which other/app is not of")]
    [InlineData("""{"contents":"read"}""", "team/app", "lacks the right to write contents")]
    public async Task Git_gets_no_token_for_what_the_app_may_not_push_to(string permissions, string project, string reason)
    {
        _gitHub.On(Installations, Installed(permissions));

        var failure = await Assert.ThrowsAsync<ForgeException>(() => _adapter.SignInToGitAsync(project, Ct));

        Assert.True(failure.Refused);
        Assert.Contains(reason, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, true)]
    [InlineData(HttpStatusCode.BadGateway, false)]
    public async Task Refusal_is_told_from_a_failure_that_passes(HttpStatusCode status, bool refused)
    {
        _gitHub.On(Installations, Installed("""{"contents":"write"}"""));
        _gitHub.On(Tokens, "{}", status);

        Assert.Equal(refused, (await Assert.ThrowsAsync<ForgeException>(() => _adapter.SignInToGitAsync("team/app", Ct))).Refused);
    }

    [Fact]
    public async Task User_s_token_is_not_given_to_workers()
    {
        using var adapter = new GitHubAdapter(new Uri("https://github.com"), "ghp_token", _clock, handler: _gitHub);

        Assert.Null(await adapter.SignInToGitAsync("team/app", Ct));
        Assert.Empty(_gitHub.Requests);

        // The master itself reads with it.
        Assert.Equal(
            new GitRemote("https://github.com/team/app.git", new GitSignIn("https://github.com", "x-access-token", "ghp_token")),
            await adapter.GetGitRemoteAsync("team/app", Ct));
    }

    [Fact]
    public async Task Limit_on_requests_holds_for_asking_for_tokens_too()
    {
        _gitHub.On(Installations, """{"message":"API rate limit exceeded"}""", HttpStatusCode.Forbidden);

        await Assert.ThrowsAsync<ForgeException>(() => _adapter.GetProjectsAsync(Ct));
        var closed = await Assert.ThrowsAsync<ForgeException>(() => _adapter.GetProjectsAsync(Ct));

        Assert.NotNull(closed.RetryAfter);
        Assert.Single(_gitHub.Requests);
    }

    [Fact]
    public void What_nobody_can_sign_in_with_is_told_before_GitHub_is_asked()
    {
        var gitHub = new GitHubFactory(_clock, NullLoggerFactory.Instance);
        var key = _key.ExportRSAPrivateKeyPem();

        Assert.Null(gitHub.SignInError(key, "42"));
        Assert.Null(gitHub.SignInError("ghp_token", null));
        Assert.Contains("app's id", gitHub.SignInError(key, null), StringComparison.Ordinal);
        Assert.Contains("cannot be read", gitHub.SignInError("ghp_token", "42"), StringComparison.Ordinal);
        Assert.Contains("cannot be read", gitHub.SignInError(_key.ExportRSAPublicKeyPem(), "42"), StringComparison.Ordinal);
        Assert.Contains("no apps", new ForgejoFactory(_clock, NullLoggerFactory.Instance).SignInError(key, "42"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ghp_token")]
    [InlineData("")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nbm90IGEga2V5\n-----END RSA PRIVATE KEY-----")]
    public async Task Forge_whose_key_is_none_fails_when_it_is_asked_for_something(string key)
    {
        using var adapter = new GitHubAdapter(new Uri("https://github.com"), key, _clock, "42", _gitHub);

        var failure = await Assert.ThrowsAsync<ForgeException>(() => adapter.GetProjectsAsync(Ct));

        Assert.Contains("private key", failure.Message, StringComparison.Ordinal);
        Assert.Empty(_gitHub.Requests);
    }

    private IEnumerable<string> Asked() => _gitHub.Requests.Select(r => new Uri(r.Url).AbsolutePath);

    private string Token(string token, int minutes = 60, string permissions = """{"contents":"write","issues":"write","pull_requests":"write","metadata":"read"}""") =>
        new JsonObject
        {
            ["token"] = token,
            ["expires_at"] = _clock.Now.AddMinutes(minutes).ToString("O"),
            ["permissions"] = JsonNode.Parse(permissions),
        }.ToJsonString();

    private static string Installed(string permissions) => $$"""[{"id":7,"account":{"login":"team"},"permissions":{{permissions}}}]""";

    private static JsonObject Project(string name, bool archived = false) => new()
    {
        ["full_name"] = $"team/{name}",
        ["ssh_url"] = $"git@github.com:team/{name}.git",
        ["clone_url"] = $"https://github.com/team/{name}.git",
        ["default_branch"] = "main",
        ["archived"] = archived,
        ["permissions"] = new JsonObject { ["push"] = false },
    };
}
