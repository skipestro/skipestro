using System.Text.Json;

namespace AgentSwarm.Messaging.Releases;

/// <summary>
/// How far the updater has come with the master's version, which it alone writes down: the master is off in between. Whether it
/// is still at it is for its service to say, since one that was cut short writes nothing more.
/// </summary>
/// <param name="Error">Why it failed, once it has.</param>
public sealed record UpdaterStatus(string Version, string Step, string? Error, DateTimeOffset At)
{
    /// <summary>Name of the updater's Windows service, which the installer lets the master start.</summary>
    public const string ServiceName = "AgentSwarm-Updater";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The status written last, or null.</summary>
    public static UpdaterStatus? Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<UpdaterStatus>(File.ReadAllBytes(path), Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Write(string path)
    {
        // Whole at once, as the master may be reading.
        File.WriteAllBytes($"{path}.new", JsonSerializer.SerializeToUtf8Bytes(this, Json));
        File.Move($"{path}.new", path, overwrite: true);
    }
}
