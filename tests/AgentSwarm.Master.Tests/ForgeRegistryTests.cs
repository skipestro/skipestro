using AgentSwarm.Forges;
using AgentSwarm.Forges.Forgejo;
using AgentSwarm.Master.Catalog;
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
        options.Forges["main"].AppId = "42";
        var other = new OtherFactory();

        using var registry = new ForgeRegistry(new FakeCatalog(options), Options.Create(options), [Forgejo, other], NullLogger<ForgeRegistry>.Instance);

        Assert.Equal("team/app", registry.Find("app")!.Project);
        Assert.Equal(new ForgeSettings("https://forge.example", "secret", TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(9), "42"), Assert.Single(other.Connected));
        Assert.Null(registry.Find("local"));
        Assert.Equal("app", Assert.Single(registry.Repositories).Name);
        var forge = Assert.Single(registry.Forges);
        Assert.Equal(("main", registry.Find("app")), (forge.Name, Assert.Single(forge.Repositories)));
    }

    [Fact]
    public void Type_no_adapter_is_for_is_refused_with_those_there_are() =>
        Assert.Contains("Forge 'main' is of type 'cvs'; supported: forgejo, other.", CatalogRules.Errors(CatalogContent.Of(Catalog("cvs")), ["other", "forgejo"]));

    [Fact]
    public void Change_of_the_catalog_makes_anew_only_what_it_touches()
    {
        var options = Catalog("other");
        options.Forges["second"] = new ForgeOptions { Type = "other", Url = "https://second.example", Token = "secret" };
        options.Repositories["docs"] = new CatalogRepository { Forge = "second", Project = "team/docs" };
        var other = new OtherFactory();
        var catalog = new FakeCatalog(options);
        using var registry = new ForgeRegistry(catalog, Options.Create(options), [other], NullLogger<ForgeRegistry>.Instance);
        var (main, second) = (registry.Forges.Single(f => f.Name == "main"), registry.Forges.Single(f => f.Name == "second"));

        catalog.Change(catalog.Current with
        {
            Repositories = new Dictionary<string, CatalogRepository>(catalog.Current.Repositories) { ["api"] = new() { Forge = "main", Project = "team/api" } },
        });

        Assert.Same(second, registry.Forges.Single(f => f.Name == "second"));
        Assert.Equal(["api", "app"], registry.Forges.Single(f => f.Name == "main").Repositories.Select(r => r.Name));
        Assert.Same(main.Watcher, registry.Forges.Single(f => f.Name == "main").Watcher);
        Assert.Equal(2, other.Connected.Count);

        catalog.Change(catalog.Current with
        {
            Forges = new Dictionary<string, ForgeOptions>(catalog.Current.Forges) { ["main"] = new() { Type = "other", Url = "https://forge.example", Token = "another" } },
        });

        Assert.Equal("team/api", registry.Find("api")!.Project);
        Assert.Equal("another", other.Connected[^1].Token);
        Assert.NotSame(main.Watcher, registry.Forges.Single(f => f.Name == "main").Watcher);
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

        public string? SignInError(string token, string? appId) => null;

        public ForgeConnection Connect(ForgeSettings settings)
        {
            Connected.Add(settings);
            return Forgejo.Connect(settings);
        }
    }
}
