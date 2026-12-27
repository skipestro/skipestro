using AgentSwarm.Forges;
using AgentSwarm.Forges.Forgejo;
using AgentSwarm.Master.Forges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

public sealed class ForgeRegistryTests
{
    [Fact]
    public void Forge_is_connected_to_through_the_factory_of_its_type()
    {
        var options = Catalog("Other");
        options.IssuePollInterval = TimeSpan.FromSeconds(7);
        options.PullRequestPollInterval = TimeSpan.FromSeconds(9);
        var other = new OtherFactory();

        using var registry = new ForgeRegistry(Options.Create(options), [Forgejo, other]);

        Assert.Equal(new ForgeSettings("https://forge.example", "secret", TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(9)), Assert.Single(other.Connected));
        Assert.Equal("team/app", registry.Find("app")!.Project);
        Assert.Null(registry.Find("local"));
        Assert.Equal("app", Assert.Single(registry.Repositories).Name);
        var forge = Assert.Single(registry.Forges);
        Assert.Equal(("main", registry.Find("app")), (forge.Name, Assert.Single(forge.Repositories)));
    }

    [Fact]
    public void Type_no_adapter_is_for_is_refused_with_those_there_are()
    {
        var refused = Assert.Throws<InvalidOperationException>(() => new ForgeRegistry(Options.Create(Catalog("cvs")), [Forgejo, new OtherFactory()]));

        Assert.Equal("Forge 'main' is of type 'cvs'; supported: forgejo, other.", refused.Message);
    }

    private static ForgejoFactory Forgejo => new(TimeProvider.System, NullLoggerFactory.Instance);

    private static MasterOptions Catalog(string type) => new()
    {
        Forges = { ["main"] = new ForgeOptions { Type = type, Url = "https://forge.example", Token = "secret" } },
        Repositories =
        {
            ["app"] = new CatalogRepository { Forge = "main", Project = "team/app" },
            ["local"] = new CatalogRepository(),
        },
    };

    private sealed class OtherFactory : IForgeFactory
    {
        public List<ForgeSettings> Connected { get; } = [];

        public string Type => "other";

        public ForgeConnection Connect(ForgeSettings settings)
        {
            Connected.Add(settings);
            return Forgejo.Connect(settings);
        }
    }
}
