using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.ObjectStore;
using NATS.Client.ObjectStore.Models;

namespace AgentSwarm.Messaging.Releases;

/// <summary>
/// Hands releases from the master to the workers through NATS, which every worker reaches anyway. The objects of a
/// release are named <c>&lt;version&gt;/&lt;file&gt;</c>.
/// </summary>
public sealed class ReleaseStore(INatsJSContext jetStream)
{
    private const string Bucket = "agentswarm-releases";

    /// <summary>Puts the files there, the manifest last, and takes those of other versions out.</summary>
    public async Task PublishAsync(string version, string folder, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        var store = await new NatsObjContext(jetStream).CreateObjectStoreAsync(new NatsObjConfig(Bucket), cancellationToken);
        foreach (var name in files)
        {
            await using var file = File.OpenRead(Path.Combine(folder, name));
            await store.PutAsync(new ObjectMetadata { Name = $"{version}/{name}" }, file, leaveOpen: true, cancellationToken);
        }

        // Only now that something is there: the client waits forever for the list of an empty store.
        var there = new List<string>();
        await foreach (var item in store.ListAsync(cancellationToken: cancellationToken))
        {
            there.Add(item.Name);
        }

        foreach (var old in there.Where(name => !name.StartsWith($"{version}/", StringComparison.Ordinal)))
        {
            await store.DeleteAsync(old, cancellationToken);
        }
    }

    public async Task DownloadAsync(string version, string file, string path, CancellationToken cancellationToken)
    {
        var store = await new NatsObjContext(jetStream).GetObjectStoreAsync(Bucket, cancellationToken);
        await using var target = File.Create(path);
        await store.GetAsync($"{version}/{file}", target, leaveOpen: true, cancellationToken);
    }
}
