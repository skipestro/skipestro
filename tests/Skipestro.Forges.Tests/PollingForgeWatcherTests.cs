using Microsoft.Extensions.Logging.Abstractions;

namespace Skipestro.Forges.Tests;

public sealed class PollingForgeWatcherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Issues_and_pull_requests_are_told_as_they_stand_in_every_round()
    {
        var forge = new StubForge();

        var seen = await ObserveAsync(forge, new WatchList(["a"], [new("a", 5)]), 4);

        Assert.Equal(["issues a", "pull a 5", "issues a", "pull a 5"], seen);
    }

    [Fact]
    public async Task What_cannot_be_read_is_left_out_and_tried_again()
    {
        var failed = false;
        var forge = new StubForge
        {
            BeforeIssues = project =>
            {
                if (project == "a" && !failed)
                {
                    failed = true;
                    throw new ForgeException("down");
                }
            },
        };

        var seen = await ObserveAsync(forge, new WatchList(["a", "b"], []), 3);

        Assert.Equal(["issues b", "issues a", "issues b"], seen);
    }

    [Fact]
    public async Task Forge_that_asks_to_be_left_alone_is_not_asked_for_anything_meanwhile()
    {
        var asked = 0;
        var forge = new StubForge
        {
            BeforeIssues = _ =>
            {
                asked++;
                throw new ForgeException("too many requests") { RetryAfter = TimeSpan.FromMinutes(10) };
            },
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(TimeSpan.FromMilliseconds(700));

        var seen = new List<ForgeObservation>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var observation in Watcher(forge).WatchAsync(new WatchList(["a", "b"], [new("a", 5)]), stop.Token))
            {
                seen.Add(observation);
            }
        });

        Assert.Empty(seen);
        Assert.Equal(1, asked);
    }

    private static PollingForgeWatcher Watcher(StubForge forge) => new(
        forge,
        forge,
        new ForgeSettings("https://forge.example", "token", TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)),
        TimeProvider.System,
        NullLogger<PollingForgeWatcher>.Instance);

    private static async Task<List<string>> ObserveAsync(StubForge forge, WatchList watched, int count)
    {
        var seen = new List<string>();
        await foreach (var observation in Watcher(forge).WatchAsync(watched, Ct))
        {
            seen.Add(observation switch
            {
                OpenIssues issues => $"issues {issues.Project}",
                ObservedPullRequest pull => $"pull {pull.Project} {pull.Number}",
                _ => "?",
            });
            if (seen.Count == count)
            {
                break;
            }
        }

        return seen;
    }

    private sealed record WatchList(IReadOnlyList<string> Projects, IReadOnlyList<WatchedPullRequest> PullRequests) : IForgeWatchList
    {
        public Task<IReadOnlyList<string>> GetIssueProjectsAsync(CancellationToken cancellationToken) => Task.FromResult(Projects);

        public Task<IReadOnlyList<WatchedPullRequest>> GetPullRequestsAsync(CancellationToken cancellationToken) => Task.FromResult(PullRequests);
    }

    /// <summary>Answers what the watcher asks; it must ask for nothing else.</summary>
    private sealed class StubForge : IIssueTracker, IForge
    {
        public Action<string> BeforeIssues { get; init; } = _ => { };

        public Task<IReadOnlyList<SourceIssue>> FetchOpenAsync(string project, CancellationToken cancellationToken)
        {
            BeforeIssues(project);
            return Task.FromResult<IReadOnlyList<SourceIssue>>([]);
        }

        public Task<PullRequestStatus> GetPullRequestAsync(string project, long number, CancellationToken cancellationToken) =>
            Task.FromResult(new PullRequestStatus(PullRequestState.Open, []));

        public IssueAddress? FindAddress(string url) => throw new NotSupportedException();

        public Task<SourceIssue?> GetIssueAsync(string project, long issue, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CloseIssueAsync(string project, long issue, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PullRequest> FindOrCreatePullRequestAsync(string project, string head, string baseBranch, string title, string body, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<PullRequestComment>> GetCommentsAsync(string project, long number, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string?> MergePullRequestAsync(string project, long number, string headCommit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ClosePullRequestAsync(string project, long number, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CommentPullRequestAsync(string project, long number, string body, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<GitRemote> GetGitRemoteAsync(string project, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ForgeProject>> GetProjectsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
