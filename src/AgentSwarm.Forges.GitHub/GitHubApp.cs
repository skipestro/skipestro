using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentSwarm.Forges.GitHub;

/// <summary>
/// Signs in as a GitHub App: with its key it asks for the token of its installation, which GitHub lets live for an hour. The token
/// is kept in memory only.
/// </summary>
internal sealed class GitHubApp : IDisposable
{
    // What the adapter does takes these, each to write.
    private static readonly string[] Needed = ["contents", "issues", "pull_requests"];

    // Before a token ends, so that no request is on its way with one that does.
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);

    private readonly ForgeHttpClient _api;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private InstallationToken? _token;

    /// <param name="id">The app's id, or its client id.</param>
    /// <param name="privateKey">The app's private key, in PEM.</param>
    /// <param name="http">Makes a client of GitHub's API that sends through what it is given.</param>
    /// <param name="inner">Sends to GitHub without signing in.</param>
    /// <param name="timeProvider">Tells when the token ends.</param>
    public GitHubApp(string id, string privateKey, Func<HttpMessageHandler, HttpClient> http, HttpMessageHandler inner, TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
        _api = new ForgeHttpClient("GitHub", http(new KeyHandler(id, privateKey, timeProvider, inner)));
    }

    public void Dispose()
    {
        _api.Dispose();
        _gate.Dispose();
    }

    /// <summary>The private key of an app from its PEM.</summary>
    /// <exception cref="ForgeException">It is none.</exception>
    public static RSA ReadKey(string pem)
    {
        var key = RSA.Create();
        try
        {
            key.ImportFromPem(pem);

            // The public half is a PEM as well.
            _ = key.ExportParameters(includePrivateParameters: true);
            return key;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw new ForgeException("The private key of the GitHub App cannot be read; it is the .pem file GitHub makes on the app's page.", ex);
        }
    }

    /// <summary>A token that is good for some minutes yet, other than <paramref name="refused"/>.</summary>
    public async Task<string> TokenAsync(string? refused, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_token is null || _token.Token == refused || _token.ExpiresAt - Margin <= _timeProvider.GetUtcNow())
            {
                _token = await NewTokenAsync(cancellationToken);
            }

            return _token.Token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Fails unless the installation gives the app the rights the adapter needs.</summary>
    public async Task EnsureRightsAsync(CancellationToken cancellationToken)
    {
        await TokenAsync(null, cancellationToken);
        var missing = Needed.Where(n => _token!.Permissions?.GetValueOrDefault(n) != "write").ToList();
        if (missing.Count > 0)
        {
            throw new ForgeException($"The GitHub App lacks the right to write: {string.Join(", ", missing)}. Give it on the app's page and accept it where the app is installed.");
        }
    }

    /// <summary>
    /// A new token that reads and pushes one repository and does nothing else. It is good for an hour: GitHub goes on taking a token for a
    /// while after it was withdrawn, so its end is all that can be relied on.
    /// </summary>
    public async Task<string> RepositoryTokenAsync(string project, CancellationToken cancellationToken)
    {
        var installation = await InstallationAsync(cancellationToken);
        var (owner, name) = project.Split('/') is [var first, var second] ? (first, second) : ("", project);
        if (!string.Equals(owner, installation.Account.Login, StringComparison.OrdinalIgnoreCase))
        {
            throw new ForgeException($"The GitHub App is installed for {installation.Account.Login}, which {project} is not of.") { Refused = true };
        }

        if (installation.Permissions?.GetValueOrDefault("contents") != "write")
        {
            throw new ForgeException($"The GitHub App lacks the right to write contents, so nothing can be pushed to {project}.") { Refused = true };
        }

        // GitHub takes a push that changes a workflow only with that right, and refuses a token that asks for one the app lacks.
        var permissions = new Dictionary<string, string> { ["contents"] = "write" };
        if (installation.Permissions.GetValueOrDefault("workflows") == "write")
        {
            permissions["workflows"] = "write";
        }

        return (await _api.SendAsync<InstallationToken>(
            HttpMethod.Post, $"app/installations/{installation.Id}/access_tokens", new { repositories = new[] { name }, permissions }, cancellationToken)).Token;
    }

    private async Task<InstallationToken> NewTokenAsync(CancellationToken cancellationToken) =>
        await _api.SendAsync<InstallationToken>(
            HttpMethod.Post, $"app/installations/{(await InstallationAsync(cancellationToken)).Id}/access_tokens", null, cancellationToken);

    private async Task<Installation> InstallationAsync(CancellationToken cancellationToken)
    {
        var installations = await _api.GetAsync<List<Installation>>("app/installations?per_page=100", cancellationToken);
        return installations switch
        {
            [] => throw new ForgeException("The GitHub App is installed nowhere; install it for the repositories it is to work on.") { Refused = true },
            [{ SuspendedAt: not null } suspended] => throw new ForgeException($"The installation of the GitHub App for {suspended.Account.Login} is suspended.") { Refused = true },
            [var one] => one,
            _ => throw new ForgeException(
                $"The GitHub App is installed for several accounts, of which AgentSwarm can use one only: {string.Join(", ", installations.Select(i => i.Account.Login))}.") { Refused = true },
        };
    }

    private sealed record AccountDto(string Login);

    private sealed record Installation(long Id, AccountDto Account, DateTimeOffset? SuspendedAt, Dictionary<string, string>? Permissions);

    private sealed record InstallationToken(string Token, DateTimeOffset ExpiresAt, Dictionary<string, string>? Permissions);

    /// <summary>Signs in as the app itself, which may do no more than ask for tokens.</summary>
    private sealed class KeyHandler(string id, string privateKey, TimeProvider timeProvider, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Signed());
            return base.SendAsync(request, cancellationToken);
        }

        private string Signed()
        {
            // GitHub takes no more than ten minutes, and nothing from the future: its clock may be behind.
            var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
            using var key = ReadKey(privateKey);
            var text = $"{Encoded(new { alg = "RS256", typ = "JWT" })}.{Encoded(new { iat = now - 60, exp = now + 540, iss = id })}";
            return $"{text}.{Base64Url(key.SignData(Encoding.ASCII.GetBytes(text), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
        }

        private static string Encoded(object part) => Base64Url(JsonSerializer.SerializeToUtf8Bytes(part));

        private static string Base64Url(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);
    }
}

/// <summary>Sends every request with the token of the app's installation, and once more with a new one if GitHub no longer takes it.</summary>
internal sealed class GitHubAppHandler(GitHubApp app, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await app.TokenAsync(null, cancellationToken);
        var response = await SendAsync(token);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        return await SendAsync(await app.TokenAsync(token, cancellationToken));

        Task<HttpResponseMessage> SendAsync(string with)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", with);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
