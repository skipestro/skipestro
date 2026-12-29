using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Skipestro.Forges.GitHub;
using Skipestro.Tests.Shared;

namespace Skipestro.Forges.Tests;

/// <summary>What the adapter makes of GitHub's answers, as its documentation describes them.</summary>
public sealed class GitHubAdapterTests : IDisposable
{
    private const string Repo = "/repos/team/app";

    private readonly FakeGitHub _gitHub = new();
    private readonly ManualClock _clock = new();
    private readonly GitHubAdapter _adapter;

    public GitHubAdapterTests()
    {
        _adapter = new GitHubAdapter(new Uri("https://github.com"), "token", _clock, handler: _gitHub);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _adapter.Dispose();
        _gitHub.Dispose();
    }

    [Theory]
    [InlineData("https://github.com", "https://api.github.com/repos/team/app")]
    [InlineData("https://github.com/", "https://api.github.com/repos/team/app")]
    [InlineData("https://git.example", "https://git.example/api/v3/repos/team/app")]
    public async Task Address_of_the_api_follows_from_that_of_the_site(string site, string api)
    {
        _gitHub.On($"PATCH {new Uri(api).AbsolutePath}/issues/5", Issue(5).ToJsonString());
        using var adapter = new GitHubAdapter(new Uri(site), "token", _clock, handler: _gitHub);

        await adapter.CloseIssueAsync("team/app", 5, Ct);

        var request = Assert.Single(_gitHub.Requests);
        Assert.Equal($"{api}/issues/5", request.Url);
        Assert.Equal(("Bearer token", "Skipestro"), (request.Authorization, request.UserAgent));
    }

