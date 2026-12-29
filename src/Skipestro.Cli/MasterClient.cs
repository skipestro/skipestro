using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Skipestro.Cli.Catalog;
using Skipestro.Contracts;

namespace Skipestro.Cli;

/// <summary>A tunnel as the master shows it: all its ports, and those it was given besides the master's own.</summary>
internal sealed record TunnelInfo(
    string Name,
    string Target,
    IReadOnlyList<int> Ports,
    IReadOnlyList<int> FurtherPorts,
    string State,
    DateTimeOffset Since,
    string? Error,
    bool Runs = false,
    string? WorkerProblem = null);

/// <summary>A registered worker, as far as the commands show it.</summary>
internal sealed record WorkerInfo(
    string Id,
    bool Online,
    string State,
    string? Version,
    IReadOnlyList<string> Repositories,
    DateTimeOffset? LastSeenAt = null,
    IReadOnlyList<WorkerComponent>? Components = null,
    IReadOnlyList<string>? Workspaces = null);

/// <summary>A task, as far as the commands show it.</summary>
internal sealed record TaskInfo(string Id, string Title, string Status, DateTimeOffset UpdatedAt, string? IssueUrl = null);

/// <summary>The master's API, as far as setting up workers needs it.</summary>
internal interface IMaster
{
    /// <summary>The master's public SSH key; also tells whether the master is there and knows tunnels.</summary>
    Task<string> GetKeyAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<TunnelInfo>> GetTunnelsAsync(CancellationToken cancellationToken);

    Task SaveTunnelAsync(string name, string target, IReadOnlyList<string> hostKeys, IReadOnlyList<int> ports, CancellationToken cancellationToken);

    /// <summary>Has NATS let the worker in with the key it made for itself.</summary>
    Task SetNatsKeyAsync(string name, string publicKey, CancellationToken cancellationToken);

    Task RemoveTunnelAsync(string name, CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkerInfo>> GetWorkersAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<TaskInfo>> GetTasksAsync(CancellationToken cancellationToken);

    /// <summary>The names of the repositories in the master's catalog.</summary>
    Task<IReadOnlyList<string>> GetRepositoriesAsync(CancellationToken cancellationToken);

    /// <summary>The names of the workspaces there.</summary>
    Task<IReadOnlyList<string>> GetWorkspacesAsync(CancellationToken cancellationToken);

    /// <summary>Has the master start a worker and keep it running, or close it. Throws if its machine did not do so.</summary>
    Task ControlWorkerAsync(string name, bool run, CancellationToken cancellationToken);
}

internal sealed class MasterClient(Uri address, MasterKey key) : IMaster, ICatalogMaster, IDisposable
{
    private readonly HttpClient _http = new() { BaseAddress = address, Timeout = TimeSpan.FromSeconds(100) };

