using System.Text.Json;

namespace AgentSwarm.Cli.RestorePoints;

/// <summary>What a worker's machine has, as far as a restore point needs it.</summary>
/// <param name="HasVersion">Whether the version asked for is installed.</param>
/// <param name="HasPoint">Whether its part of the restore point is there.</param>
/// <param name="Free">Bytes free on the worker's disk.</param>
/// <param name="Needed">Bytes its part of a restore point takes.</param>
internal sealed record WorkerSpot(string WorkerId, bool Running, bool HasVersion, bool HasPoint, long Free, long Needed);

/// <summary>
/// The workers' parts of a restore point, by <c>worker-restore.ps1</c> over the ssh of the person at the terminal. Not by the master's
/// key and <c>control.ps1</c>: going back has to work with a master that does not start, and with workers of any version.
/// </summary>
internal sealed class WorkerRestore(IPrograms programs, ITerminal terminal)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly RemoteScript _script = new(programs, terminal, "worker-restore.ps1");

    /// <summary>Changes nothing.</summary>
    public async Task<WorkerSpot> InspectAsync(string target, string? id, string? version, CancellationToken cancellationToken) =>
        (await AskAsync(target, new { action = "inspect", id, version }, cancellationToken)).Deserialize<WorkerSpot>(Json)!;

    /// <summary>Closes the worker, if it runs, past the master.</summary>
    public Task StopAsync(string target, CancellationToken cancellationToken) => AskAsync(target, new { action = "stop" }, cancellationToken);

    /// <summary>Keeps the version and the database of a closed worker.</summary>
    public Task SaveAsync(string target, string id, string version, CancellationToken cancellationToken) =>
        AskAsync(target, new { action = "save", id, version }, cancellationToken);

    /// <summary>Puts them back. Safe to repeat for one rollback.</summary>
    public Task RestoreAsync(string target, string id, string rollback, CancellationToken cancellationToken) =>
        AskAsync(target, new { action = "restore", id, rollback }, cancellationToken);

    /// <summary>Puts the database of a worker aside that there was none of at the restore point.</summary>
    public Task ResetAsync(string target, string rollback, CancellationToken cancellationToken) =>
        AskAsync(target, new { action = "reset", rollback }, cancellationToken);

    /// <summary>Removes what is kept but for one restore point, or all of it.</summary>
    public Task PruneAsync(string target, string? id, CancellationToken cancellationToken) =>
        AskAsync(target, new { action = "prune", id }, cancellationToken);

    private async Task<JsonElement> AskAsync(string target, object request, CancellationToken cancellationToken)
    {
        var told = await _script.AskAsync(target, request, batch: true, cancellationToken);
        return told.TryGetProperty("error", out var error) ? throw new CliException($"{target}: {error.GetString()}.") : told;
    }
}
