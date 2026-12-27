using Microsoft.Extensions.DependencyInjection;

namespace AgentSwarm.Forges.Forgejo;

/// <summary>Connects to Forgejo instances.</summary>
public sealed class ForgejoFactory : IForgeFactory
{
    public string Type => "forgejo";

    public IForgeConnection Connect(ForgeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new ForgejoAdapter(new Uri(settings.Url.EndsWith('/') ? settings.Url : settings.Url + "/"), settings.Token);
    }
}

public static class ForgejoServiceCollectionExtensions
{
    /// <summary>Lets the configured forges be of type <c>forgejo</c>.</summary>
    public static IServiceCollection AddForgejo(this IServiceCollection services) => services.AddSingleton<IForgeFactory, ForgejoFactory>();
}
