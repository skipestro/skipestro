using AgentSwarm.Messaging.Nats;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSwarm.Messaging;

/// <summary>Registers what a node needs to exchange messages reliably.</summary>
public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Adds the node's database (migrated on start-up), outbox, inbox, outbox relay and
    /// the NATS connection.
    /// </summary>
    /// <param name="connect">What the node's connection to NATS has besides its address and name; asked once it is first needed.</param>
    /// <param name="migrated">Called with the migrated database before anything else of the node starts.</param>
    public static IServiceCollection AddSwarmMessaging(
        this IServiceCollection services,
        string nodeId,
        string databasePath,
        string natsUrl,
        IEnumerable<Migration> migrations,
        Func<SqliteDatabase, CancellationToken, Task>? migrated = null,
        Func<NatsOpts, NatsOpts>? connect = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var allMigrations = new List<Migration> { MessagingSchema.Migration };
        allMigrations.AddRange(migrations);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SqliteDatabase(databasePath));
        services.AddHostedService(sp => new DatabaseInitializer(sp.GetRequiredService<SqliteDatabase>(), allMigrations, migrated));

        services.AddSingleton(sp => new Outbox(nodeId, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<Inbox>();
        services.AddSingleton<InboxProcessor>();

        services.AddSingleton(_ =>
        {
            var connection = new NatsOpts { Url = natsUrl, Name = nodeId };
            return new NatsConnection(connect?.Invoke(connection) ?? connection);
        });
        services.AddSingleton<INatsConnection>(sp => sp.GetRequiredService<NatsConnection>());
        services.AddSingleton<INatsJSContext>(sp => new NatsJSContext(sp.GetRequiredService<NatsConnection>()));
        services.AddSingleton<IMessagePublisher, NatsPublisher>();
        services.AddHostedService<OutboxRelay>();
        services.TryAddSingleton(ReleaseTrust.BuiltIn);
        services.AddSingleton<ReleaseStore>();
        return services;
    }
}

/// <summary>Applies the node's migrations before any other hosted service starts.</summary>
public sealed class DatabaseInitializer(
    SqliteDatabase database, IReadOnlyList<Migration> migrations, Func<SqliteDatabase, CancellationToken, Task>? migrated = null) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await SchemaMigrator.MigrateAsync(database, migrations, cancellationToken);
        if (migrated is not null)
        {
            await migrated(database, cancellationToken);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
