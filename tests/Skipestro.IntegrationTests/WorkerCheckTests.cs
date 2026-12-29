using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Skipestro.Master;
using Skipestro.Messaging.Tests;

namespace Skipestro.IntegrationTests;

/// <summary>Has the worker's program check itself against a master, as before a change of its version.</summary>
[Trait("Needs", "Docker")]
public sealed class WorkerCheckTests : IAsyncLifetime
{
    private readonly NatsServer _nats = new();
    private readonly string _root = Directory.CreateTempSubdirectory("skipestro-check-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        await _nats.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Version_on_trial_is_answered_and_leaves_no_trace_on_the_master()
    {
        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_root, "master.db"),
            });
        });
        await master.StartAsync(Ct);

        var (exitCode, said) = await CheckAsync("Worker__Id", "w1");
        Assert.True(exitCode == 0, said);
        Assert.Equal("[]", await master.GetApiClient().GetStringAsync("/workers", Ct));

        (exitCode, said) = await CheckAsync("Agents__unheard-of__Command", "x");
        Assert.Equal(1, exitCode);
        Assert.Contains("unheard-of", said, StringComparison.Ordinal);
        await master.StopAsync(Ct);
    }

    private async Task<(int ExitCode, string Said)> CheckAsync(string setting, string value)
    {
        // With the tests' own libraries: beside them the worker's lack those that come with ASP.NET Core here.
        var tests = Path.Combine(AppContext.BaseDirectory, "Skipestro.IntegrationTests");
        var start = new ProcessStartInfo(
            "dotnet",
            ["exec", "--runtimeconfig", $"{tests}.runtimeconfig.json", "--depsfile", $"{tests}.deps.json", Path.Combine(AppContext.BaseDirectory, "Skipestro.Worker.dll"), "check"])
        {
            RedirectStandardError = true,
            WorkingDirectory = _root,
        };
        foreach (var (name, content) in FakeHc.Configuration(_root))
        {
            start.Environment[name.Replace(":", "__", StringComparison.Ordinal)] = content;
        }

        start.Environment["Worker__NatsUrl"] = _nats.Url;
        start.Environment["Worker__DatabasePath"] = Path.Combine(_root, "copy.db");
        start.Environment[setting] = value;
        using var process = Process.Start(start)!;
        var said = await process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        return (process.ExitCode, said);
    }
}
