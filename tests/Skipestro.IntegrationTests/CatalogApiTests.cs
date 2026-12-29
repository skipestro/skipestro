using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Skipestro.Master;
using Skipestro.Master.Catalog;
using Skipestro.Messaging.Tests;
using Skipestro.Tests.Shared;

namespace Skipestro.IntegrationTests;

/// <summary>The master's API for its catalog.</summary>
[Trait("Needs", "Docker")]
public sealed class CatalogApiTests : IAsyncLifetime, IDisposable
{
    private readonly NatsServer _nats = new();
    private readonly TempGitRepository _repo = new();

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public ValueTask DisposeAsync() => _nats.DisposeAsync();

    public void Dispose() => _repo.Dispose();

    [Fact]
    public async Task Catalog_is_changed_while_the_master_runs_and_tells_no_token()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<TokenProtector, PlainTokenProtector>();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_repo.Root, "master.db"),
                ["Master:Forges:main:Url"] = "http://localhost:1",
                ["Master:Forges:main:Token"] = "very-secret",
            });
        });
        await master.StartAsync(ct);
        try
        {
            using var http = master.GetApiClient();
            using var early = await http.PostAsJsonAsync("/tasks", new { repository = "app", title = "Fix" }, ct);
            Assert.Equal(HttpStatusCode.BadRequest, early.StatusCode);

            using var added = await http.PutAsJsonAsync("/repositories/app", new RepositoryRequest(_repo.RepositoryPath), ct);
            using var workspace = await http.PutAsJsonAsync("/workspaces/shop", new WorkspaceRequest("app"), ct);
            Assert.Equal((HttpStatusCode.NoContent, HttpStatusCode.NoContent), (added.StatusCode, workspace.StatusCode));
            using var grouped = await http.PutAsJsonAsync("/projects/Online%20shop", new ProjectRequest(["app", "app"]), ct);
            Assert.Equal(HttpStatusCode.NoContent, grouped.StatusCode);
            using var created = await http.PostAsJsonAsync("/tasks", new { repository = "app", title = "Fix" }, ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);

            var text = await http.GetStringAsync("/catalog", ct);
            Assert.DoesNotContain("very-secret", text, StringComparison.Ordinal);
            var catalog = JsonDocument.Parse(text).RootElement;
            Assert.True(catalog.GetProperty("forges").GetProperty("main").GetProperty("hasToken").GetBoolean());
            Assert.Equal("app", catalog.GetProperty("workspaces").GetProperty("shop").GetProperty("root").GetString());
            Assert.Equal(["app"], catalog.GetProperty("projects").GetProperty("Online shop").GetProperty("repositories").EnumerateArray().Select(r => r.GetString()));
            Assert.Equal(["forgejo", "github"], catalog.GetProperty("forgeTypes").EnumerateArray().Select(t => t.GetString()));

            var clone = await http.GetFromJsonAsync<RepositoryFound>($"/catalog/repository?url={Uri.EscapeDataString(_repo.RepositoryPath)}", ct);
            Assert.Equal("app", clone?.Name);
            using var nameless = await http.GetAsync("/catalog/repository", ct);
            Assert.Equal(HttpStatusCode.BadRequest, nameless.StatusCode);

            // Nothing listens where the forge is said to be.
            using var projects = await http.GetAsync("/forges/main/projects", ct);
            Assert.Equal(HttpStatusCode.BadGateway, projects.StatusCode);

            using var onForge = await http.PutAsJsonAsync("/repositories/forged", new RepositoryRequest("https://forge.example/team/app.git", Forge: "main", Project: "team/app"), ct);
            Assert.Equal(HttpStatusCode.NoContent, onForge.StatusCode);
            Assert.Equal(new GitTokenView(false), await http.GetFromJsonAsync<GitTokenView>("/repositories/forged/git-token", ct));
            using var unknown = await http.GetAsync("/repositories/ghost/git-token", ct);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

            using var moved = await http.PutAsJsonAsync("/forges/main", new ForgeRequest("forgejo", "http://localhost:2"), ct);
            using var used = await http.DeleteAsync("/repositories/app", ct);
            using var gone = await http.DeleteAsync("/workspaces/ghost", ct);
            Assert.Equal(
                (HttpStatusCode.BadRequest, HttpStatusCode.Conflict, HttpStatusCode.NotFound),
                (moved.StatusCode, used.StatusCode, gone.StatusCode));
            Assert.Contains("'shop'", (await used.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            await master.StopAsync(CancellationToken.None);
        }
    }
}
