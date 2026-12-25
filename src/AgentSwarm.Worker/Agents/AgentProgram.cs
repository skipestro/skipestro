namespace AgentSwarm.Worker.Agents;

/// <summary>Looks for an agent's program the way it will be started: by its path, or by its name on the PATH.</summary>
internal static class AgentProgram
{
    /// <summary>What is wrong if the program is not there; null if it is.</summary>
    public static string? Missing(string command)
    {
        if (Path.IsPathRooted(command))
        {
            return File.Exists(command) ? null : $"its program {command} does not exist";
        }

        return Find(command) is null ? $"its program {command} is not on the PATH" : null;
    }

    /// <summary>The file a program's name stands for on the PATH; null if there is none.</summary>
    public static string? Find(string name)
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] names = OperatingSystem.IsWindows() ? [name, name + ".exe"] : [name];
        return folders.SelectMany(folder => names.Select(n => Path.Combine(folder, n))).FirstOrDefault(File.Exists);
    }
}
