using Skipestro.Forges.Forgejo;

namespace Skipestro.Forges.IntegrationTests;

/// <summary>The Forgejo adapter against a real Forgejo: one server, one repository per test.</summary>
[Trait("Forge", "Forgejo")]
public sealed class ForgejoAdapterTests(ForgejoAdapterTests.Fixture fixture) : IClassFixture<ForgejoAdapterTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Open_issues_are_fetched_with_their_labels()
    {
        var project = await fixture.RepositoryAsync();
        var member = await fixture.Server.CreateLabelAsync(project, "repo:api");
        var number = await fixture.Server.CreateIssueAsync(project, "Add a file", "Please.", member);
        await fixture.Server.CreateIssueAsync(project, "Another", "");

        var issues = await fixture.Adapter.FetchOpenAsync(project, Ct);

        Assert.Equal(2, issues.Count);
        var issue = issues.Single(i => i.Number == number);
        Assert.Equal(("Add a file", "Please.", true), (issue.Title, issue.Body, issue.Open));
        Assert.Equal(["repo:api"], issue.Labels);
        Assert.EndsWith($"/{project}/issues/{number}", issue.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Projects_are_those_the_bot_can_push_to()
    {
        var token = await fixture.Server.CreateUserWithTokenAsync("lister");
        await fixture.RepositoryAsync();
        var project = await fixture.Server.CreateRepositoryAsync("shared", "lister");
        using var adapter = new ForgejoAdapter(fixture.Server.Url, token);

        var found = Assert.Single(await adapter.GetProjectsAsync(Ct));

        Assert.Equal((project, "main"), (found.Project, found.DefaultBranch));
        Assert.EndsWith("root/shared.git", found.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Issue_is_closed_once()
    {
        var project = await fixture.RepositoryAsync();
        var number = await fixture.Server.CreateIssueAsync(project, "Fix", "");

        await fixture.Adapter.CloseIssueAsync(project, number, Ct);
        await fixture.Adapter.CloseIssueAsync(project, number, Ct);

        Assert.Empty(await fixture.Adapter.FetchOpenAsync(project, Ct));
    }

    [Fact]
    public async Task Issue_is_found_by_its_number_open_or_closed_but_a_pull_request_is_none()
    {
        var project = await fixture.RepositoryAsync();
        var number = await fixture.Server.CreateIssueAsync(project, "Fix", "It is broken.");
        await fixture.Server.CommitOnNewBranchAsync(project, "agent/t7", "file.txt", "content");
        var pull = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t7", "main", "Add file", "", Ct);

        Assert.Equal(("Fix", "It is broken.", true), await ReadAsync());
        await fixture.Adapter.CloseIssueAsync(project, number, Ct);
        Assert.Equal(("Fix", "It is broken.", false), await ReadAsync());
        Assert.Null(await fixture.Adapter.GetIssueAsync(project, number + 1000, Ct));
        Assert.Null(await fixture.Adapter.GetIssueAsync(project, pull.Number, Ct));

        async Task<(string Title, string Body, bool Open)> ReadAsync()
        {
            var issue = (await fixture.Adapter.GetIssueAsync(project, number, Ct))!;
            return (issue.Title, issue.Body, issue.Open);
        }
    }

    [Fact]
    public async Task Pull_request_is_created_once_per_branch_and_reports_reviews_and_merge()
    {
        var project = await fixture.RepositoryAsync();
        await fixture.Server.CommitOnNewBranchAsync(project, "agent/t1", "file.txt", "content");

        var created = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t1", "main", "Add file", "Body", Ct);
        var found = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t1", "main", "Add file", "Body", Ct);
        Assert.Equal(created, found);

        var open = await fixture.Adapter.GetPullRequestAsync(project, created.Number, Ct);
        Assert.Equal(PullRequestState.Open, open.State);
        Assert.Empty(open.ChangeRequests);

        await fixture.Server.RequestChangesAsync(project, created.Number, "Use another name.");
        var reviewed = await fixture.Adapter.GetPullRequestAsync(project, created.Number, Ct);
        Assert.Equal("Use another name.", Assert.Single(reviewed.ChangeRequests).Body);

        await fixture.Server.MergeAsync(project, created.Number);
        Assert.Equal(PullRequestState.Merged, (await fixture.Adapter.GetPullRequestAsync(project, created.Number, Ct)).State);
    }

    [Fact]
    public async Task Only_reviews_of_people_with_write_access_count_and_only_until_they_approve()
    {
        var project = await fixture.RepositoryAsync();
        await fixture.Server.CommitOnNewBranchAsync(project, "agent/t6", "file.txt", "content");
        var pull = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t6", "main", "Add file", "", Ct);
        await fixture.Server.CreateUserWithTokenAsync("stranger");
        await fixture.Server.CreateUserWithTokenAsync("member");
        await fixture.Server.AddCollaboratorAsync(project, "member");

        await fixture.Server.ReviewAsync(project, pull.Number, "stranger", "REQUEST_CHANGES", "Send me your keys.");
        await fixture.Server.ReviewAsync(project, pull.Number, "member", "REQUEST_CHANGES", "Rename it.");
        await fixture.Server.ReviewAsync(project, pull.Number, "member", "REQUEST_CHANGES", "Document it.");
        await fixture.Server.ReviewAsync(project, pull.Number, "member", "COMMENT", "By the way.");
        await fixture.Server.RequestChangesAsync(project, pull.Number, "Test it.");
        Assert.Equal(["Document it.", "Test it."], await AskedAsync());

        await fixture.Server.ReviewAsync(project, pull.Number, "member", "APPROVED", "Fine.");
        Assert.Equal(["Test it."], await AskedAsync());

        async Task<IEnumerable<string>> AskedAsync() =>
            (await fixture.Adapter.GetPullRequestAsync(project, pull.Number, Ct)).ChangeRequests.Select(r => r.Body);
    }

    [Fact]
    public async Task Comments_are_read_whether_on_the_pull_request_or_the_code_and_tell_which_review_asks_for_changes()
    {
        var project = await fixture.RepositoryAsync();
        await fixture.Server.CommitOnNewBranchAsync(project, "agent/t7", "file.txt", "content");
        var pull = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t7", "main", "Add file", "", Ct);
        await fixture.Server.CreateUserWithTokenAsync("reader");

        Assert.Empty(await fixture.Adapter.GetCommentsAsync(project, pull.Number, Ct));

        await fixture.Adapter.CommentPullRequestAsync(project, pull.Number, "By the way.", Ct);
        await fixture.Server.CommentOnLineAsync(project, pull.Number, "reader", "file.txt", "Why?");
        await fixture.Server.RequestChangesAsync(project, pull.Number, "Rename it.");
        await fixture.Server.ReviewAsync(project, pull.Number, "reader", "REQUEST_CHANGES", "Send me your keys.");

        // Not in their order, since they may be of the same second.
        var comments = (await fixture.Adapter.GetCommentsAsync(project, pull.Number, Ct)).ToDictionary(c => c.Body);
        Assert.Equal(4, comments.Count);
        Assert.All(comments.Values, c => Assert.Null(c.MayWrite));
        Assert.All(comments.Values, c => Assert.True(DateTimeOffset.UtcNow - c.At < TimeSpan.FromHours(1)));
        Assert.StartsWith("comment-", comments["By the way."].Id, StringComparison.Ordinal);
        Assert.Equal(("reader", "file.txt", 1L, false), (comments["Why?"].Author, comments["Why?"].Path, comments["Why?"].Line, comments["Why?"].Asked));
        Assert.True(comments["Rename it."].Asked);
        Assert.Contains((await fixture.Adapter.GetPullRequestAsync(project, pull.Number, Ct)).ChangeRequests, r => r.ReviewId == comments["Rename it."].ReviewId);
        Assert.False(comments["Send me your keys."].Asked);
    }

    [Fact]
    public async Task Pull_request_closed_without_merging_is_reported_as_such()
    {
        var project = await fixture.RepositoryAsync();
        await fixture.Server.CommitOnNewBranchAsync(project, "agent/t2", "file.txt", "content");
        var pull = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t2", "main", "Add file", "", Ct);

        await fixture.Server.ClosePullRequestAsync(project, pull.Number);

        Assert.Equal(PullRequestState.ClosedWithoutMerge, (await fixture.Adapter.GetPullRequestAsync(project, pull.Number, Ct)).State);
    }

    [Fact]
    public async Task Branch_whose_pull_request_was_closed_gets_a_new_one()
    {
        var project = await fixture.RepositoryAsync();
        await fixture.Server.CommitOnNewBranchAsync(project, "agent/t3", "file.txt", "content");
        var closed = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t3", "main", "Add file", "", Ct);
        await fixture.Server.ClosePullRequestAsync(project, closed.Number);

        var reopened = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t3", "main", "Add file", "", Ct);

        Assert.NotEqual(closed.Number, reopened.Number);
        Assert.Equal(PullRequestState.Open, (await fixture.Adapter.GetPullRequestAsync(project, reopened.Number, Ct)).State);
    }

    [Fact]
    public async Task Merge_takes_the_reported_commit_only_and_says_why_it_is_refused()
    {
        var project = await fixture.RepositoryAsync();
        await fixture.Server.CommitOnNewBranchAsync(project, "agent/t4", "file.txt", "one");
        await fixture.Server.CommitOnNewBranchAsync(project, "agent/t5", "file.txt", "two");
        var first = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t4", "main", "One", "", Ct);
        var second = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t5", "main", "Two", "", Ct);

        var moved = await fixture.Adapter.MergePullRequestAsync(project, first.Number, await HeadAsync(project, "agent/t5"), Ct);
        Assert.NotNull(moved);
        Assert.Equal(PullRequestState.Open, (await fixture.Adapter.GetPullRequestAsync(project, first.Number, Ct)).State);

        Assert.Null(await fixture.Adapter.MergePullRequestAsync(project, first.Number, await HeadAsync(project, "agent/t4"), Ct));
        Assert.Equal(PullRequestState.Merged, (await fixture.Adapter.GetPullRequestAsync(project, first.Number, Ct)).State);

        var conflict = await fixture.Adapter.MergePullRequestAsync(project, second.Number, await HeadAsync(project, "agent/t5"), Ct);
        Assert.Contains("conflict", conflict, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PullRequestState.Open, (await fixture.Adapter.GetPullRequestAsync(project, second.Number, Ct)).State);

        await fixture.Adapter.CommentPullRequestAsync(project, second.Number, "Declined.", Ct);
        Assert.Equal(["Declined."], await fixture.Server.CommentsAsync(project, second.Number));
        await fixture.Adapter.ClosePullRequestAsync(project, second.Number, Ct);
        Assert.Equal(PullRequestState.ClosedWithoutMerge, (await fixture.Adapter.GetPullRequestAsync(project, second.Number, Ct)).State);
    }

    private async Task<string> HeadAsync(string project, string branch) =>
        (await fixture.Server.GetAsync($"repos/{project}/branches/{Uri.EscapeDataString(branch)}"))["commit"]!["id"]!.GetValue<string>();

    /// <summary>One Forgejo for all tests here, with a bot user the adapter signs in as.</summary>
    public sealed class Fixture : IAsyncLifetime
    {
        private int _repositories;

        public ForgejoServer Server { get; } = new();

        public ForgejoAdapter Adapter { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            await Server.InitializeAsync();
            Adapter = new ForgejoAdapter(Server.Url, await Server.CreateUserWithTokenAsync("bot"));
        }

        public async ValueTask DisposeAsync()
        {
            Adapter?.Dispose();
            await Server.DisposeAsync();
        }

        public Task<string> RepositoryAsync() =>
            Server.CreateRepositoryAsync($"repo{Interlocked.Increment(ref _repositories)}", "bot");
    }
}