    /// <summary>The master's version, or null if it does not answer.</summary>
    public async Task<string?> GetVersionAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, "version", null, cancellationToken);
            return response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync<VersionDto>(cancellationToken))?.Version : null;
        }
        catch (Exception ex) when (ex is CliException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Has the master look for newer versions of itself at an address; null for nowhere.</summary>
    public async Task SetReleaseSourceAsync(string? source, CancellationToken cancellationToken)
    {
        using var body = JsonContent.Create(new { source });
        using var response = await SendAsync(HttpMethod.Put, "update/source", body, cancellationToken);
        await CheckChangeAsync(response, cancellationToken);
    }

    public async Task<string> GetKeyAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, "tunnel-key", null, cancellationToken);
        await CheckAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<KeyDto>(cancellationToken))!.PublicKey;
    }

    public Task<IReadOnlyList<TunnelInfo>> GetTunnelsAsync(CancellationToken cancellationToken) =>
        ListAsync<TunnelInfo>("tunnels", cancellationToken);

    public Task<IReadOnlyList<WorkerInfo>> GetWorkersAsync(CancellationToken cancellationToken) =>
        ListAsync<WorkerInfo>("workers", cancellationToken);

    public Task<IReadOnlyList<TaskInfo>> GetTasksAsync(CancellationToken cancellationToken) =>
        ListAsync<TaskInfo>("tasks", cancellationToken);

    public Task<IReadOnlyList<string>> GetRepositoriesAsync(CancellationToken cancellationToken) =>
        ListAsync<string>("repositories", cancellationToken);

    public Task<IReadOnlyList<string>> GetWorkspacesAsync(CancellationToken cancellationToken) =>
        ListAsync<string>("workspaces", cancellationToken);

    public async Task SaveTunnelAsync(
        string name, string target, IReadOnlyList<string> hostKeys, IReadOnlyList<int> ports, CancellationToken cancellationToken)
    {
        using var body = JsonContent.Create(new { target, hostKeys, ports });
        using var response = await SendAsync(HttpMethod.Put, $"tunnels/{Uri.EscapeDataString(name)}", body, cancellationToken);
        await CheckAsync(response, cancellationToken);
    }

    public async Task SetNatsKeyAsync(string name, string publicKey, CancellationToken cancellationToken)
    {
        using var body = JsonContent.Create(new { publicKey });
        using var response = await SendAsync(HttpMethod.Put, $"tunnels/{Uri.EscapeDataString(name)}/nats-key", body, cancellationToken);
        await CheckChangeAsync(response, cancellationToken);
    }

    public async Task RemoveTunnelAsync(string name, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"tunnels/{Uri.EscapeDataString(name)}", null, cancellationToken);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            await CheckAsync(response, cancellationToken);
        }
    }

    public async Task<CatalogInfo> GetCatalogAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, "catalog", null, cancellationToken);
        await CheckAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<CatalogInfo>(cancellationToken))!;
    }

    public async Task<IReadOnlyList<ProjectInfo>> GetProjectsAsync(string forge, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"forges/{Uri.EscapeDataString(forge)}/projects", null, cancellationToken);
        await CheckChangeAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<List<ProjectInfo>>(cancellationToken) ?? [];
    }

    public async Task<GitTokenInfo> TryGitTokenAsync(string repository, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"repositories/{Uri.EscapeDataString(repository)}/git-token", null, cancellationToken);
        await CheckChangeAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<GitTokenInfo>(cancellationToken))!;
    }

    public Task SaveForgeAsync(string name, string type, string url, string? token, string? appId, string? authorName, string? authorEmail, CancellationToken cancellationToken) =>
        ChangeAsync(HttpMethod.Put, "forges", name, new { type, url, token, appId, authorName, authorEmail }, cancellationToken);

    public Task SaveRepositoryAsync(string name, RepositoryInfo repository, CancellationToken cancellationToken) =>
        ChangeAsync(HttpMethod.Put, "repositories", name, repository, cancellationToken);

    public Task SaveWorkspaceAsync(string name, WorkspaceInfo workspace, CancellationToken cancellationToken) =>
        ChangeAsync(HttpMethod.Put, "workspaces", name, workspace, cancellationToken);

    public Task SaveProjectAsync(string name, ProjectEntry project, CancellationToken cancellationToken) =>
        ChangeAsync(HttpMethod.Put, "projects", name, project, cancellationToken);

    public Task RemoveProjectAsync(string name, CancellationToken cancellationToken) => ChangeAsync(HttpMethod.Delete, "projects", name, null, cancellationToken);

    public Task RemoveForgeAsync(string name, CancellationToken cancellationToken) => ChangeAsync(HttpMethod.Delete, "forges", name, null, cancellationToken);

    public Task RemoveRepositoryAsync(string name, CancellationToken cancellationToken) => ChangeAsync(HttpMethod.Delete, "repositories", name, null, cancellationToken);

    public Task RemoveWorkspaceAsync(string name, CancellationToken cancellationToken) => ChangeAsync(HttpMethod.Delete, "workspaces", name, null, cancellationToken);

    public async Task ControlWorkerAsync(string name, bool run, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, $"workers/{Uri.EscapeDataString(name)}/{(run ? "start" : "stop")}", null, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var error = await ErrorOfAsync(response, cancellationToken);
        if (error is null)
        {
            await CheckAsync(response, cancellationToken);
        }

        throw new CliException($"The master could not {(run ? "start" : "stop")} '{name}': {error}");
    }

    public void Dispose() => _http.Dispose();

    private async Task ChangeAsync(HttpMethod method, string kind, string name, object? change, CancellationToken cancellationToken)
    {
        using var body = change is null ? null : JsonContent.Create(change);
        using var response = await SendAsync(method, $"{kind}/{Uri.EscapeDataString(name)}", body, cancellationToken);
        await CheckChangeAsync(response, cancellationToken);
    }

    /// <summary>As <see cref="CheckAsync"/>, with the master's own reason where it gives one.</summary>
    private async Task CheckChangeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode && await ErrorOfAsync(response, cancellationToken) is { } error)
        {
            throw new CliException(error);
        }

        await CheckAsync(response, cancellationToken);
    }

    /// <summary>Why the master refused, or null from an older one, which does not know the request.</summary>
    private static async Task<string?> ErrorOfAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return (await response.Content.ReadFromJsonAsync<ErrorDto>(cancellationToken))?.Error;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<T>> ListAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        await CheckAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<List<T>>(cancellationToken) ?? [];
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body };
        request.Headers.Authorization = key.Read() is { } value ? new AuthenticationHeaderValue(ApiKeyFile.Scheme, value) : null;
        try
        {
            var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                return response;
            }

            response.Dispose();
            throw new CliException(key.Problem ?? $"The master does not take the key in {key.Path}.");
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new CliException($"The master does not answer at {address}: {ex.Message}");
        }
    }

    private async Task CheckAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // What a tunnel or a worker is missing from is told apart by the callers; here the address itself is unknown.
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new CliException($"The master at {address} is too old for this command: run skipestro upgrade.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new CliException($"The master refused the request ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync(cancellationToken)}");
        }
    }

    private sealed record KeyDto(string PublicKey);

    private sealed record VersionDto(string? Version);

    private sealed record ErrorDto(string? Error);
}
