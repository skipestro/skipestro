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

        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] names = OperatingSystem.IsWindows() ? [command, command + ".exe"] : [command];
        return folders.Any(folder => names.Any(name => File.Exists(Path.Combine(folder, name)))) ? null : $"its program {command} is not on the PATH";
    }
}
