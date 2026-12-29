using System.Security.Cryptography;
using System.Text;
using Skipestro.Cli.Components;
using Skipestro.Messaging.Tests;

namespace Skipestro.Cli.Tests;

public sealed class ComponentCommandsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cli-components-").FullName;
    private readonly FakeTerminal _terminal = new();
    private readonly MemoryStore _store = new();
    private readonly ComponentKeys _keys;
    private readonly ComponentLibrary _library;
    private readonly ComponentCommands _commands;

    public ComponentCommandsTests()
    {
        _keys = new ComponentKeys(Path.Combine(_root, "home"));
        _library = new ComponentLibrary(_store, _keys);
        _commands = new ComponentCommands(_terminal, _library, _keys, new WorkerDescriptions(_root), new WorkerMachine(new FakeMachine(), _terminal), TimeProvider.System);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Source => Path.Combine(_root, "source");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Published_components_can_be_read_and_downloaded()
    {
        Add("docker", """{ "description": "Containers", "parameters": { "port": { "default": "2375" } } }""", "check.ps1", "install-admin.ps1");
        Add("gpu");
        Directory.CreateDirectory(Path.Combine(Source, ".git"));

        await _commands.PublishAsync(Source, yes: false, Ct);

        var index = (await _library.ReadAsync(Ct))!;
        Assert.Equal([("docker", true), ("gpu", false)], index.Components.Select(c => (c.Name, c.Prepares)));
        Assert.Equal("2375", index.Find("docker")!.Definition.AllParameters["port"].Default);
        using var package = new System.IO.Compression.ZipArchive(new MemoryStream(await _library.DownloadAsync(index.Components[0], Ct)));
        Assert.Equal(["check.ps1", "component.json", "install-admin.ps1"], package.Entries.Select(e => e.FullName));
        Assert.Contains(_terminal.Lines, l => l.StartsWith("Made the key", StringComparison.Ordinal));
        Assert.Equal(["docker: new", "gpu: new"], _terminal.Lines[^2..]);
    }

    [Fact]
    public async Task Publishing_again_replaces_what_changed_and_asks_before_a_component_goes()
    {
        Add("docker", "{}", "check.ps1");
        Add("gpu");
        await _commands.PublishAsync(Source, yes: false, Ct);
        File.AppendAllText(Path.Combine(Source, "docker", "check.ps1"), "changed");
        await _commands.PublishAsync(Source, yes: false, Ct);
        Assert.Equal(["docker: changed", "gpu: unchanged"], _terminal.Lines[^2..]);
        Assert.Equal(3, _store.Objects.Count);

        Directory.Delete(Path.Combine(Source, "gpu"), recursive: true);
        _terminal.Interactive = false;
        await Assert.ThrowsAsync<CliException>(() => _commands.PublishAsync(Source, yes: false, Ct));
        Assert.Equal(2, (await _library.ReadAsync(Ct))!.Components.Count);

        await _commands.PublishAsync(Source, yes: true, Ct);
        Assert.Equal(2, _store.Objects.Count);
    }

    [Fact]
    public async Task Components_of_somebody_else_are_refused_until_their_key_is_trusted()
    {
        Add("docker");
        await _commands.PublishAsync(Source, yes: false, Ct);
        var other = new ComponentKeys(Path.Combine(_root, "other"));
        var reader = new ComponentLibrary(_store, other);

        var refused = await Assert.ThrowsAsync<CliException>(() => reader.ReadAsync(Ct));
        Assert.Contains("not signed with a key you trust", refused.Message, StringComparison.Ordinal);

        // Even of a private key only the public half is kept.
        var kept = other.Trust(Path.Combine(_root, "home", "component-key.pem"));
        Assert.DoesNotContain("PRIVATE", await File.ReadAllTextAsync(kept, Ct), StringComparison.Ordinal);
        Assert.NotNull(await reader.ReadAsync(Ct));
    }

    [Fact]
    public async Task Package_that_was_exchanged_is_refused()
    {
        Add("docker");
        await _commands.PublishAsync(Source, yes: false, Ct);
        var index = (await _library.ReadAsync(Ct))!;
        _store.Objects[_store.Objects.Keys.Single(k => k.EndsWith(".zip", StringComparison.Ordinal))] = "other"u8.ToArray();

        var refused = await Assert.ThrowsAsync<CliException>(() => _library.DownloadAsync(index.Components[0], Ct));

        Assert.Contains("not the one that was signed", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("My-Tool", "{}", "cannot be the name of a component")]
    [InlineData("tool", "[]", "cannot be read")]
    [InlineData("tool", """{ "descripton": "x" }""", "descripton")]
    [InlineData("tool", """{ "parameters": { "a b": {} } }""", "'a b' cannot be the name of a parameter")]
    [InlineData("tool", """{ "parameters": { "token": { "secret": true } } }""", "needs a setting")]
    [InlineData("tool", """{ "parameters": { "model": { "setting": "Agents::Model" } } }""", "is no path in the settings")]
    public async Task Component_with_a_mistake_is_not_published(string name, string definition, string problem)
    {
        Add(name, definition);

        var refused = await Assert.ThrowsAsync<CliException>(() => _commands.PublishAsync(Source, yes: true, Ct));

        Assert.Contains(problem, refused.Message, StringComparison.Ordinal);
        Assert.Empty(_store.Objects);
    }

    [Theory]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'/>", null)]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'>", "it is no SVG")]
    [InlineData("<html/>", "it is no SVG")]
    [InlineData("not xml", "it is no SVG")]
    [InlineData(null, "larger than 32 KB")]
    public async Task Icon_has_to_be_a_small_svg(string? svg, string? problem)
    {
        Add("tool");
        await File.WriteAllTextAsync(
            Path.Combine(Source, "tool", "icon.svg"),
            svg ?? $"<svg xmlns='http://www.w3.org/2000/svg'><!--{new string('x', 33 * 1024)}--></svg>",
            Ct);

        var refused = await Record.ExceptionAsync(() => _commands.PublishAsync(Source, yes: true, Ct));

        Assert.Equal(problem is null, refused is null);
        Assert.Contains(problem ?? "", refused?.Message ?? "", StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Needs", "Docker")]
    public async Task Object_store_of_nats_keeps_them()
    {
        await using var nats = new NatsServer();
        await nats.InitializeAsync();
        await using var store = new NatsComponentStore(new Uri(nats.Url), Path.Combine(Source, "no.key"));
        var library = new ComponentLibrary(store, _keys);
        Assert.Null(await library.ReadAsync(Ct));

        Add("docker");
        Add("gpu");
        await library.PublishAsync(ComponentPackage.ReadAll(Source), DateTimeOffset.UtcNow, _ => { }, Ct);
        Directory.Delete(Path.Combine(Source, "gpu"), recursive: true);
        await library.PublishAsync(ComponentPackage.ReadAll(Source), DateTimeOffset.UtcNow, _ => { }, Ct);

        var component = Assert.Single((await library.ReadAsync(Ct))!.Components);
        Assert.NotEmpty(await library.DownloadAsync(component, Ct));
        Assert.Equal(2, (await store.ListAsync(Ct)).Count);
    }

    private void Add(string name, string definition = "{}", params string[] scripts)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Source, name)).FullName;
        File.WriteAllText(Path.Combine(folder, "component.json"), definition);
        foreach (var script in scripts)
        {
            File.WriteAllText(Path.Combine(folder, script), "exit 0");
        }
    }
}

internal sealed class MemoryStore : IComponentStore
{
    public Dictionary<string, byte[]> Objects { get; } = [];

    public Task<byte[]?> ReadAsync(string name, CancellationToken cancellationToken) => Task.FromResult(Objects.GetValueOrDefault(name));

    public Task WriteAsync(string name, byte[] content, CancellationToken cancellationToken)
    {
        Objects[name] = content;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([.. Objects.Keys]);

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        Objects.Remove(name);
        return Task.CompletedTask;
    }
}
