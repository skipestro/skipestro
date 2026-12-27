using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using AgentSwarm.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master;

/// <summary>
/// The key callers of the API and of the MCP server have to send. The master makes it when there is none, so removing the file and
/// starting the master again gives another. Without a usable key the master does not start.
/// </summary>
public sealed partial class ApiKey(IOptions<MasterOptions> options, ILogger<ApiKey> logger) : IHostedService
{
    private const int LeastLength = 32;

    private string? _value;

    public string FilePath { get; } = Path.GetFullPath(
        options.Value.ApiKeyPath ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.Value.DatabasePath))!, "access", "api-key"));

    public string Value => _value ?? throw new InvalidOperationException("The master has not started.");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
        {
            await CreateAsync(cancellationToken);
            LogCreated(FilePath);
        }

        var value = (await File.ReadAllTextAsync(FilePath, cancellationToken)).Trim();
        _value = value.Length >= LeastLength
            ? value
            : throw new InvalidOperationException($"{FilePath} holds no key of at least {LeastLength} characters. Remove it, and the master makes another.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Lets through only what brings the key, besides the endpoints that allow everybody.</summary>
    public async Task CheckAsync(HttpContext context, RequestDelegate next)
    {
        // By the endpoint, not the path: what matches none is refused too.
        if (context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null || IsKey(context.Request.Headers.Authorization))
        {
            await next(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = ApiKeyFile.Scheme;
        await context.Response.WriteAsJsonAsync(new { error = "The master's API needs its key, sent as a bearer token." }, context.RequestAborted);
    }

    private bool IsKey(string? authorization) =>
        AuthenticationHeaderValue.TryParse(authorization, out var given)
        && string.Equals(given.Scheme, ApiKeyFile.Scheme, StringComparison.OrdinalIgnoreCase)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given.Parameter ?? ""), Encoding.UTF8.GetBytes(Value));

    private async Task CreateAsync(CancellationToken cancellationToken)
    {
        // A folder that is there has the rights somebody gave it, the installer for one, and the key takes them on.
        var folder = Path.GetDirectoryName(FilePath)!;
        if (!Directory.Exists(folder))
        {
            PrivateFolder.Create(folder);
        }

        // Half a key must not be left behind.
        var unfinished = FilePath + ".new";
        await File.WriteAllTextAsync(unfinished, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), cancellationToken);
        File.Move(unfinished, FilePath);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Made a key for the API: {Path}")]
    private partial void LogCreated(string path);
}
