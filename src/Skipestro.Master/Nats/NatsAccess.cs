using System.Text;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Messaging.Nats;
using Skipestro.Messaging.Releases;

namespace Skipestro.Master.Nats;

/// <summary>A worker NATS is to let in, by the public half of its key.</summary>
public sealed record NatsWorker(string Id, string PublicKey);

/// <summary>
/// Who NATS lets in and what each may do there, as the file its configuration includes. Without <see cref="NatsAccessOptions.File"/> the
/// server is taken to let everybody in, and the master itself comes without a key.
/// </summary>
public sealed class NatsAccess(IOptions<MasterOptions> options)
{
    /// <summary>The argument that makes the file and the keys in it before NATS first starts with them.</summary>
    public const string Command = "nats-access";

    /// <summary>The object store of the components workers can be equipped with, which <c>skipestro components</c> writes.</summary>
    private const string ComponentsBucket = "skipestro-components";

    private readonly NatsAccessOptions _options = options.Value.NatsAccess;
    private readonly string _data = Path.GetDirectoryName(Path.GetFullPath(options.Value.DatabasePath))!;

    public bool IsManaged => !string.IsNullOrWhiteSpace(_options.File);

    /// <summary>The master's own key, or null where NATS asks for none.</summary>
    public NatsKey? Master => IsManaged ? NatsKey.Load(Path.Combine(_data, "nats-master.key")) : null;

    /// <summary>The key that has the server read the file again, and may do nothing with the swarm's messages.</summary>
    public NatsKey System => NatsKey.Load(Path.Combine(_data, "nats-system.key"));

    private NatsKey Components => NatsKey.Load(_options.ComponentsKeyPath ?? Path.Combine(_data, "nats-components.key"));

    /// <summary>
    /// Has a file there that lets the master in, which writes the workers into it once it runs. One that does already stays, so that
    /// nobody is locked out until then.
    /// </summary>
    public void Prepare()
    {
        if (!IsManaged)
        {
            throw new InvalidOperationException($"{MasterOptions.Section}:{nameof(MasterOptions.NatsAccess)}:{nameof(NatsAccessOptions.File)} is not set.");
        }

        var there = File.Exists(_options.File) ? File.ReadAllText(_options.File) : "";
        if (!new[] { Master!, System, Components }.All(key => there.Contains(key.PublicKey, StringComparison.Ordinal)))
        {
            Write([]);
        }
    }

    public void Write(IReadOnlyList<NatsWorker> workers)
    {
        var path = Path.GetFullPath(_options.File!);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // The server may read it at any moment.
        var unfinished = path + ".new";
        File.WriteAllText(unfinished, Render(workers));
        File.Move(unfinished, path, overwrite: true);
    }

    private string Render(IReadOnlyList<NatsWorker> workers)
    {
        ArgumentNullException.ThrowIfNull(workers);
        var (master, system, components) = (Master!, System, Components);

        // The swarm's streams belong to the account everybody is in who is not said to be in another, so it is not named here.
        var text = new StringBuilder(
            $$"""
            # Written by the Skipestro master, which has the server read it again whenever it changes.
            system_account: SYS
            accounts { SYS { users: [ { nkey: {{system.PublicKey}} } ] } }
            authorization {
              users: [
                # The master.
                { nkey: {{master.PublicKey}} }

            """.ReplaceLineEndings("\n"));
        Append(text, "The skipestro command, for the components.", components.PublicKey, PublishedByComponents(), "_INBOX.components.>");

        // The server takes no file that names a key twice, and would then not start.
        string[] own = [master.PublicKey, system.PublicKey, components.PublicKey];
        foreach (var worker in workers.Where(w => !own.Contains(w.PublicKey)).DistinctBy(w => w.PublicKey))
        {
            Append(text, $"The worker {worker.Id}.", worker.PublicKey, PublishedBy(worker.Id), $"{Subjects.WorkerInbox(worker.Id)}.>");
        }

        return text.Append("  ]\n}\n").ToString();
    }

    private static void Append(StringBuilder text, string who, string key, IEnumerable<string> publish, string subscribe)
    {
        var subjects = string.Join(", ", publish.Select(s => $"\"{s}\""));
        text.Append("    # ").Append(who).Append('\n')
            .Append("    { nkey: ").Append(key).Append(", permissions: { publish: [").Append(subjects).Append("], subscribe: [\"").Append(subscribe).Append("\"] } }\n");
    }

    /// <summary>Its own messages, its own commands, and the releases it brings itself up to date with.</summary>
    private static IEnumerable<string> PublishedBy(string id)
    {
        var consumer = $"{Subjects.CommandsStream}.{StreamTopology.WorkerConsumer(id)}";
        return
        [
            Subjects.AllEventsOf(id),
            Subjects.WorkerHeartbeat(id),
            Subjects.WorkerDraft(id),
            Subjects.Registration(id),
            Subjects.Check(id),
            Subjects.GitSignIn(id),
            $"$JS.API.CONSUMER.INFO.{consumer}",
            $"$JS.API.CONSUMER.MSG.NEXT.{consumer}",
            $"$JS.ACK.{consumer}.>",
            .. Reading(ReleaseStore.Bucket),
        ];
    }

    private static IEnumerable<string> PublishedByComponents() =>
    [
        .. Reading(ComponentsBucket),
        $"$JS.API.STREAM.CREATE.OBJ_{ComponentsBucket}",
        $"$JS.API.STREAM.UPDATE.OBJ_{ComponentsBucket}",
        $"$JS.API.STREAM.PURGE.OBJ_{ComponentsBucket}",
        $"$O.{ComponentsBucket}.>",
    ];

    /// <summary>What a client asks the server for to read an object: the stream, its last message on a subject, and the chunks through a consumer.</summary>
    private static IEnumerable<string> Reading(string bucket) =>
    [
        $"$JS.API.STREAM.INFO.OBJ_{bucket}",
        $"$JS.API.STREAM.MSG.GET.OBJ_{bucket}",
        $"$JS.API.DIRECT.GET.OBJ_{bucket}.>",
        $"$JS.API.CONSUMER.CREATE.OBJ_{bucket}.>",
        $"$JS.API.CONSUMER.INFO.OBJ_{bucket}.>",
        $"$JS.API.CONSUMER.MSG.NEXT.OBJ_{bucket}.>",
        $"$JS.API.CONSUMER.DELETE.OBJ_{bucket}.>",
        // Word that it keeps up, for which the server waits in the midst of a large object.
        $"$JS.FC.OBJ_{bucket}.>",
    ];
}
