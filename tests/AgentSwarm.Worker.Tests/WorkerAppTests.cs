using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Tests;

public sealed class WorkerAppTests
{
    [Fact]
    public void Started_by_hand_it_writes_nothing_to_the_windows_event_log()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has an event log.");
        using var host = WorkerApp.Build([]);

        var rules = host.Services.GetRequiredService<IOptions<LoggerFilterOptions>>().Value.Rules;

        // The last rule for a provider and category is the one that counts.
        var rule = rules.Last(r => r.ProviderName == "Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider" && r.CategoryName is null);
        Assert.Equal(LogLevel.None, rule.LogLevel);
    }
}
