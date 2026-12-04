using Microsoft.Extensions.Configuration;

namespace AgentSwarm.Messaging.Tests;

public sealed class NodeConfigurationTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "agentswarm-tests", Guid.NewGuid().ToString("N"));

    public NodeConfigurationTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Node_file_overrides_appsettings_and_yields_to_the_environment()
    {
        var builder = new ConfigurationBuilder()
            .AddJsonFile(Write("appsettings.json", """{ "Master": { "NatsUrl": "nats://default", "NodeId": "default", "DatabasePath": "default.db" } }"""))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Master:NodeId"] = "from-environment" });

        NodeConfiguration.AddFile(builder, Write("node.json", """{ "Master": { "NodeId": "from-node", "DatabasePath": "C:/data/master.db" } }"""));
        var configuration = builder.Build();

        Assert.Equal("C:/data/master.db", configuration["Master:DatabasePath"]);
        Assert.Equal("from-environment", configuration["Master:NodeId"]);
        Assert.Equal("nats://default", configuration["Master:NatsUrl"]);
    }

    [Fact]
    public void Missing_node_file_is_an_error_and_no_path_is_none()
    {
        var builder = new ConfigurationBuilder();

        NodeConfiguration.AddFile(builder, null);
        Assert.Empty(builder.Sources);
        Assert.Throws<FileNotFoundException>(() => NodeConfiguration.AddFile(builder, Path.Combine(_folder, "missing.json")));
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, content);
        return path;
    }
}
