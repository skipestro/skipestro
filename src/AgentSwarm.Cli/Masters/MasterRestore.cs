using AgentSwarm.Cli.Upgrades;

namespace AgentSwarm.Cli.Masters;

/// <summary>
/// The master's part of a restore point: its program, its database and its settings, in a folder only administrators write to, as the
/// program is later run as a service. Done with an administrator's rights.
/// </summary>
/// <param name="messages">Makes the way to NATS from the master's settings: its address and the file of the master's key.</param>
/// <param name="report">Tells the person how far it has come.</param>
internal sealed class MasterRestore(
    MasterPlace place, IMasterService service, IInstallScript script, Func<string, string, ISwarmMessages> messages, Action<string> report)
{
    /// <summary>How long the messages under way are waited for.</summary>
    internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(30);

    private string Points => Path.Combine(place.DataRoot, "Master", "restore-point");

    /// <summary>
    /// Keeps the master as it is now, in place of an earlier restore point. The workers are closed. The master runs again afterwards.
    /// </summary>
    public async Task SaveAsync(string id)
    {
        var point = PointOf(id);
        var database = place.Database ?? throw new CliException("The master has no database yet.");
        CheckSpace(database);
        var swarm = Messages(database);
        for (var waited = TimeSpan.Zero; await swarm.WaitingAsync() is not null && waited < Patience; waited += TimeSpan.FromSeconds(1))
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        report("Closing the master.");
        try
        {
            service.Stop();

            // Only now can no more be sent. A message that the one side has sent and the other not taken would be in neither database.
            if (await swarm.WaitingAsync() is { } waiting)
            {
                throw new CliException($"NATS still has messages for '{waiting}', so there is no restore point. Try again once they are taken.");
            }

            report("Keeping the master's program and database.");
            var partial = $"{point}.partial";
            Remove(partial);
            ProgramFolder.Copy(place.Folder, Path.Combine(partial, "program"));
            DatabaseFiles.Save(database, Path.Combine(partial, "data"));
            File.Copy(place.Settings, Path.Combine(partial, "appsettings.json"));

            // Whole once it has its name.
            Remove(point);
            Directory.Move(partial, point);
            foreach (var other in Directory.GetDirectories(Points).Where(f => Path.GetFileName(f) != id))
            {
                Remove(other);
            }
        }
        finally
        {
            service.Start();
        }
    }

    /// <summary>Puts the master back as it was. The workers are closed. Safe to repeat for one rollback.</summary>
    /// <param name="rollback">The rollback's id: the present database is put aside once for each.</param>
    /// <param name="user">Who may use the master, besides those let in before.</param>
    public async Task RestoreAsync(string id, string rollback, string user)
    {
        var point = PointOf(id);
        if (!Directory.Exists(point))
        {
            throw new CliException($"The master's part of the restore point is not in {point} any more. Nothing was changed.");
        }

        // The file may be missing, if a try before was cut short.
        var database = place.Setting("Master:DatabasePath") ?? throw new CliException($"{place.Settings} names no database. Nothing was changed.");
        var swarm = Messages(database);
        _ = await swarm.WaitingAsync();

        report("Closing the master.");
        // One that crashes is started again by Windows. The script lifts this.
        service.Stop(keepDown: true);

        // The databases from before know nothing of these messages, and count theirs from where they were.
        await swarm.RemoveAsync();

        report("Putting the master's program and database back.");
        var undone = Path.Combine(Points, $"undone-{CheckId(rollback)}");
        if (!Directory.Exists(undone))
        {
            foreach (var other in Directory.GetDirectories(Points, "undone-*"))
            {
                Remove(other);
            }

            DatabaseFiles.Save(database, $"{undone}.partial");
            Directory.Move($"{undone}.partial", undone);
        }

        DatabaseFiles.Restore(database, Path.Combine(point, "data"));
        File.Copy(Path.Combine(point, "appsettings.json"), place.Settings, overwrite: true);

        // The script of the version that goes back too, so that NATS, the services and the rights are again as it wants them.
        await MasterInstallation.StageAsync(place, staging =>
            script.RunAsync(staging, ["-Source", Path.Combine(point, "program"), "-User", user], report));
    }

    public void Remove()
    {
        if (Directory.Exists(Points))
        {
            Remove(Points);
        }
    }

    private ISwarmMessages Messages(string database) => messages(
        place.Setting("Master:NatsUrl") ?? "nats://127.0.0.1:4222", Path.Combine(Path.GetDirectoryName(database)!, "nats-master.key"));

    private string PointOf(string id) => Path.Combine(Points, CheckId(id));

    // It becomes the name of a folder.
    private static string CheckId(string id) =>
        Guid.TryParseExact(id, "N", out _) ? id : throw new CliException($"'{id}' is not the id of a restore point.");

    private void CheckSpace(string database)
    {
        var needed = new DirectoryInfo(place.Folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) + new FileInfo(database).Length;
        var free = new DriveInfo(Path.GetFullPath(place.DataRoot)).AvailableFreeSpace;
        if (free < needed)
        {
            throw new CliException($"A restore point takes {needed >> 20} MB in {place.DataRoot}, and {free >> 20} MB are free.");
        }
    }

    private static void Remove(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
