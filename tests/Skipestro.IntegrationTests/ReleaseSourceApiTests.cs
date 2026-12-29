using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Skipestro.Master;
using Skipestro.Master.Updates;
using Skipestro.Messaging.Tests;
using Skipestro.Tests.Shared;

namespace Skipestro.IntegrationTests;

/// <summary>The master's API for where it looks for newer versions of itself.</summary>
[Trait("Needs", "Docker")]
public sealed class ReleaseSourceApiTests : IAsyncLifetime, IDisposable
{
    // Nobody listens there.
    private const string Address = "http://localhost:1/releases";

    private readonly NatsServer _nats = new();
    private readonly TempGitRepository _repo = new();

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public ValueTask DisposeAsync() => _nats.DisposeAsync();

    public void Dispose() => _repo.Dispose();

    [Fact]
    public async Task Master_takes_an_address_or_nothing_but_no_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_repo.Root, "master.db"),
            });
        });
        await master.StartAsync(ct);
        try
        {
            using var http = master.GetApiClient();
            foreach (var wrong in (string[])[_repo.Root, "http://releases.example/skipestro", "ftp://releases.example"])
            {
                using var refused = await http.PutAsJsonAsync("/update/source", new ReleaseSourceRequest(wrong), ct);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }

            using var taken = await http.PutAsJsonAsync("/update/source", new ReleaseSourceRequest(Address), ct);
            Assert.Equal(HttpStatusCode.NoContent, taken.StatusCode);
            while (await ProblemAsync() is not { } problem || !problem.Contains(Address, StringComparison.Ordinal))
            {
                await Task.Delay(50, ct);
            }

            using var nowhere = await http.PutAsJsonAsync("/update/source", new ReleaseSourceRequest(null), ct);
            Assert.Equal(HttpStatusCode.NoContent, nowhere.StatusCode);
            while (await ProblemAsync() is not null)
            {
                await Task.Delay(50, ct);
            }

            async Task<string?> ProblemAsync() => (await http.GetFromJsonAsync<JsonElement>("/update", ct)).GetProperty("problem").GetString();
        }
        finally
        {
            await master.StopAsync(CancellationToken.None);
        }
    }
}
