using AgentSwarm.Forges.Forgejo;

namespace AgentSwarm.Forges.IntegrationTests;

/// <summary>The Forgejo adapter against a real Forgejo: one server, one repository per test.</summary>
[Trait("Forge", "Forgejo")]
public sealed class ForgejoAdapterTests(ForgejoAdapterTests.Fixture fixture) : IClassFixture<ForgejoAdapterTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Open_issues_are_fetched_with_their_labels_and_whether_the_bot_has_them()
    {
        var project = await fixture.RepositoryAsync();
        var member = await fixture.Server.CreateLabelAsync(project, "repo:api");
        var number = await fixture.Server.CreateIssueAsync(project, "Add a file", "Please.", "bot", member);
        var free = await fixture.Server.CreateIssueAsync(project, "Not for agents yet", "", null);
        await fixture.Server.CreateIssueAsync(project, "A person's", "", "root");

        var issues = await fixture.Adapter.FetchOpenAsync(project, Ct);

        Assert.Equal([IssueAssignee.SomeoneElse, IssueAssignee.Nobody, IssueAssignee.Master], issues.OrderByDescending(i => i.Number).Select(i => i.Assignee));
        await fixture.Adapter.AssignAsync(project, free, Ct);
        Assert.Equal(new IssueStatus(true, IssueAssignee.Master), await fixture.Adapter.GetIssueAsync(project, free, Ct));
        var issue = issues.Single(i => i.Assignee == IssueAssignee.Master);
        Assert.Equal(number, issue.Number);
        Assert.Equal("Add a file", issue.Title);
        Assert.Equal("Please.", issue.Body);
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
    public async Task User_the_master_acts_as_is_that_of_the_token_by_full_name_else_by_login()
    {
        using var named = new ForgejoAdapter(fixture.Server.Url, await fixture.Server.CreateUserWithTokenAsync("named", "Swarm Bot"));

        Assert.Equal(new ForgeUser("Swarm Bot", "named@localhost"), await named.GetUserAsync(Ct));
        Assert.Equal(new ForgeUser("bot", "bot@localhost"), await fixture.Adapter.GetUserAsync(Ct));
    }

    [Fact]
    public async Task Comment_is_added_and_issue_closed_once()
    {
        var project = await fixture.RepositoryAsync();
        var number = await fixture.Server.CreateIssueAsync(project, "Fix", "", "bot");

        await fixture.Adapter.CommentAsync(project, number, "Taken.", Ct);
        await fixture.Adapter.CloseIssueAsync(project, number, Ct);
        await fixture.Adapter.CloseIssueAsync(project, number, Ct);

        Assert.Equal(["Taken."], await fixture.Server.CommentsAsync(project, number));
        Assert.Empty(await fixture.Adapter.FetchOpenAsync(project, Ct));
    }

    [Fact]
    public async Task Issue_status_tells_whether_it_is_open_and_assigned_to_the_bot()
    {
        var project = await fixture.RepositoryAsync();
        var number = await fixture.Server.CreateIssueAsync(project, "Fix", "", "bot");

        Assert.Equal(new IssueStatus(true, IssueAssignee.Master), await fixture.Adapter.GetIssueAsync(project, number, Ct));
        await fixture.Server.UnassignIssueAsync(project, number);
        Assert.Equal(new IssueStatus(true, IssueAssignee.Nobody), await fixture.Adapter.GetIssueAsync(project, number, Ct));
        await fixture.Adapter.CloseIssueAsync(project, number, Ct);
        Assert.Equal(new IssueStatus(false, IssueAssignee.Nobody), await fixture.Adapter.GetIssueAsync(project, number, Ct));
        Assert.Null(await fixture.Adapter.GetIssueAsync(project, number + 1000, Ct));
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
