using Skipestro.Forges;
using Skipestro.Master.Catalog;

namespace Skipestro.Master.Tests;

public sealed class RepositoryLookupTests
{
    private readonly ListedForge _forge = new(new("team/site", "https://hub.example/team/site.git", "trunk"), new("other/app", "https://hub.example/other/app.git", "main"));
    private readonly RepositoryLookup _lookup;

    public RepositoryLookupTests()
    {
        var catalog = new FakeCatalog(new MasterOptions
        {
            Forges =
            {
                ["hub"] = new ForgeOptions { Type = "fake", Url = "https://hub.example" },
                ["local"] = new ForgeOptions { Type = "fake", Url = "http://localhost:3300/git/" },
            },
            Repositories =
            {
                ["app"] = new CatalogRepository { Url = "https://hub.example/team/app.git", Forge = "hub", Project = "team/app" },
                ["tools"] = new CatalogRepository { Url = "ssh://git@localhost:2222/team/tools.git", Forge = "local", Project = "team/tools" },
                ["plain"] = new CatalogRepository { Url = "D:/bare/plain.git" },
            },
        });
        _lookup = new RepositoryLookup(catalog, new FakeForges([]) { Connected = { ["hub"] = _forge, ["local"] = new ListedForge() } });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("https://hub.example/team/app", "app")]
    [InlineData("git@hub.example:Team/App.git", "app")]
    [InlineData("https://someone:secret@hub.example/team/app.git", "app")]
    [InlineData("ssh://git@localhost:2222/team/tools", "tools")]
    [InlineData("http://localhost:3300/git/team/tools.git", "tools")]
    [InlineData("D:/bare/plain.git", "plain")]
    public async Task Clone_of_a_repository_in_the_catalog_is_known_however_its_address_is_written(string url, string name) =>
        Assert.Equal(new RepositoryFound(name), await _lookup.FindAsync(url, Ct));

    [Fact]
    public async Task New_repository_is_suggested_as_its_forge_has_it_with_the_address_of_the_clone()
    {
        var site = await _lookup.FindAsync("git@hub.example:team/site.git", Ct);
        Assert.Equal(new RepositorySuggestion("site", "git@hub.example:team/site.git", "trunk", "hub", "team/site", "https://hub.example/team/site.git"), site.Suggestion);

        // Its own name is taken.
        Assert.Equal("other-app", (await _lookup.FindAsync("https://hub.example/other/app", Ct)).Suggestion?.Name);
    }

    [Fact]
    public async Task What_the_forge_does_not_tell_is_said()
    {
        var hidden = (await _lookup.FindAsync("https://hub.example/team/hidden", Ct)).Suggestion!;
        Assert.Equal(("hidden", "hub", "team/hidden", null), (hidden.Name, hidden.Forge, hidden.Project, hidden.ForgeUrl));
        Assert.Contains("cannot write to 'team/hidden'", hidden.Problem, StringComparison.Ordinal);

        _forge.Error = "It is down.";
        Assert.Equal("It is down.", (await _lookup.FindAsync("https://hub.example/team/site", Ct)).Suggestion?.Problem);
    }

    [Theory]
    [InlineData("https://elsewhere.example/a/b c.git", "https://elsewhere.example/a/b c.git", "b-c")]
    [InlineData("https://token@elsewhere.example/a/b.git", "https://elsewhere.example/a/b.git", "b")]
    [InlineData("ssh://git:secret@elsewhere.example/a/b.git", "ssh://git@elsewhere.example/a/b.git", "b")]
    [InlineData("http://localhost:9000/team/tools.git", "http://localhost:9000/team/tools.git", "team-tools")]
    [InlineData(@"D:\bare\other", @"D:\bare\other", "other")]
    public async Task Repository_on_no_forge_has_its_address_without_secrets_and_a_name(string url, string shown, string name) =>
        Assert.Equal(new RepositorySuggestion(name, shown), (await _lookup.FindAsync(url, Ct)).Suggestion);

    /// <summary>A forge that is only asked what is there.</summary>
    private sealed class ListedForge(params ForgeProject[] projects) : IForge
    {
        public string? Error { get; set; }

        public Task<IReadOnlyList<ForgeProject>> GetProjectsAsync(CancellationToken cancellationToken) =>
            Error is null ? Task.FromResult<IReadOnlyList<ForgeProject>>(projects) : throw new ForgeException(Error);

        public Task<GitRemote> GetGitRemoteAsync(string project, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PullRequest> FindOrCreatePullRequestAsync(string project, string head, string baseBranch, string title, string body, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PullRequestStatus> GetPullRequestAsync(string project, long number, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<PullRequestComment>> GetCommentsAsync(string project, long number, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string?> MergePullRequestAsync(string project, long number, string headCommit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ClosePullRequestAsync(string project, long number, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CommentPullRequestAsync(string project, long number, string body, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
