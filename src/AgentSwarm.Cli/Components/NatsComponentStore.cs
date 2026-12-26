using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.ObjectStore;
using NATS.Client.ObjectStore.Models;

namespace AgentSwarm.Cli.Components;

/// <summary>The bucket <c>agentswarm-components</c> in the object store of the master's NATS.</summary>
internal sealed class NatsComponentStore(Uri address) : IComponentStore, IAsyncDisposable
{
    private const string Bucket = "agentswarm-components";

    private readonly NatsConnection _connection = new(new NatsOpts { Url = address.ToString(), Name = "agentswarm" });

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    public Task<byte[]?> ReadAsync(string name, CancellationToken cancellationToken) =>
        AskAsync<byte[]?>(async context =>
        {
            try
            {
                var store = await context.GetObjectStoreAsync(Bucket, cancellationToken);
                return await store.GetBytesAsync(name, cancellationToken);
            }
            catch (Exception ex) when (ex is NatsObjNotFoundException or NatsJSApiException { Error.Code: 404 })
            {
                return null;
            }
        });

    public Task WriteAsync(string name, byte[] content, CancellationToken cancellationToken) =>
        AskAsync(async context =>
        {
            var store = await context.CreateObjectStoreAsync(new NatsObjConfig(Bucket), cancellationToken);
            using var stream = new MemoryStream(content);
            return await store.PutAsync(new ObjectMetadata { Name = name }, stream, cancellationToken: cancellationToken);
        });

    /// <summary>To be called only once something is there: the client waits forever for the list of an empty store.</summary>
    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<string>>(async context =>
        {
            var store = await context.GetObjectStoreAsync(Bucket, cancellationToken);
            var names = new List<string>();
            await foreach (var item in store.ListAsync(cancellationToken: cancellationToken))
            {
                names.Add(item.Name);
            }

            return names;
        });

    public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
        AskAsync(async context =>
        {
            await (await context.GetObjectStoreAsync(Bucket, cancellationToken)).DeleteAsync(name, cancellationToken);
            return true;
        });

    private async Task<T> AskAsync<T>(Func<NatsObjContext, Task<T>> ask)
    {
        try
        {
            return await ask(new NatsObjContext(new NatsJSContext(_connection)));
        }
        catch (NatsException ex)
        {
            throw new CliException($"NATS at {address} did not do what was asked: {ex.Message}");
        }
    }
}
