using System.Text.Json;

namespace AgentSwarm.Cli.Components;

/// <summary>A component that is published, by the hash of its package.</summary>
/// <param name="Prepares">Whether an administrator has something to run before it can be installed.</param>
internal sealed record PublishedComponent(string Name, string Sha256, ComponentDefinition Definition, bool Prepares = false)
{
    /// <summary>What its scripts get: the values given, defaults for the others, and no secrets.</summary>
    public IReadOnlyDictionary<string, string> ParametersWith(IReadOnlyDictionary<string, string> given) =>
        Definition.AllParameters
            .Where(p => !p.Value.Secret)
            .Select(p => (p.Key, Value: given.GetValueOrDefault(p.Key) is { Length: > 0 } value ? value : p.Value.Default))
            .Where(p => p.Value is not null)
            .ToDictionary(p => p.Key, p => p.Value!);
}

/// <summary>Everything that is published at a time.</summary>
internal sealed record ComponentIndex(DateTimeOffset PublishedAt, IReadOnlyList<PublishedComponent> Components)
{
    public PublishedComponent? Find(string name) => Components.FirstOrDefault(c => c.Name == name);
}

/// <summary>Where published components lie, by name; anything that writes there can provide them.</summary>
internal interface IComponentStore
{
    /// <summary>What is there under a name; null if nothing is.</summary>
    Task<byte[]?> ReadAsync(string name, CancellationToken cancellationToken);

    Task WriteAsync(string name, byte[] content, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken);

    Task DeleteAsync(string name, CancellationToken cancellationToken);
}

/// <summary>
/// The published components: <c>index.json</c> with its signature, and a package per component as
/// <c>&lt;name&gt;/&lt;hash&gt;.zip</c>. The index names every package by its hash, so its signature holds for all of them.
/// </summary>
internal sealed class ComponentLibrary(IComponentStore store, ComponentKeys keys)
{
    private const string IndexName = "index.json";

    /// <summary>What is published; null if nothing is.</summary>
    public async Task<ComponentIndex?> ReadAsync(CancellationToken cancellationToken)
    {
        if (await store.ReadAsync(IndexName, cancellationToken) is not { } content)
        {
            return null;
        }

        try
        {
            var signed = JsonSerializer.Deserialize<SignedIndex>(content, ComponentJson.Options);
            if (signed is not { Index: not null, Signature: not null } || !keys.Verify(signed.Index, signed.Signature))
            {
                throw new CliException(
                    "The published components are not signed with a key you trust. If you know who published them, trust their public key with "
                    + "'agentswarm components trust <file>'; if they should be yours, publish them again.");
            }

            return JsonSerializer.Deserialize<ComponentIndex>(signed.Index, ComponentJson.Options) is { Components: not null } index
                ? index
                : throw new CliException("The list of published components is empty.");
        }
        catch (JsonException ex)
        {
            throw new CliException($"The list of published components cannot be read: {ex.Message}");
        }
    }

    public async Task<byte[]> DownloadAsync(PublishedComponent component, CancellationToken cancellationToken)
    {
        var content = await store.ReadAsync(PackageName(component), cancellationToken)
            ?? throw new CliException($"The package of '{component.Name}' is gone: the components were published anew. Run this again.");
        return ComponentPackage.Hash(content) == component.Sha256
            ? content
            : throw new CliException($"The package of '{component.Name}' is not the one that was signed.");
    }

    /// <summary>Puts these components in place of all that are published.</summary>
    /// <param name="keyMade">Called with the file of the key if there was none to sign with.</param>
    public async Task PublishAsync(IReadOnlyList<ComponentPackage> packages, DateTimeOffset now, Action<string> keyMade, CancellationToken cancellationToken)
    {
        var index = JsonSerializer.SerializeToUtf8Bytes(new ComponentIndex(now, packages.Select(p => p.Component).ToList()), ComponentJson.Options);
        var signed = new SignedIndex(index, keys.Sign(index, keyMade));
        foreach (var package in packages)
        {
            await store.WriteAsync(PackageName(package.Component), package.Content, cancellationToken);
        }

        // After the packages it names, and before those of the last one go.
        await store.WriteAsync(IndexName, JsonSerializer.SerializeToUtf8Bytes(signed, ComponentJson.Options), cancellationToken);
        var current = packages.Select(p => PackageName(p.Component)).Append(IndexName).ToHashSet(StringComparer.Ordinal);
        foreach (var old in (await store.ListAsync(cancellationToken)).Where(name => !current.Contains(name)))
        {
            await store.DeleteAsync(old, cancellationToken);
        }
    }

    private static string PackageName(PublishedComponent component) => $"{component.Name}/{component.Sha256}.zip";

    // In one object, so that nobody reads the index of one time with the signature of another.
    private sealed record SignedIndex(byte[] Index, byte[] Signature);
}