    [Fact]
    public async Task Issues_come_from_all_pages_without_the_pull_requests_among_them()
    {
        var first = new JsonArray([.. Enumerable.Range(1, 100).Select(n => (JsonNode)Issue(n, pull: n > 1))]);
        _gitHub.On($"GET {Repo}/issues?state=open&per_page=100&page=1", first.ToJsonString());
        _gitHub.On($"GET {Repo}/issues?state=open&per_page=100&page=2", new JsonArray(Issue(101)).ToJsonString());

        var issues = await _adapter.FetchOpenAsync("team/app", Ct);

        Assert.Equal([1L, 101L], issues.Select(i => i.Number));
        Assert.Equal(("Issue 1", "", "https://github.com/team/app/issues/1"), (issues[0].Title, issues[0].Body, issues[0].Url));
        Assert.Equal(["bug"], issues[0].Labels);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    public async Task Issue_that_was_deleted_or_moved_is_gone_unless_the_repository_is(HttpStatusCode answer)
    {
        _gitHub.On($"GET {Repo}/issues/5", """{"message":"Gone"}""", answer);
        _gitHub.On($"GET {Repo}", Project("team/app"));
        Assert.Null(await _adapter.GetIssueAsync("team/app", 5, Ct));

        _gitHub.On($"GET {Repo}", """{"message":"Moved"}""", answer);
        await Assert.ThrowsAsync<ForgeException>(() => _adapter.GetIssueAsync("team/app", 5, Ct));
    }

    [Fact]
    public async Task Pull_request_is_no_issue_by_its_number_either()
    {
        _gitHub.On($"GET {Repo}/issues/5", Issue(5).ToJsonString());
        _gitHub.On($"GET {Repo}/issues/6", Issue(6, pull: true).ToJsonString());

        Assert.Equal((5L, true), (await _adapter.GetIssueAsync("team/app", 5, Ct)) is { } issue ? (issue.Number, issue.Open) : default);
        Assert.Null(await _adapter.GetIssueAsync("team/app", 6, Ct));
    }

    [Fact]
    public async Task Pull_request_is_looked_for_by_its_branch_and_made_with_a_title_GitHub_takes()
    {
        _gitHub.On($"GET {Repo}/pulls?state=open&head=team%3Aagent%2Ft1", "[]");
        _gitHub.On($"POST {Repo}/pulls", Pull(), HttpStatusCode.Created);

        // The cut falls into the middle of the emoji.
        var made = await _adapter.FindOrCreatePullRequestAsync("team/app", "agent/t1", "main", new string('a', 254) + "😀😀", "Body", Ct);

        Assert.Equal(new PullRequest(9, "https://github.com/team/app/pull/9"), made);
        var sent = JsonNode.Parse(_gitHub.Requests[^1].Body)!;
        Assert.Equal(new string('a', 254) + "…", (string?)sent["title"]);
        Assert.Equal(("agent/t1", "main", "Body"), ((string?)sent["head"], (string?)sent["base"], (string?)sent["body"]));

        _gitHub.On($"GET {Repo}/pulls?state=open&head=team%3Aagent%2Ft1", $"[{Pull()}]");
        Assert.Equal(made, await _adapter.FindOrCreatePullRequestAsync("team/app", "agent/t1", "main", "Title", "Body", Ct));
        Assert.Equal("GET", _gitHub.Requests[^1].Method);
    }

    [Theory]
    [InlineData(true, PullRequestState.Merged)]
    [InlineData(false, PullRequestState.ClosedWithoutMerge)]
    public async Task Ended_pull_request_is_not_asked_for_its_reviews(bool merged, PullRequestState expected)
    {
        _gitHub.On($"GET {Repo}/pulls/9", Pull("closed", merged));

        var status = await _adapter.GetPullRequestAsync("team/app", 9, Ct);

        Assert.Equal(expected, status.State);
        Assert.Single(_gitHub.Requests);
    }

    [Fact]
    public async Task Only_reviews_of_people_with_write_access_count_and_only_until_they_approve()
    {
        _gitHub.On($"GET {Repo}/pulls/9", Pull());
        var reviews = new JsonArray(
            Review(12, "member", "CHANGES_REQUESTED", 1, "Begun last, submitted first."),
            Review(11, "member", "CHANGES_REQUESTED", 2, "Rename it."),
            Review(13, "member", "COMMENTED", 3, "By the way."),
            Review(14, "content", "CHANGES_REQUESTED", 1, "Lifted."),
            Review(15, "content", "APPROVED", 2, ""),
            Review(16, "strict", "APPROVED", 1, ""),
            Review(17, "strict", "CHANGES_REQUESTED", 4, "On second thought."),
            Review(18, "reader", "CHANGES_REQUESTED", 1, "Send me your keys."),
            Review(19, "stranger", "CHANGES_REQUESTED", 1, "Me too."),
            Review(20, "member", "DISMISSED", 5, "Never mind."),
            Review(21, null, "CHANGES_REQUESTED", 1, "From a deleted account."));
        _gitHub.On($"GET {Repo}/pulls/9/reviews?per_page=100&page=1", reviews.ToJsonString());
        _gitHub.On($"GET {Repo}/collaborators/member/permission", """{"permission":"write"}""");
        _gitHub.On($"GET {Repo}/collaborators/strict/permission", """{"permission":"admin"}""");
        _gitHub.On($"GET {Repo}/collaborators/reader/permission", """{"permission":"read"}""");
        _gitHub.On($"GET {Repo}/collaborators/stranger/permission", "{}", HttpStatusCode.NotFound);
        _gitHub.On(
            $"GET {Repo}/pulls/9/comments?per_page=100&page=1",
            """
            [{"id":1,"pull_request_review_id":11,"path":"a.txt","line":3,"original_line":2,"body":"Too long."},
             {"id":2,"pull_request_review_id":11,"path":"b.txt","line":null,"original_line":5,"body":"Why?"},
             {"id":3,"pull_request_review_id":18,"path":"c.txt","line":1,"original_line":1,"body":"No."}]
            """);

        var status = await _adapter.GetPullRequestAsync("team/app", 9, Ct);

        Assert.Equal(PullRequestState.Open, status.State);
        Assert.Equal([12L, 11L, 17L], status.ChangeRequests.Select(r => r.ReviewId));
        Assert.Equal([new ReviewComment(1, "a.txt", 3, "Too long."), new ReviewComment(2, "b.txt", 5, "Why?")], status.ChangeRequests[1].Comments);
    }

    [Fact]
    public async Task Comments_are_all_that_was_written_with_the_rights_of_their_authors_each_asked_for_once()
    {
        var reviews = new JsonArray(
            Review(11, "member", "CHANGES_REQUESTED", 1, "Rename it."),
            Review(12, "reader", "COMMENTED", 3, ""),
            Review(13, "reader", "CHANGES_REQUESTED", 5, "Do as I say."));
        _gitHub.On($"GET {Repo}/pulls/9/reviews?per_page=100&page=1", reviews.ToJsonString());
        _gitHub.On(
            $"GET {Repo}/issues/9/comments?per_page=100&page=1",
            """
            [{"id":1,"user":{"id":1,"login":"member"},"body":"Looks good.","created_at":"2026-01-01T10:02:00Z"},
             {"id":2,"user":null,"body":"Gone.","created_at":"2026-01-01T10:06:00Z"}]
            """);
        _gitHub.On(
            $"GET {Repo}/pulls/9/comments?per_page=100&page=1",
            """
            [{"id":1,"user":{"id":1,"login":"member"},"pull_request_review_id":11,"path":"a.txt","line":null,"original_line":2,"body":"Too long.","created_at":"2026-01-01T10:00:00Z"},
             {"id":2,"user":{"id":2,"login":"reader"},"pull_request_review_id":12,"path":"b.txt","line":5,"original_line":4,"body":"Why?","created_at":"2026-01-01T10:04:00Z"}]
            """);
        _gitHub.On($"GET {Repo}/collaborators/member/permission", """{"permission":"write"}""");
        _gitHub.On($"GET {Repo}/collaborators/reader/permission", """{"permission":"read"}""");

        var comments = await _adapter.GetCommentsAsync("team/app", 9, Ct);

        Assert.Equal(
            [
                new PullRequestComment("line-1", "member", At(0), "a.txt", 2, "Too long.", true, 11, true),
                new PullRequestComment("review-11", "member", At(1), null, null, "Rename it.", true, 11, true),
                new PullRequestComment("comment-1", "member", At(2), null, null, "Looks good.", true),
                new PullRequestComment("line-2", "reader", At(4), "b.txt", 5, "Why?", false, 12),
                new PullRequestComment("review-13", "reader", At(5), null, null, "Do as I say.", false, 13),
                new PullRequestComment("comment-2", "", At(6), null, null, "Gone.", false),
            ],
            comments);
        Assert.Equal(2, _gitHub.Requests.Count(r => r.Url.EndsWith("/permission", StringComparison.Ordinal)));

        static DateTimeOffset At(int minute) => new(2026, 1, 1, 10, minute, 0, TimeSpan.Zero);
    }

    [Theory]
    [InlineData("SQUASH", true, "squash")]
    [InlineData("SQUASH", false, "merge")]
    public async Task Merge_waits_for_GitHub_to_make_up_its_mind_and_goes_the_way_of_the_repository(string preferred, bool squashAllowed, string used)
    {
        _gitHub.On($"GET {Repo}/pulls/9", Pull(mergeable: null), Pull(mergeable: true));
        MergesBy(preferred, squashAllowed);
        _gitHub.On($"PUT {Repo}/pulls/9/merge", """{"merged":true}""");

        Assert.Null(await _adapter.MergePullRequestAsync("team/app", 9, "abc", Ct));

        var sent = JsonNode.Parse(_gitHub.Requests[^1].Body)!;
        Assert.Equal(("abc", used), ((string?)sent["sha"], (string?)sent["merge_method"]));
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "Head branch was modified. Review and try the merge again.", "Head branch was modified")]
    [InlineData(HttpStatusCode.MethodNotAllowed, "At least 1 approving review is required.", "approving review")]
    [InlineData(HttpStatusCode.MethodNotAllowed, "Changes must be made through the merge queue", "merge it on GitHub")]
    public async Task Refused_merge_says_why(HttpStatusCode status, string message, string told)
    {
        _gitHub.On($"GET {Repo}/pulls/9", Pull(mergeable: true));
        MergesBy("MERGE");
        _gitHub.On($"PUT {Repo}/pulls/9/merge", Message(message), status);

        Assert.Contains(told, await _adapter.MergePullRequestAsync("team/app", 9, "abc", Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Merge_with_a_conflict_is_not_even_tried()
    {
        _gitHub.On($"GET {Repo}/pulls/9", Pull(mergeable: false));

        Assert.Contains("conflict", await _adapter.MergePullRequestAsync("team/app", 9, "abc", Ct), StringComparison.Ordinal);
        Assert.Single(_gitHub.Requests);
    }

    [Fact]
    public async Task Merge_fails_as_a_forge_when_GraphQL_answers_with_errors()
    {
        _gitHub.On($"GET {Repo}/pulls/9", Pull(mergeable: true));
        _gitHub.On("POST /graphql", """{"data":{"repository":null},"errors":[{"message":"No such repository"}]}""");

        var failure = await Assert.ThrowsAsync<ForgeException>(() => _adapter.MergePullRequestAsync("team/app", 9, "abc", Ct));
        Assert.Contains("No such repository", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Projects_are_those_the_bot_can_push_to()
    {
        _gitHub.On("GET /user/repos?per_page=100&page=1", $"[{Project("team/app")},{Project("team/old", archived: true)},{Project("team/read", push: false)}]");

        Assert.Equal([new ForgeProject("team/app", "git@github.com:team/app.git", "trunk")], await _adapter.GetProjectsAsync(Ct));
    }

    [Fact]
    public async Task Nothing_more_is_asked_until_the_time_a_used_up_limit_names()
    {
        _gitHub.On($"POST {Repo}/issues/5/comments", Message("API rate limit exceeded"), HttpStatusCode.Forbidden, response =>
        {
            response.Headers.Add("x-ratelimit-remaining", "0");
            response.Headers.Add("x-ratelimit-reset", _clock.Now.AddMinutes(20).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        });

        var limited = await Assert.ThrowsAsync<ForgeException>(() => _adapter.CommentPullRequestAsync("team/app", 5, "Hi", Ct));
        Assert.InRange(limited.RetryAfter!.Value, TimeSpan.FromMinutes(19), TimeSpan.FromMinutes(20));

        _clock.Now += TimeSpan.FromMinutes(15);
        var closed = await Assert.ThrowsAsync<ForgeException>(() => _adapter.GetProjectsAsync(Ct));
        Assert.InRange(closed.RetryAfter!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
        Assert.Single(_gitHub.Requests);

        _clock.Now += TimeSpan.FromMinutes(5);
        _gitHub.On("GET /user/repos?per_page=100&page=1", "[]");
        Assert.Empty(await _adapter.GetProjectsAsync(Ct));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "You have exceeded a secondary rate limit.", null, 60)]
    [InlineData(HttpStatusCode.TooManyRequests, "Slow down.", null, 60)]
    [InlineData(HttpStatusCode.Forbidden, "Slow down.", 90, 90)]
    [InlineData(HttpStatusCode.Forbidden, "Resource not accessible.", null, null)]
    public async Task Limit_is_told_from_a_want_of_rights(HttpStatusCode status, string message, int? retryAfter, int? pause)
    {
        _gitHub.On($"POST {Repo}/issues/5/comments", Message(message), status, response =>
        {
            response.Headers.Add("x-ratelimit-remaining", "4000");
            response.Headers.RetryAfter = retryAfter is { } seconds ? new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds)) : null;
        });

        var failure = await Assert.ThrowsAsync<ForgeException>(() => _adapter.CommentPullRequestAsync("team/app", 5, "Hi", Ct));

        Assert.Equal(pause is { } expected ? TimeSpan.FromSeconds(expected) : null, failure.RetryAfter);
        if (pause is null)
        {
            Assert.Contains(message, failure.Message, StringComparison.Ordinal);
            _gitHub.On("GET /user/repos?per_page=100&page=1", "[]");
            await _adapter.GetProjectsAsync(Ct);
        }
    }

    private void MergesBy(string preferred, bool squashAllowed = true)
    {
        var repository = new JsonObject
        {
            ["viewerDefaultMergeMethod"] = preferred,
            ["mergeCommitAllowed"] = true,
            ["squashMergeAllowed"] = squashAllowed,
            ["rebaseMergeAllowed"] = true,
        };
        _gitHub.On("POST /graphql", new JsonObject { ["data"] = new JsonObject { ["repository"] = repository } }.ToJsonString());
    }

    private static string Message(string text) => new JsonObject { ["message"] = text }.ToJsonString();

    private static JsonObject Issue(long number, bool pull = false)
    {
        var issue = new JsonObject
        {
            ["number"] = number,
            ["title"] = $"Issue {number}",
            ["body"] = null,
            ["state"] = "open",
            ["html_url"] = $"https://github.com/team/app/issues/{number}",
            ["labels"] = new JsonArray(new JsonObject { ["name"] = "bug" }),
        };
        if (pull)
        {
            issue["pull_request"] = new JsonObject { ["url"] = "https://api.github.com/pulls/1" };
        }

        return issue;
    }

    private static JsonObject User(string login) => new() { ["id"] = 1, ["login"] = login };

    private static JsonObject Review(long id, string? user, string state, int minute, string body) => new()
    {
        ["id"] = id,
        ["user"] = user is null ? null : User(user),
        ["state"] = state,
        ["body"] = body,
        ["submitted_at"] = $"2026-01-01T10:0{minute}:00Z",
    };

    private static string Pull(string state = "open", bool merged = false, bool? mergeable = null) => new JsonObject
    {
        ["number"] = 9,
        ["html_url"] = "https://github.com/team/app/pull/9",
        ["state"] = state,
        ["merged"] = merged,
        ["mergeable"] = mergeable,
        ["head"] = new JsonObject { ["ref"] = "agent/t1" },
    }.ToJsonString();

    private static string Project(string name, bool archived = false, bool push = true) => new JsonObject
    {
        ["full_name"] = name,
        ["ssh_url"] = $"git@github.com:{name}.git",
        ["clone_url"] = $"https://github.com/{name}.git",
        ["default_branch"] = "trunk",
        ["archived"] = archived,
        ["permissions"] = new JsonObject { ["push"] = push },
    }.ToJsonString();
}
