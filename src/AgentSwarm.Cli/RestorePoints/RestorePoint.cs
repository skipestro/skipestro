using System.Text.Json;

namespace AgentSwarm.Cli.RestorePoints;

/// <summary>A worker as it was.</summary>
/// <param name="Version">The version it was at, which its machine keeps.</param>
/// <param name="Ran">Whether the master kept it running.</param>
internal sealed record SavedWorker(string Name, string Target, string Version, bool Ran);

/// <summary>A task as it was, to tell later which ones going back changes.</summary>
internal sealed record SavedTask(string Id, string Title, DateTimeOffset UpdatedAt);

/// <summary>How far a rollback has come. Each step can be repeated, so it goes on with the one after the last that was done.</summary>
internal enum RollbackStep
{
    Begun,
    MasterBack,
    WorkersBack,
}

/// <summary>A rollback under way.</summary>
/// <param name="Added">Workers there were none of at the restore point, by name with their targets.</param>
internal sealed record Rollback(string Id, RollbackStep Step, IReadOnlyDictionary<string, string> Added);

/// <summary>
/// The whole swarm at one moment. This is the person's part, with a copy of the command; the master's machine and those of the workers
/// have theirs under the same id.
/// </summary>
/// <param name="CommandFolder">Where the command is installed.</param>
/// <param name="Catalog">The master's catalog as JSON.</param>
internal sealed record RestorePoint(
    string Id,
    DateTimeOffset CreatedAt,
    string Version,
    string CommandFolder,
    IReadOnlyList<SavedWorker> Workers,
    IReadOnlyList<SavedTask> Tasks,
    string Catalog,
    Rollback? Rollback = null);

/// <summary>The one restore point there is, in a folder of this person: <c>point.json</c> and beside it the command, in a folder by the point's id.</summary>
internal sealed class RestorePointStore(string folder)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private string FilePath => Path.Combine(folder, "point.json");

    public string Folder => folder;

    public RestorePoint? Read()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<RestorePoint>(File.ReadAllBytes(FilePath), Json) : null;
        }
        catch (JsonException ex)
        {
            throw new CliException($"{FilePath} cannot be read: {ex.Message}");
        }
    }

    public void Write(RestorePoint point)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes($"{FilePath}.new", JsonSerializer.SerializeToUtf8Bytes(point, Json));
        File.Move($"{FilePath}.new", FilePath, overwrite: true);
    }

    public string CommandOf(string id) => Path.Combine(folder, id);

    /// <summary>Removes the commands of other restore points than this one.</summary>
    public void Prune(string id)
    {
        foreach (var other in Directory.GetDirectories(folder).Where(f => Path.GetFileName(f) != id))
        {
            Directory.Delete(other, recursive: true);
        }
    }

    public void Remove()
    {
        // First what says that there is one.
        File.Delete(FilePath);
        Directory.Delete(folder, recursive: true);
    }

    /// <summary>Keeps others from making or using a restore point until it is disposed.</summary>
    public IDisposable Lock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(folder))!);
        try
        {
            return new FileStream($"{folder}.lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            throw new CliException("Another command is at work on the restore point.");
        }
    }
}
