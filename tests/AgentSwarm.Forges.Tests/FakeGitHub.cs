using System.Net;
using System.Text;

namespace AgentSwarm.Forges.Tests;

/// <summary>Answers by method and path, each time with the next of the answers given, and with the last from then on.</summary>
internal sealed class FakeGitHub : HttpMessageHandler
{
    private readonly Dictionary<string, Queue<Func<HttpResponseMessage>>> _answers = [];

    public List<(string Method, string Url, string Body, string? Authorization, string UserAgent)> Requests { get; } = [];

    public void On(string request, params string[] bodies) =>
        _answers[request] = new(bodies.Select(b => (Func<HttpResponseMessage>)(() => Answer(b, HttpStatusCode.OK))));

    public void On(string request, string body, HttpStatusCode status, Action<HttpResponseMessage>? change = null)
    {
        HttpResponseMessage Next()
        {
            var response = Answer(body, status);
            change?.Invoke(response);
            return response;
        }

        _answers[request] = new([Next]);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, body, request.Headers.Authorization?.ToString(), request.Headers.UserAgent.ToString()));
        var key = $"{request.Method} {request.RequestUri.PathAndQuery}";
        var answers = _answers.GetValueOrDefault(key) ?? throw new InvalidOperationException($"Not expected: {key}");
        var response = (answers.Count > 1 ? answers.Dequeue() : answers.Peek())();
        response.RequestMessage = request;
        return response;
    }

    private static HttpResponseMessage Answer(string body, HttpStatusCode status) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
