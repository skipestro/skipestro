using System.Net;
using System.Net.Http.Headers;
using Skipestro.Forges.Forgejo;

namespace Skipestro.Forges.Tests;

/// <summary>Whatever goes wrong with Forgejo's API reaches the caller as a <see cref="ForgeException"/>.</summary>
public sealed class ForgejoFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Forge_that_does_not_answer_in_time_fails_as_a_forge()
    {
        // HttpClient reports its own timeout as a cancellation nobody asked for.
        using var adapter = Adapter(_ => throw new TaskCanceledException("timeout", new TimeoutException()));

        var failure = await Assert.ThrowsAsync<ForgeException>(() => adapter.GetProjectsAsync(Ct));

        Assert.Contains("did not answer", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Forge_that_cannot_be_reached_fails_as_a_forge()
    {
        using var adapter = Adapter(_ => throw new HttpRequestException("no connection"));

        var failure = await Assert.ThrowsAsync<ForgeException>(() => adapter.FetchOpenAsync("team/app", Ct));

        Assert.Contains("no connection", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refusal_carries_the_answer_and_how_long_to_wait()
    {
        using var adapter = Adapter(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("slow down") };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return response;
        });

        var failure = await Assert.ThrowsAsync<ForgeException>(() => adapter.CommentPullRequestAsync("team/app", 1, "Hi", Ct));

        Assert.Contains("429", failure.Message, StringComparison.Ordinal);
        Assert.Contains("slow down", failure.Message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(30), failure.RetryAfter);
    }

    [Fact]
    public async Task Answer_that_is_no_json_fails_as_a_forge()
    {
        using var adapter = Adapter(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Back soon</html>") });

        await Assert.ThrowsAsync<ForgeException>(() => adapter.GetProjectsAsync(Ct));
    }

    [Fact]
    public async Task Cancelled_call_stays_a_cancellation()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await cancelled.CancelAsync();
        using var adapter = Adapter(_ => throw new HttpRequestException("not asked"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.GetProjectsAsync(cancelled.Token));
    }

    private static ForgejoAdapter Adapter(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        new(new Uri("https://forge.example/"), "token", new Answers(answer));

    private sealed class Answers(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = answer(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
