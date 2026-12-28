using System.Security.Cryptography;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Forges;
using Skipestro.Master.Catalog;
using Skipestro.Master.Tasks;
using Skipestro.Messaging.Tests;

namespace Skipestro.Master.Tests;

public sealed class CatalogServiceTests : IAsyncLifetime
{
    private readonly List<CatalogService> _services = [];
    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
    }

    public async ValueTask DisposeAsync()
    {
        _services.ForEach(s => s.Dispose());
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task Settings_are_taken_over_once_and_what_was_changed_since_stays()
    {
        var settings = Settings();
        var catalog = await LoadAsync(settings);
        Assert.Equal("ssh://forge/app.git", catalog.Current.Repositories["app"].Url);
        Assert.Equal("services/api", catalog.Current.Workspaces["shop"].Members["api"]);
        Assert.Equal("secret", catalog.Current.Forges["main"].Token);

        Assert.Equal(CatalogChange.Done, await catalog.SaveRepositoryAsync("app", Repository("app", requires: ["docker"]), Ct));
        settings.Repositories["late"] = Repository("late");
        settings.Forges["main"].Token = "";

        var again = await LoadAsync(settings);
        Assert.Equal(["docker"], again.Current.Repositories["app"].Requires);
        Assert.DoesNotContain("late", again.Current.Repositories.Keys);
        Assert.Equal("secret", again.Current.Forges["main"].Token);
    }

    [Fact]
    public async Task Settings_without_a_catalog_leave_it_to_a_later_start()
    {
        Assert.Empty((await LoadAsync(new MasterOptions())).Current.Repositories);

        Assert.Equal(2, (await LoadAsync(Settings())).Current.Repositories.Count);
    }

    [Fact]
    public async Task Settings_that_cannot_work_are_not_taken_over()
    {
        var settings = Settings();
        settings.Repositories["app"].Forge = "gone";

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => LoadAsync(settings));

        Assert.Contains("refers to forge 'gone'", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Token_is_not_in_the_database_as_it_is_and_one_that_cannot_be_read_is_missing()
    {
        await LoadAsync(Settings());
        await using var connection = await _db.Database.OpenAsync(Ct);
        var kept = await connection.QuerySingleAsync<byte[]>("SELECT token FROM forges");
        Assert.DoesNotContain("secret", System.Text.Encoding.UTF8.GetString(kept), StringComparison.Ordinal);

        Assert.Equal("", (await LoadAsync(new MasterOptions(), new FakeProtector { Readable = false })).Current.Forges["main"].Token);
    }

    [Fact]
    public async Task Where_no_token_can_be_kept_the_settings_one_serves_for_its_own_address_only()
    {
        var nowhere = new FakeProtector { Available = false };
        Assert.Equal("secret", (await LoadAsync(Settings(), nowhere)).Current.Forges["main"].Token);

        var settings = Settings();
        settings.Forges["main"].Url = "https://elsewhere.example";
        var catalog = await LoadAsync(settings, nowhere);

        Assert.Equal("", catalog.Current.Forges["main"].Token);
        Assert.Contains("under Master:Forges", Assert.Single((await catalog.SaveForgeAsync("main", new("fake", "https://forge.example", "new"), Ct)).Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Forge_keeps_its_token_unless_its_address_changes()
    {
        var catalog = await LoadAsync(new MasterOptions());
        Assert.Equal("A forge needs a token.", Assert.Single((await catalog.SaveForgeAsync("main", new("fake", "https://forge.example", null, "Bot", "bot@forge"), Ct)).Errors));
        Assert.Equal(CatalogChange.Done, await catalog.SaveForgeAsync("main", new("Fake", "https://forge.example", "secret", "Bot", "bot@forge"), Ct));
        Assert.Equal(CatalogChange.Done, await catalog.SaveForgeAsync("main", new("fake", "https://forge.example", null), Ct));
        Assert.Equal("secret", (await LoadAsync(new MasterOptions())).Current.Forges["main"].Token);

        var moved = await catalog.SaveForgeAsync("main", new("fake", "https://evil.example", null), Ct);

        Assert.Contains("needs its token anew", Assert.Single(moved.Errors), StringComparison.Ordinal);
        Assert.Equal("https://forge.example", catalog.Current.Forges["main"].Url);
        Assert.Equal(CatalogChange.Done, await catalog.SaveForgeAsync("main", new("fake", "https://new.example", "other"), Ct));
        Assert.Equal("other", (await LoadAsync(new MasterOptions())).Current.Forges["main"].Token);
    }

    [Fact]
    public async Task App_a_forge_is_signed_in_to_as_comes_and_goes_with_its_key()
    {
        var catalog = await LoadAsync(new MasterOptions());
        Assert.Equal(CatalogChange.Done, await catalog.SaveForgeAsync("main", new("fake", "https://forge.example", "key", "Bot", "bot@forge", "42"), Ct));

        // What changes something else need not repeat it.
        Assert.Equal(CatalogChange.Done, await catalog.SaveForgeAsync("main", new("fake", "https://forge.example", AuthorName: "Other"), Ct));
        Assert.Equal(("key", "42"), await SignInAsync());

        Assert.Contains("private key", Assert.Single((await catalog.SaveForgeAsync("main", new("fake", "https://forge.example", AppId: "43"), Ct)).Errors), StringComparison.Ordinal);
        Assert.Equal("wrong is no key", Assert.Single((await catalog.SaveForgeAsync("main", new("fake", "https://forge.example", "wrong", AppId: "43"), Ct)).Errors));
        Assert.Equal(("key", "42"), await SignInAsync());

        Assert.Equal(CatalogChange.Done, await catalog.SaveForgeAsync("main", new("fake", "https://forge.example", "token"), Ct));
        Assert.Equal(("token", null), await SignInAsync());

        async Task<(string, string?)> SignInAsync()
        {
            var forge = (await LoadAsync(new MasterOptions())).Current.Forges["main"];
            Assert.Equal((forge.Token, forge.AppId), (catalog.Current.Forges["main"].Token, catalog.Current.Forges["main"].AppId));
            return (forge.Token, forge.AppId);
        }
    }

    [Fact]
    public async Task App_in_the_settings_is_taken_over_and_serves_where_no_key_can_be_kept()
    {
        var settings = Settings();
        settings.Forges["main"].AppId = "42";

        Assert.Equal("42", (await LoadAsync(settings, new FakeProtector { Available = false })).Current.Forges["main"].AppId);
        settings.Forges["main"].AppId = "43";
        Assert.Equal("43", (await LoadAsync(settings, new FakeProtector { Available = false })).Current.Forges["main"].AppId);
    }

    [Fact]
    public async Task New_forge_needs_an_author_of_commits_who_stays_until_another_is_given()
    {
        var catalog = await LoadAsync(new MasterOptions());
        Assert.Contains("needs the name and the e-mail", Assert.Single((await SaveAsync(null, null)).Errors), StringComparison.Ordinal);
        Assert.Contains("both a name and", Assert.Single((await SaveAsync("Bot", " ")).Errors), StringComparison.Ordinal);
        Assert.Contains("not an e-mail address", Assert.Single((await SaveAsync("Bot", "bot")).Errors), StringComparison.Ordinal);
        Assert.Contains("cannot be the name", Assert.Single((await SaveAsync("Bot <x>", "bot@forge")).Errors), StringComparison.Ordinal);

        Assert.Equal(CatalogChange.Done, await SaveAsync(" Bot ", "bot@forge"));
        Assert.Equal(CatalogChange.Done, await SaveAsync(null, "7+bot@users.example"));
        Assert.Equal(CatalogChange.Done, await SaveAsync(null, null));

        var forge = (await LoadAsync(new MasterOptions())).Current.Forges["main"];
        Assert.Equal(("Bot", "7+bot@users.example"), (forge.AuthorName, forge.AuthorEmail));

        Task<CatalogChange> SaveAsync(string? name, string? email) =>
            catalog.SaveForgeAsync("main", new("fake", "https://forge.example", "secret", name, email), Ct);
    }

    [Fact]
    public async Task Forge_from_before_authors_were_kept_goes_on_without_one()
    {
        var catalog = await LoadAsync(Settings());

        Assert.Equal(CatalogChange.Done, await catalog.SaveForgeAsync("main", new("fake", "https://forge.example", "other"), Ct));
        Assert.Null(catalog.Current.AuthorIn(catalog.Current.Repositories["app"]));

        Assert.Equal(CatalogChange.Done, await catalog.SaveForgeAsync("main", new("fake", "https://forge.example", null, "Bot", "bot@forge"), Ct));
        Assert.Equal(new CommitAuthor("Bot", "bot@forge"), catalog.Current.AuthorIn(catalog.Current.Repositories["app"]));
        Assert.Null(catalog.Current.AuthorIn(catalog.Current.Repositories["api"]));
    }

    [Fact]
    public async Task What_others_refer_to_is_not_removed()
    {
        var catalog = await LoadAsync(Settings());

        Assert.Equal("Repositories are on it: 'app'.", (await catalog.RemoveForgeAsync("main", Ct)).InUse);
        Assert.Equal("Workspaces have it: 'shop'.", (await catalog.RemoveRepositoryAsync("app", Ct)).InUse);
        Assert.Equal(CatalogChange.NotFound, await catalog.RemoveRepositoryAsync("ghost", Ct));

        Assert.Equal(CatalogChange.Done, await catalog.RemoveWorkspaceAsync("shop", Ct));
        Assert.Equal(CatalogChange.Done, await catalog.RemoveRepositoryAsync("app", Ct));
        Assert.Equal(CatalogChange.Done, await catalog.RemoveForgeAsync("main", Ct));
        var left = (await LoadAsync(new MasterOptions())).Current;
        Assert.Equal(["api"], left.Repositories.Keys);
        Assert.Empty(left.Forges);
    }

    [Fact]
    public async Task Project_groups_what_is_in_the_catalog_and_loses_what_is_removed()
    {
        var catalog = await LoadAsync(Settings());

        Assert.Equal(CatalogChange.Done, await catalog.SaveProjectAsync("Online shop", new CatalogProject(["app", "api"], ["shop"]), Ct));
        var wrong = await catalog.SaveProjectAsync("a/b", new CatalogProject(["ghost"], ["nowhere"]), Ct);
        Assert.Equal(3, wrong.Errors.Count);

        Assert.Equal(CatalogChange.Done, await catalog.RemoveWorkspaceAsync("shop", Ct));
        Assert.Equal(CatalogChange.Done, await catalog.RemoveRepositoryAsync("app", Ct));
        foreach (var content in new[] { catalog.Current, (await LoadAsync(new MasterOptions())).Current })
        {
            var (name, project) = Assert.Single(content.Projects);
            Assert.Equal("Online shop", name);
            Assert.Equal(["api"], project.Repositories);
            Assert.Empty(project.Workspaces);
        }

        Assert.Equal(CatalogChange.Done, await catalog.RemoveProjectAsync("Online shop", Ct));
        Assert.Equal(CatalogChange.NotFound, await catalog.RemoveProjectAsync("Online shop", Ct));
        Assert.Empty((await LoadAsync(new MasterOptions())).Current.Projects);
    }

    [Theory]
    [InlineData("Test project", true)]
    [InlineData("Магазин", true)]
    [InlineData("", false)]
    [InlineData(" shop", false)]
    [InlineData("..", false)]
    [InlineData("shop/api", false)]
    [InlineData("shop\n", false)]
    public void Project_name_is_free_but_for_slashes(string name, bool fits) => Assert.Equal(fits, CatalogRules.IsProjectName(name));

    [Fact]
    public async Task Repository_and_workspace_stay_while_their_tasks_have_not_ended()
    {
        var catalog = await LoadAsync(Settings());
        var (target, _) = TaskTargets.Resolve(catalog.Current, null, "shop");
        var task = await _tasks.CreateAsync(target!.Top, "Add a page", "", Ct, target);

        Assert.Equal("Tasks that have not ended need it: 'Add a page'.", (await catalog.RemoveWorkspaceAsync("shop", Ct)).InUse);
        Assert.Contains("'Add a page'", (await catalog.SaveRepositoryAsync("app", Repository("app", project: "team/other"), Ct)).InUse, StringComparison.Ordinal);
        Assert.Equal(CatalogChange.Done, await catalog.SaveRepositoryAsync("app", Repository("app", requires: ["docker"]), Ct));

        await using var connection = await _db.Database.OpenAsync(Ct);
        await connection.ExecuteAsync("UPDATE tasks SET status = 'Done' WHERE id = @Id", new { task.Id });
        Assert.Equal(CatalogChange.Done, await catalog.RemoveWorkspaceAsync("shop", Ct));
    }

    [Fact]
    public async Task Drafts_of_a_repository_s_issues_go_with_it_and_those_by_hand_keep_it()
    {
        var settings = Settings();
        settings.Workspaces.Clear();
        var catalog = await LoadAsync(settings);
        await using var connection = await _db.Database.OpenAsync(Ct);
        var issue = await _tasks.CreateDraftAsync(TaskTarget.Alone("app"), "From an issue", "", null, null, Ct);
        await connection.ExecuteAsync("UPDATE tasks SET issue_repository = 'app', issue_number = 7 WHERE id = @Id", new { issue.Id });
        await connection.ExecuteAsync("INSERT INTO dismissed_issues (repository, number) VALUES ('app', 8)");
        var own = await _tasks.CreateDraftAsync(TaskTarget.Alone("app"), "By hand", "", null, null, Ct);

        Assert.Equal("Tasks that have not ended need it: 'By hand'.", (await catalog.RemoveRepositoryAsync("app", Ct)).InUse);
        Assert.NotNull(await _tasks.GetAsync(issue.Id, Ct));

        await connection.ExecuteAsync("DELETE FROM tasks WHERE id = @Id", new { own.Id });
        Assert.Equal(CatalogChange.Done, await catalog.RemoveRepositoryAsync("app", Ct));
        Assert.Null(await _tasks.GetAsync(issue.Id, Ct));
        Assert.Equal(0, await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM dismissed_issues"));
    }

    [Theory]
    [InlineData("../app", "ssh://forge/app.git", "main", "cannot be the name")]
    [InlineData("app2", "", "main", "needs the URL")]
    [InlineData("app2", "--upload-pack=calc", "main", "needs the URL")]
    [InlineData("app2", "ssh://forge/app.git", "a b", "Base branch")]
    public async Task Repository_that_cannot_work_is_refused(string name, string url, string branch, string error)
    {
        var catalog = await LoadAsync(Settings());
        var seen = catalog.Current;

        var change = await catalog.SaveRepositoryAsync(name, new CatalogRepository { Url = url, BaseBranch = branch }, Ct);

        Assert.Contains(error, Assert.Single(change.Errors), StringComparison.Ordinal);
        Assert.Same(seen, catalog.Current);
    }

    [Fact]
    public async Task Who_waits_for_a_change_is_told_of_it_and_of_one_missed()
    {
        var catalog = await LoadAsync(Settings());
        var seen = catalog.Current;
        var waiting = catalog.ChangedAsync(seen, Ct);
        Assert.False(waiting.IsCompleted);

        await catalog.SaveWorkspaceAsync("other", new CatalogWorkspace { Root = "app" }, Ct);

        await waiting.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(catalog.ChangedAsync(seen, Ct).IsCompleted);
        Assert.Same(seen.Repositories["app"], catalog.Current.Repositories["app"]);
    }

    [Fact]
    public void Windows_keeps_a_token_for_the_account()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is there on Windows only.");
        var protector = new TokenProtector();

        byte[] kept;
        try
        {
            kept = protector.Protect("secret");
        }
        catch (CryptographicException ex) when ((ex.HResult & 0xFFFF) == 5)
        {
            Assert.Skip("Windows denies DPAPI to a user who came by SSH with a key, as a worker's agents do.");
            throw;
        }

        Assert.Equal("secret", protector.Unprotect(kept));
        kept[^1] ^= 1;
        Assert.Null(protector.Unprotect(kept));
    }

    private async Task<CatalogService> LoadAsync(MasterOptions settings, TokenProtector? protector = null)
    {
        var service = new CatalogService(
            _db.Database, protector ?? new FakeProtector(), [new FakeFactory()], Options.Create(settings), TimeProvider.System, NullLogger<CatalogService>.Instance);
        _services.Add(service);
        await service.LoadAsync(Ct);
        return service;
    }

    private static MasterOptions Settings() => new()
    {
        Forges = { ["main"] = new ForgeOptions { Type = "fake", Url = "https://forge.example", Token = "secret" } },
        Repositories = { ["app"] = Repository("app"), ["api"] = new CatalogRepository { Url = "ssh://forge/api.git" } },
        Workspaces = { ["shop"] = new CatalogWorkspace { Root = "app", Members = { ["api"] = "services/api" } } },
    };

    private static CatalogRepository Repository(string name, string? project = null, List<string>? requires = null) =>
        new() { Url = $"ssh://forge/{name}.git", Forge = "main", Project = project ?? $"team/{name}", Requires = requires ?? [] };

    private sealed class FakeProtector : TokenProtector
    {
        public bool Available { get; init; } = true;

        public bool Readable { get; init; } = true;

        public override string? Unavailable => Available ? null : "Tokens stay under Master:Forges.";

        public override byte[] Protect(string token) => [.. System.Text.Encoding.UTF8.GetBytes(token).Select(b => (byte)(b ^ 0x5A))];

        public override string? Unprotect(byte[] kept) => Readable ? System.Text.Encoding.UTF8.GetString([.. kept.Select(b => (byte)(b ^ 0x5A))]) : null;
    }

    private sealed class FakeFactory : IForgeFactory
    {
        public string Type => "fake";

        public string? SignInError(string token, string? appId) => token == "wrong" ? "wrong is no key" : null;

        public ForgeConnection Connect(ForgeSettings settings) => throw new NotSupportedException();
    }
}
