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
    public static IServiceCollection AddSwarmMessaging(
        this IServiceCollection services,
        string nodeId,
        string databasePath,
        string natsUrl,
        IEnumerable<Migration> migrations)
    {
        ArgumentNullException.ThrowIfNull(services);
        var allMigrations = new List<Migration> { MessagingSchema.Migration };
        allMigrations.AddRange(migrations);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SqliteDatabase(databasePath));
        services.AddHostedService(sp => new DatabaseInitializer(sp.GetRequiredService<SqliteDatabase>(), allMigrations));

        services.AddSingleton(sp => new Outbox(nodeId, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<Inbox>();
        services.AddSingleton<InboxProcessor>();

        services.AddSingleton(_ => new NatsConnection(new NatsOpts { Url = natsUrl, Name = nodeId }));
        services.AddSingleton<INatsConnection>(sp => sp.GetRequiredService<NatsConnection>());
        services.AddSingleton<INatsJSContext>(sp => new NatsJSContext(sp.GetRequiredService<NatsConnection>()));
        services.AddSingleton<IMessagePublisher, NatsPublisher>();
        services.AddHostedService<OutboxRelay>();
        services.TryAddSingleton(ReleaseTrust.BuiltIn);
        services.AddSingleton<ReleaseStore>();
        return services;
    }

    /// <summary>Applies the node's migrations before any other hosted service starts.</summary>
    private sealed class DatabaseInitializer(SqliteDatabase database, IReadOnlyList<Migration> migrations) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) =>
            SchemaMigrator.MigrateAsync(database, migrations, cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
