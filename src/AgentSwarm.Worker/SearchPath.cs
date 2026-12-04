namespace AgentSwarm.Worker;

/// <summary>
/// The PATH for the processes the worker starts. A Windows service keeps the environment it was started with,
/// so programs that a repository hook installs later would stay out of sight of the agent; the machine's and
/// the user's PATH are therefore read again for every process and added to the worker's own.
/// </summary>
internal static class SearchPath
{
    /// <summary>The worker's PATH followed by the folders the machine's and the user's PATH have added since.</summary>
    public static string Current() =>
        Merge(
            Environment.GetEnvironmentVariable("PATH"),
            OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) : null,
            OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) : null);

    /// <summary>Joins the paths in order, each folder once, comparing them as the platform does.</summary>
    public static string Merge(params string?[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var folders = new List<string>();
        foreach (var path in paths)
        {
            foreach (var folder in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (seen.Add(folder.TrimEnd(Path.DirectorySeparatorChar)))
                {
                    folders.Add(folder);
                }
            }
        }

        return string.Join(Path.PathSeparator, folders);
    }
}
