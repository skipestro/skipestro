using System.Text.Json;

namespace AgentSwarm.Worker.Updates;

/// <summary>
/// The worker's side of <c>start.ps1</c>, which starts one of the versions beside each other in <c>versions</c>. They talk
/// through files in the installation's folder:
/// <list type="bullet">
/// <item><c>next</c>: the version to try, written by the worker before it ends with <see cref="UpdateExitCode"/>.</item>
/// <item><c>trial</c>: there while a version is tried; the script goes back to the last one, with its database, unless</item>
/// <item><c>accepted</c> appears, which the worker writes once the master has taken it in, before it does anything else.</item>
/// <item><c>failed.json</c>: the version that was tried in vain, for the master to hear of.</item>
/// </list>
/// </summary>
public sealed class Launcher(string root)
{
    /// <summary>Names the installation's folder to a worker that was started by the script.</summary>
    public const string Variable = "AGENTSWARM_LAUNCHER";

    /// <summary>Asks the script to start the version in <c>next</c>.</summary>
    public const int UpdateExitCode = 75;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Versions { get; } = Path.Combine(root, "versions");

    public bool IsTrial => File.Exists(Path.Combine(root, "trial"));

    public static Launcher? FromEnvironment() =>
        Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } root ? new Launcher(root) : null;

    public void Accept() => File.WriteAllText(Path.Combine(root, "accepted"), "");

    public void SetNext(string version) => File.WriteAllText(Path.Combine(root, "next"), version);

    public FailedUpdate? ReadFailure()
    {
        var path = Path.Combine(root, "failed.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<FailedUpdate>(File.ReadAllText(path), Json) : null;
    }
}

/// <summary>A version that was tried and given up.</summary>
public sealed record FailedUpdate(string Version, DateTimeOffset At, string Error);
