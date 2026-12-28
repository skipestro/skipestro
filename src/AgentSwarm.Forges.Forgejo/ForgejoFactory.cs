using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentSwarm.Forges.Forgejo;

/// <summary>Connects to Forgejo instances.</summary>
public sealed class ForgejoFactory(TimeProvider timeProvider, ILoggerFactory loggers) : IForgeFactory
{
    public string Type => "forgejo";

    public string? SignInError(string token, string? appId) => appId is null ? null : "Forgejo has no apps to sign in as; give it the token of a user.";

    public ForgeConnection Connect(ForgeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var adapter = new ForgejoAdapter(new Uri(settings.Url.EndsWith('/') ? settings.Url : settings.Url + "/"), settings.Token);
        var watcher = new PollingForgeWatcher(adapter, adapter, settings, timeProvider, loggers.CreateLogger<PollingForgeWatcher>());
        return new ForgeConnection(adapter, adapter, watcher, adapter);
    }
}

public static class ForgejoServiceCollectionExtensions
{
    /// <summary>Lets the configured forges be of type <c>forgejo</c>.</summary>
    public static IServiceCollection AddForgejo(this IServiceCollection services) => services.AddSingleton<IForgeFactory, ForgejoFactory>();
}
