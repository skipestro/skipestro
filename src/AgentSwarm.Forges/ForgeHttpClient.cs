using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSwarm.Forges;

/// <summary>
/// Talks JSON to a forge's API for its adapter, with names in snake case, and turns every failure into a
/// <see cref="ForgeException"/>. Paths are relative to the address of <paramref name="http"/>, which is disposed of with this.
/// </summary>
/// <param name="forge">The kind of forge, as people call it.</param>
/// <param name="http">Knows the address and sends the token along.</param>
public sealed class ForgeHttpClient(string forge, HttpClient http) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public void Dispose() => http.Dispose();

    public Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) => SendAsync<T>(HttpMethod.Get, path, null, cancellationToken);

    /// <summary>Every item of a list that comes in pages; <paramref name="page"/> makes the path of one, counted from 1.</summary>
    public async Task<List<T>> GetAllAsync<T>(Func<int, string> page, int pageSize, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        var all = new List<T>();
        for (var number = 1; ; number++)
        {
            var batch = await GetAsync<List<T>>(page(number), cancellationToken);
            all.AddRange(batch);
            if (batch.Count < pageSize)
            {
                return all;
            }
        }
    }

    public async Task SendAsync(HttpMethod method, string path, object body, CancellationToken cancellationToken)
    {
        using var response = await RequestAsync(method, path, body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var response = await RequestAsync(method, path, body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    /// <summary>Sends a request and returns whatever the forge answers; only no answer at all is a failure here.</summary>
    public async Task<HttpResponseMessage> RequestAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.RelativeOrAbsolute));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            return await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new ForgeException($"{forge} could not be reached for {method} {path}: {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // How HttpClient reports its own timeout.
            throw new ForgeException($"{forge} did not answer {method} {path} in time.", ex);
        }
    }

    public async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw new JsonException("The answer is null.");
        }
        catch (JsonException ex)
        {
            // A proxy in front of the forge may answer with a page of its own.
            throw new ForgeException($"{forge}'s answer to {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri} cannot be read: {ex.Message}", ex);
        }
    }

    public async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new ForgeException($"{forge} answered {(int)response.StatusCode} to {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri}: {text}")
            {
                RetryAfter = response.Headers.RetryAfter?.Delta,
                Refused = response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity,
            };
        }
    }
}
