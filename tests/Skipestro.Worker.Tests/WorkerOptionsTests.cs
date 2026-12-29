using System.Text;
using Microsoft.Extensions.Configuration;

namespace Skipestro.Worker.Tests;

public sealed class WorkerOptionsTests
{
    [Fact]
    public void Repository_takes_its_own_key_else_the_machine_key_and_an_empty_one_means_none()
    {
        var options = Bind("""
            {
              "Worker": {
                "SshKeyPath": "C:/keys/machine",
                "Repositories": {
                  "app": {},
                  "own": { "SshKeyPath": "C:/keys/own" },
                  "local": { "SshKeyPath": "" }
                }
              }
            }
            """);

        Assert.Equal("C:/keys/machine", options.SshKeyFor("app"));
        Assert.Equal("C:/keys/own", options.SshKeyFor("own"));
        Assert.Null(options.SshKeyFor("local"));

        // One that comes with a workspace.
        Assert.Equal("C:/keys/machine", options.SshKeyFor("other"));
    }

    [Fact]
    public void Worker_limited_to_nothing_takes_any_task()
    {
        var options = Bind("""{ "Worker": { "Repositories": {}, "Workspaces": [] } }""");

        Assert.Null(options.RefusalOf(null, ["app"]));
        Assert.Null(options.RefusalOf("shop", ["root", "api"]));

        // Limited to a workspace alone, it takes no repository.
        Assert.NotNull(Bind("""{ "Worker": { "Workspaces": ["shop"] } }""").RefusalOf(null, ["app"]));
    }

    [Fact]
    public void Task_is_refused_on_what_the_worker_is_not_allowed_by_its_name()
    {
        var options = Bind("""{ "Worker": { "Repositories": { "app": {} }, "Workspaces": ["shop"] } }""");

        Assert.Null(options.RefusalOf(null, ["app"]));
        Assert.Null(options.RefusalOf("shop", ["root", "api"]));
        Assert.Contains("'api' is not configured", options.RefusalOf(null, ["api"]), StringComparison.Ordinal);
        Assert.Contains("'other' is not configured", options.RefusalOf("other", ["app"]), StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_machine_key_a_repository_naming_none_uses_git_as_configured()
    {
        var options = Bind("""{ "Worker": { "Repositories": { "app": {} } } }""");

        Assert.Null(options.SshKeyFor("app"));
    }

    [Fact]
    public void Search_path_keeps_the_order_and_drops_repeated_folders()
    {
        var separator = Path.PathSeparator;
        var merged = SearchPath.Merge($"a{separator}b", null, $"b{separator}c{separator}{separator}", "a");

        Assert.Equal($"a{separator}b{separator}c", merged);
    }

    private static WorkerOptions Bind(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        return configuration.GetSection(WorkerOptions.Section).Get<WorkerOptions>()!;
    }
}
