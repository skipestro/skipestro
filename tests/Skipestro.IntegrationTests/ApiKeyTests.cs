using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Skipestro.Master;
using Skipestro.Messaging.Tests;

namespace Skipestro.IntegrationTests;

/// <summary>Who gets at the master's API and its MCP server.</summary>
[Trait("Needs", "Docker")]
public sealed class ApiKeyTests : IAsyncLifetime
{
    private readonly NatsServer _nats = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("api-key").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        await _nats.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Without_the_key_only_health_and_version_answer()
    {
        await using var master = Build();
        await master.StartAsync(Ct);
        try
        {
            var key = await File.ReadAllTextAsync(Path.Combine(_folder, "access", "api-key"), Ct);
            using var http = master.GetTestClient();

            foreach (var path in (string[])["/health", "/version"])
            {
                Assert.Equal(HttpStatusCode.OK, await SendAsync(http, HttpMethod.Get, path, null));
            }

            foreach (var (method, path) in ((HttpMethod, string)[])
                [(HttpMethod.Get, "/tasks"), (HttpMethod.Post, "/tasks/x/accept"), (HttpMethod.Delete, "/repositories/app"), (HttpMethod.Put, "/tunnels/x"),
                 (HttpMethod.Post, "/mcp"), (HttpMethod.Get, "/update"), (HttpMethod.Get, "/health/more"), (HttpMethod.Get, "/nothing")])
            {
                foreach (var wrong in (string?[])[null, "Bearer", "Bearer x", $"Basic {key}", key, $"Bearer {key[..^1]}"])
                {
                    Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(http, method, path, wrong));
                }
            }

            Assert.Equal(HttpStatusCode.OK, await SendAsync(http, HttpMethod.Get, "/tasks", $"Bearer {key}"));
            Assert.Equal(HttpStatusCode.NotFound, await SendAsync(http, HttpMethod.Get, "/nothing", $"Bearer {key}"));
        }
        finally
        {
            await master.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Key_stays_until_its_file_is_removed_and_one_too_short_is_refused()
    {
        var path = Path.Combine(_folder, "access", "api-key");
        await StartAndStopAsync();
        var first = await File.ReadAllTextAsync(path, Ct);
        await StartAndStopAsync();
        Assert.Equal(first, await File.ReadAllTextAsync(path, Ct));

        File.Delete(path);
        await StartAndStopAsync();
        Assert.NotEqual(first, await File.ReadAllTextAsync(path, Ct));

        await File.WriteAllTextAsync(path, "short", Ct);
        await using var master = Build();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => master.StartAsync(Ct));
        Assert.Contains("Remove it", refused.Message, StringComparison.Ordinal);
    }

    private async Task StartAndStopAsync()
    {
        await using var master = Build();
        await master.StartAsync(Ct);
        await master.StopAsync(Ct);
    }

    private Microsoft.AspNetCore.Builder.WebApplication Build() => MasterApp.Build([], builder =>
    {
        builder.WebHost.UseTestServer();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Master:NatsUrl"] = _nats.Url,
            ["Master:DatabasePath"] = Path.Combine(_folder, "master.db"),
        });
    });

    private static async Task<HttpStatusCode> SendAsync(HttpClient http, HttpMethod method, string path, string? authorization)
    {
        using var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get)
        {
            request.Content = new StringContent("{}", Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }

        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using var response = await http.SendAsync(request, Ct);
        return response.StatusCode;
    }
}
