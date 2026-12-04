namespace AgentSwarm.Worker;

/// <summary>
/// The worker's PATH, which it starts git, hooks and the sidecar from. A Windows service keeps the environment
/// it was started with, which for a service is the machine's as it was at boot, so programs installed since
/// (by the installer or by a repository hook) would stay out of sight; the machine's and the user's PATH are
/// therefore read again before every task and added to the worker's own.
/// </summary>
internal static class SearchPath
{
    /// <summary>Adds what the machine's and the user's PATH have gained to this process's PATH.</summary>
    public static void Refresh() => Environment.SetEnvironmentVariable("PATH", Current());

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
