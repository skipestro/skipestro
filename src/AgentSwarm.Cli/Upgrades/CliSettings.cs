using System.Text.Json;

namespace AgentSwarm.Cli.Upgrades;

/// <summary>What the command remembers for this person, in <c>~/.agentswarm/cli.json</c>.</summary>
internal sealed class CliSettings(string folder)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private string FilePath => Path.Combine(folder, "cli.json");

    /// <summary>Where new versions are looked for.</summary>
    public string? ReadSource()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(FilePath), Json)?.Source : null;
        }
        catch (JsonException ex)
        {
            throw new CliException($"{FilePath} cannot be read: {ex.Message}");
        }
    }

    public void SaveSource(string source)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(FilePath, JsonSerializer.SerializeToUtf8Bytes(new Settings(source), Json));
    }

    private sealed record Settings(string? Source);
}
