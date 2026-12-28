using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentSwarm.Forges.GitHub;

/// <summary>Connects to GitHub and GitHub Enterprise Server.</summary>
public sealed class GitHubFactory(TimeProvider timeProvider, ILoggerFactory loggers) : IForgeFactory
{
    public string Type => "github";

    public string? SignInError(string token, string? appId)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (appId is null)
        {
            return token.StartsWith("-----BEGIN", StringComparison.Ordinal) ? "That is the private key of an app, which takes the app's id beside it." : null;
        }

        try
        {
            GitHubApp.ReadKey(token).Dispose();
            return null;
        }
        catch (ForgeException ex)
        {
            return ex.Message;
        }
    }

    public ForgeConnection Connect(ForgeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var adapter = new GitHubAdapter(new Uri(settings.Url), settings.Token, timeProvider, settings.AppId);
        var watcher = new PollingForgeWatcher(adapter, adapter, settings, timeProvider, loggers.CreateLogger<PollingForgeWatcher>());
        return new ForgeConnection(adapter, adapter, watcher, adapter);
    }
}

public static class GitHubServiceCollectionExtensions
{
    /// <summary>Lets the configured forges be of type <c>github</c>.</summary>
    public static IServiceCollection AddGitHub(this IServiceCollection services) => services.AddSingleton<IForgeFactory, GitHubFactory>();
}
