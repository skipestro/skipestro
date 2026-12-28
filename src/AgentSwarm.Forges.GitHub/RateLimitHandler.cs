using System.Globalization;
using System.Net;

namespace AgentSwarm.Forges.GitHub;

/// <summary>
/// Asks GitHub nothing more once it says that too much was asked, until the time it names: whoever goes on is locked out for
/// longer. The limit is the user's, so it holds for every repository.
/// </summary>
internal sealed class RateLimitHandler(HttpMessageHandler inner, TimeProvider timeProvider) : DelegatingHandler(inner)
{
    // What GitHub asks for where it names no time itself.
    private static readonly TimeSpan UnnamedPause = TimeSpan.FromMinutes(1);

    private long _closedUntil;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var left = new DateTimeOffset(Interlocked.Read(ref _closedUntil), TimeSpan.Zero) - timeProvider.GetUtcNow();
        if (left > TimeSpan.Zero)
        {
            throw Exceeded(left);
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (await PauseAsync(response, cancellationToken) is not { } pause)
        {
            return response;
        }

        response.Dispose();
        Interlocked.Exchange(ref _closedUntil, (timeProvider.GetUtcNow() + pause).UtcTicks);
        throw Exceeded(pause);
    }

    /// <summary>How long to ask nothing, or null if the answer is not about a limit. A refusal for want of rights is a 403 too.</summary>
    private async Task<TimeSpan?> PauseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
        {
            return null;
        }

        if (response.Headers.RetryAfter?.Delta is { } asked)
        {
            return asked;
        }

        if (Header(response, "x-ratelimit-remaining") == 0 && Header(response, "x-ratelimit-reset") is { } reset)
        {
            // A clock that runs ahead of GitHub's must not make it no pause at all.
            var untilReset = DateTimeOffset.FromUnixTimeSeconds(reset) - timeProvider.GetUtcNow();
            return untilReset > UnnamedPause ? untilReset : UnnamedPause;
        }

        await response.Content.LoadIntoBufferAsync(cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        return response.StatusCode == HttpStatusCode.TooManyRequests || text.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ? UnnamedPause : null;
    }

    private static long? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) && long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static ForgeException Exceeded(TimeSpan left) =>
        new($"GitHub answers no more requests of this user for {Math.Ceiling(left.TotalMinutes):0} min, as too many were made.") { RetryAfter = left };
}
