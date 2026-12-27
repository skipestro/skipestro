namespace AgentSwarm.Cli.Upgrades;

/// <summary>
/// The folder this command runs from. Windows neither overwrites the files of a running program nor renames their folder, but it
/// renames the files themselves, so they are moved aside one by one and removed by a later run.
/// </summary>
internal sealed class ProgramFolder(string path)
{
    private readonly string _path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>Where the next version is to be put together: beside this one, since files move only within a volume.</summary>
    public string Next => $"{_path}.new";

    /// <summary>Keeps others from replacing the folder until it is disposed.</summary>
    public IDisposable Lock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        try
        {
            return new FileStream($"{_path}.lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            throw new CliException($"Another command is replacing {_path} already.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new CliException($"You may not change {_path}. Install the command for yourself with deploy/install-cli.ps1.");
        }
    }

    /// <summary>Puts a copy of a folder into <see cref="Next"/>.</summary>
    public void Fill(string source)
    {
        if (Directory.Exists(Next))
        {
            Directory.Delete(Next, recursive: true);
        }

        Copy(source, Next);
    }

    public static void Copy(string source, string target)
    {
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
    }

    /// <summary>Puts what is in <see cref="Next"/> in place of the folder's files, or leaves all as it was.</summary>
    public void Replace()
    {
        RemoveOld();
        var old = $"{_path}.old-{Guid.NewGuid():n}";
        var moved = new List<(string From, string To)>();
        try
        {
            Directory.CreateDirectory(_path);
            MoveFiles(_path, old, moved);
            MoveFiles(Next, _path, moved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var (from, to) in Enumerable.Reverse(moved))
            {
                File.Move(to, from);
            }

            throw new CliException($"{_path} was left as it was: {ex.Message}");
        }

        Remove(Next);
        RemoveEmpty(_path);
        RemoveOld();
    }

    private static void MoveFiles(string source, string target, List<(string From, string To)> moved)
    {
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(file, to);
            moved.Add((file, to));
        }
    }

    private static void RemoveEmpty(string folder)
    {
        foreach (var inner in Directory.GetDirectories(folder))
        {
            RemoveEmpty(inner);
            if (!Directory.EnumerateFileSystemEntries(inner).Any())
            {
                Remove(inner);
            }
        }
    }

    private void RemoveOld()
    {
        foreach (var old in Directory.GetDirectories(Path.GetDirectoryName(_path)!, $"{Path.GetFileName(_path)}.old-*"))
        {
            Remove(old);
        }
    }

    // A program that still runs keeps its files; the next run finds them.
    private static void Remove(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
