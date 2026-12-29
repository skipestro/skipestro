using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Skipestro.Forges.IntegrationTests;

/// <summary>
/// A throw-away Forgejo in Docker, with an admin user <c>root</c> that plays the human: it owns the
/// repositories, files issues, reviews and merges.
/// </summary>
public sealed class ForgejoServer : IAsyncLifetime
{
    public const string Image = "codeberg.org/forgejo/forgejo:17.0.2-rootless";
    private const int HttpPort = 3000;
    private const int SshPort = 2222;
    private const string AdminPassword = "Root-passw0rd";
    private const string UserPassword = "User-passw0rd";
    private static readonly string[] AllScopes = ["all"];

    private readonly IContainer _container = new ContainerBuilder(Image)
        .WithEnvironment("FORGEJO__security__INSTALL_LOCK", "true")
        .WithEnvironment("FORGEJO__database__DB_TYPE", "sqlite3")
        .WithEnvironment("FORGEJO__server__SSH_DOMAIN", "localhost")
        .WithEnvironment("FORGEJO__repository__DEFAULT_BRANCH", "main")
        .WithPortBinding(HttpPort, assignRandomHostPort: true)
        .WithPortBinding(SshPort, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(HttpPort).ForPath("/api/v1/version")))
        .Build();

    private HttpClient _admin = null!;

    public Uri Url => new($"http://{_container.Hostname}:{_container.GetMappedPublicPort(HttpPort)}/");

    /// <summary>The address workers clone from and push to.</summary>
    public string SshUrl(string project) => $"ssh://git@{_container.Hostname}:{_container.GetMappedPublicPort(SshPort)}/{project}.git";

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        var created = await _container.ExecAsync(
            ["forgejo", "admin", "user", "create", "--admin", "--username", "root", "--password", AdminPassword, "--email", "root@localhost", "--must-change-password=false"]);
        if (created.ExitCode != 0)
        {
            throw new InvalidOperationException($"Could not create the admin user: {created.Stderr}{created.Stdout}");
        }

        _admin = Client("root", AdminPassword);
    }

    public async ValueTask DisposeAsync()
    {
        _admin?.Dispose();
        await _container.DisposeAsync();
    }

    /// <summary>Creates a user and returns an API token for it.</summary>
    public async Task<string> CreateUserWithTokenAsync(string name)
    {
        await PostAsync(_admin, "admin/users", new { username = name, email = $"{name}@localhost", password = UserPassword, must_change_password = false });
        using var asUser = Client(name, UserPassword);
        var token = await PostAsync(asUser, $"users/{name}/tokens", new { name = "skipestro", scopes = AllScopes });
        return (string)token!["sha1"]!;
    }

    /// <summary>Creates <c>root/&lt;name&gt;</c> on branch main and gives the user write access.</summary>
    public async Task<string> CreateRepositoryAsync(string name, string collaborator)
    {
        await PostAsync(_admin, "user/repos", new { name, auto_init = true, default_branch = "main" });
        var project = $"root/{name}";
        await SendAsync(_admin, HttpMethod.Put, $"repos/{project}/collaborators/{collaborator}", new { permission = "write" });
        return project;
    }

    /// <summary>Closes a repository to all but its owner and those it was opened to.</summary>
    public Task MakePrivateAsync(string project) => SendAsync(_admin, HttpMethod.Patch, $"repos/{project}", new { @private = true });

    /// <summary>Registers a new deploy key with write access and returns the private key file.</summary>
    public async Task<string> AddDeployKeyAsync(string project, string folder)
    {
        var (privateKey, publicKey) = SshKeys.Create();
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "deploy_key");
        await File.WriteAllTextAsync(path, privateKey);
        if (!OperatingSystem.IsWindows())
        {
            // ssh takes no key that others may read.
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        await PostAsync(_admin, $"repos/{project}/keys", new { title = "worker", key = publicKey, read_only = false });
        return path;
    }

    public async Task<long> CreateLabelAsync(string project, string name)
    {
        var existing = await GetAsync($"repos/{project}/labels?limit=200");
        if (existing.AsArray().FirstOrDefault(l => (string?)l!["name"] == name) is { } label)
        {
            return (long)label["id"]!;
        }

        return (long)(await PostAsync(_admin, $"repos/{project}/labels", new { name, color = "#00aa00" }))!["id"]!;
    }

    public async Task<long> CreateIssueAsync(string project, string title, string body, params long[] labels) =>
        (long)(await PostAsync(_admin, $"repos/{project}/issues", new { title, body, labels }))!["number"]!;

    /// <summary>The texts of the issue's comments, oldest first.</summary>
    public async Task<List<string>> CommentsAsync(string project, long issue) =>
        (await GetAsync($"repos/{project}/issues/{issue}/comments")).AsArray().Select(c => (string)c!["body"]!).ToList();

    /// <summary>Adds a file on a new branch, through the API, as a human would.</summary>
    public Task CommitOnNewBranchAsync(string project, string branch, string path, string content) =>
        PostAsync(_admin, $"repos/{project}/contents/{path}", new
        {
            content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)),
            branch = "main",
            new_branch = branch,
            message = $"add {path}",
        });

    public Task<JsonNode> GetAsync(string path) => GetAsync(_admin, path);

    public Task RequestChangesAsync(string project, long pull, string body) =>
        PostAsync(_admin, $"repos/{project}/pulls/{pull}/reviews", new { @event = "REQUEST_CHANGES", body });

    /// <summary>Reviews as a user made with <see cref="CreateUserWithTokenAsync"/>.</summary>
    /// <param name="project">The repository.</param>
    /// <param name="pull">The pull request's number.</param>
    /// <param name="user">Who reviews.</param>
    /// <param name="decision"><c>REQUEST_CHANGES</c>, <c>APPROVED</c> or <c>COMMENT</c>.</param>
    /// <param name="body">What the review says.</param>
    public async Task ReviewAsync(string project, long pull, string user, string decision, string body)
    {
        using var client = Client(user, UserPassword);
        await PostAsync(client, $"repos/{project}/pulls/{pull}/reviews", new { @event = decision, body });
    }

    /// <summary>Reviews as a user with a comment on the first line of a file.</summary>
    public async Task CommentOnLineAsync(string project, long pull, string user, string path, string body)
    {
        using var client = Client(user, UserPassword);
        await PostAsync(client, $"repos/{project}/pulls/{pull}/reviews", new { @event = "COMMENT", comments = new[] { new { path, new_position = 1, body } } });
    }

    public Task AddCollaboratorAsync(string project, string user) =>
        SendAsync(_admin, HttpMethod.Put, $"repos/{project}/collaborators/{user}", new { permission = "write" });

    /// <summary>Merges, waiting while Forgejo still checks whether a fresh push can be merged.</summary>
    public async Task MergeAsync(string project, long pull)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"repos/{project}/pulls/{pull}/merge", UriKind.Relative))
            {
                Content = JsonContent.Create(new { Do = "merge" }),
            };
            using var response = await _admin.SendAsync(request);
            if (response.StatusCode != System.Net.HttpStatusCode.MethodNotAllowed || attempt == 60)
            {
                await EnsureAsync(response);
                return;
            }

            await Task.Delay(500);
        }
    }

    public Task ClosePullRequestAsync(string project, long pull) =>
        SendAsync(_admin, HttpMethod.Patch, $"repos/{project}/pulls/{pull}", new { state = "closed" });

    private HttpClient Client(string user, string password)
    {
        var client = new HttpClient { BaseAddress = new Uri(Url, "api/v1/") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        return client;
    }

    private static async Task<JsonNode> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative));
        await EnsureAsync(response);
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    private static Task<JsonNode?> PostAsync(HttpClient client, string path, object body) => SendAsync(client, HttpMethod.Post, path, body);

    private static async Task<JsonNode?> SendAsync(HttpClient client, HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) };
        using var response = await client.SendAsync(request);
        await EnsureAsync(response);
        var text = await response.Content.ReadAsStringAsync();
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    private static async Task EnsureAsync(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }
    }

    /// <summary>RSA key pairs in the formats OpenSSH reads, without depending on ssh-keygen.</summary>
    private static class SshKeys
    {
        public static (string PrivateKey, string PublicKey) Create()
        {
            using var rsa = RSA.Create(3072);
            var parameters = rsa.ExportParameters(false);
            using var blob = new MemoryStream();
            WriteString(blob, Encoding.ASCII.GetBytes("ssh-rsa"));
            WriteString(blob, MpInt(parameters.Exponent!));
            WriteString(blob, MpInt(parameters.Modulus!));
            return (rsa.ExportRSAPrivateKeyPem().ReplaceLineEndings("\n") + "\n", $"ssh-rsa {Convert.ToBase64String(blob.ToArray())} worker");
        }

        // An SSH mpint is big-endian two's complement: a leading zero keeps a high first bit positive.
        private static byte[] MpInt(byte[] unsigned) =>
            new BigInteger(unsigned, isUnsigned: true, isBigEndian: true).ToByteArray(isUnsigned: false, isBigEndian: true);

        private static void WriteString(Stream stream, byte[] value)
        {
            Span<byte> length = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, value.Length);
            stream.Write(length);
            stream.Write(value);
        }
    }
}
