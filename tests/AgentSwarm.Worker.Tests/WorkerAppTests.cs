using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Tests;

public sealed class WorkerAppTests
{
    [Fact]
    public void It_writes_nothing_to_the_windows_event_log()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has an event log.");
        using var host = WorkerApp.Build([]);

        var rules = host.Services.GetRequiredService<IOptions<LoggerFilterOptions>>().Value.Rules;

        // The last rule for a provider and category is the one that counts.
        var rule = rules.Last(r => r.ProviderName == "Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider" && r.CategoryName is null);
        Assert.Equal(LogLevel.None, rule.LogLevel);
    }

    [Fact]
    public void Agent_the_worker_does_not_know_keeps_it_from_starting()
    {
        var error = Assert.Throws<InvalidOperationException>(() => WorkerApp.Build(["--Agents:clade:Model=opus"]));

        Assert.Contains("'clade'", error.Message, StringComparison.Ordinal);
    }
}
