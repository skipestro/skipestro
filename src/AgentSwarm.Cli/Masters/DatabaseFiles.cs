namespace AgentSwarm.Cli.Masters;

/// <summary>Copies of the master's database. The master is off, so its files are at rest; SQLite may have left a log beside the database.</summary>
internal static class DatabaseFiles
{
    private static readonly string[] Suffixes = ["", "-wal", "-shm"];

    public static void Save(string database, string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (var suffix in Suffixes)
        {
            if (File.Exists(database + suffix))
            {
                File.Copy(database + suffix, Path.Combine(folder, Path.GetFileName(database) + suffix));
            }
        }
    }

    public static void Restore(string database, string folder)
    {
        foreach (var suffix in Suffixes)
        {
            File.Delete(database + suffix);
            var saved = Path.Combine(folder, Path.GetFileName(database) + suffix);
            if (File.Exists(saved))
            {
                File.Copy(saved, database + suffix);
            }
        }
    }
}
