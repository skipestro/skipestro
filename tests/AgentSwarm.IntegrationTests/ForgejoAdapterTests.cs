using AgentSwarm.Master.Forges;

namespace AgentSwarm.IntegrationTests;

/// <summary>The Forgejo adapter against a real Forgejo: one server, one repository per test.</summary>
public sealed class ForgejoAdapterTests(ForgejoAdapterTests.Fixture fixture) : IClassFixture<ForgejoAdapterTests.Fixture>
{
    private static readonly string[] AgentLabels = ["agent:ready", "agent:in-progress", "agent:review", "agent:failed"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Missing_labels_are_created_once()
    {
        var project = await fixture.RepositoryAsync();

        await fixture.Adapter.EnsureLabelsAsync(project, AgentLabels, Ct);
        await fixture.Adapter.EnsureLabelsAsync(project, AgentLabels, Ct);

        var labels = (await fixture.Server.GetAsync($"repos/{project}/labels")).AsArray().Select(l => (string)l!["name"]!).ToList();
        Assert.Equal(AgentLabels.Order(), labels.Order());
    }

    [Fact]
    public async Task Only_open_issues_with_the_ready_label_are_fetched()
    {
        var project = await fixture.RepositoryAsync();
        var ready = await fixture.Server.CreateLabelAsync(project, "agent:ready");
        var number = await fixture.Server.CreateIssueAsync(project, "Add a file", "Please.", ready);
        await fixture.Server.CreateIssueAsync(project, "Not for agents", "");

        var issues = await fixture.Adapter.FetchReadyAsync(project, "agent:ready", Ct);

        var issue = Assert.Single(issues);
        Assert.Equal(number, issue.Number);
        Assert.Equal("Add a file", issue.Title);
        Assert.Equal("Please.", issue.Body);
        Assert.EndsWith($"/{project}/issues/{number}", issue.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_label_replaces_the_other_agent_labels_and_keeps_the_rest()
    {
        var project = await fixture.RepositoryAsync();
        await fixture.Adapter.EnsureLabelsAsync(project, AgentLabels, Ct);
        var ready = await fixture.Server.CreateLabelAsync(project, "agent:ready");
        var bug = await fixture.Server.CreateLabelAsync(project, "bug");
        var number = await fixture.Server.CreateIssueAsync(project, "Fix", "", ready, bug);

        await fixture.Adapter.SetAgentLabelAsync(project, number, "agent:in-progress", AgentLabels, Ct);
        Assert.Equal(["agent:in-progress", "bug"], await LabelsAsync(project, number));

        await fixture.Adapter.SetAgentLabelAsync(project, number, null, AgentLabels, Ct);
        Assert.Equal(["bug"], await LabelsAsync(project, number));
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
    public async Task Pull_request_closed_without_merging_is_reported_as_such()
    {
        var project = await fixture.RepositoryAsync();
        await fixture.Server.CommitOnNewBranchAsync(project, "agent/t2", "file.txt", "content");
        var pull = await fixture.Adapter.FindOrCreatePullRequestAsync(project, "agent/t2", "main", "Add file", "", Ct);

        await fixture.Server.ClosePullRequestAsync(project, pull.Number);

        Assert.Equal(PullRequestState.ClosedWithoutMerge, (await fixture.Adapter.GetPullRequestAsync(project, pull.Number, Ct)).State);
    }

    private async Task<List<string>> LabelsAsync(string project, long issue) =>
        (await fixture.Server.GetAsync($"repos/{project}/issues/{issue}/labels")).AsArray().Select(l => (string)l!["name"]!).Order().ToList();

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
