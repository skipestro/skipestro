using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.ObjectStore;
using NATS.Client.ObjectStore.Models;
using NATS.NKeys;

namespace AgentSwarm.Cli.Components;

/// <summary>The bucket <c>agentswarm-components</c> in the object store of the master's NATS.</summary>
internal sealed class NatsComponentStore(Uri address, string keyPath) : IComponentStore, IAsyncDisposable
{
    private const string Bucket = "agentswarm-components";

    private NatsConnection? _connection;

    public ValueTask DisposeAsync() => _connection?.DisposeAsync() ?? ValueTask.CompletedTask;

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

    /// <summary>Tries more than once: NATS refuses a good key too while it reads anew who may connect, as when a worker was just added.</summary>
    private static async Task OpenAsync(NatsConnection connection)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await connection.ConnectAsync();
                return;
            }
            catch (NatsException) when (attempt < 4)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300));
            }
        }
    }

    private NatsConnection Connect()
    {
        var options = new NatsOpts { Url = address.ToString(), Name = "agentswarm", InboxPrefix = "_INBOX.components" };
        try
        {
            var seed = File.ReadAllText(keyPath).Trim();
            using var pair = KeyPair.FromSeed(seed);
            return new NatsConnection(options with { AuthOpts = new NatsAuthOpts { NKey = pair.GetPublicKey(), Seed = seed } });
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // A server that asks for no key, or else says so.
            return new NatsConnection(options);
        }
        catch (UnauthorizedAccessException)
        {
            throw new CliException($"You may not read the key for NATS, {keyPath}: have an administrator run agentswarm master install --user {Environment.UserName}.");
        }
    }

    private async Task<T> AskAsync<T>(Func<NatsObjContext, Task<T>> ask)
    {
        _connection ??= Connect();
        try
        {
            await OpenAsync(_connection);
            return await ask(new NatsObjContext(new NatsJSContext(_connection)));
        }
        catch (NatsException ex)
        {
            throw new CliException($"NATS at {address} did not do what was asked: {ex.GetBaseException().Message}");
        }
    }
}
