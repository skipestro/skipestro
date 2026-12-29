using System.Text.Json;

namespace Skipestro.Cli.Upgrades;

/// <summary>A place of releases by the name a person gave it.</summary>
internal sealed record NamedSource(string Name, string Location);

/// <summary>What the command remembers for this person, in <c>~/.skipestro/cli.json</c>.</summary>
internal sealed class CliSettings(string folder)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private string FilePath => Path.Combine(folder, "cli.json");

    /// <summary>Where new versions are looked for.</summary>
    public string? ReadSource() => Read().Source;

    /// <summary>The sources there are, by name; the one in use is among them.</summary>
    public IReadOnlyList<NamedSource> ReadSources()
    {
        var settings = Read();
        List<NamedSource> sources = [.. (settings.Sources ?? []).Select(s => new NamedSource(s.Key, s.Value)).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];

        // One of an installation, which gives no name.
        if (settings.Source is { } used && !sources.Exists(s => IsSame(s.Location, used)))
        {
            var kind = !IsAddress(used) ? "local" : used.Contains("/api/packages/", StringComparison.Ordinal) ? "forgejo"
                : used.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) ? "github" : "default";
            var name = kind;
            for (var next = 2; sources.Exists(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)); next++)
            {
                name = $"{kind}{next}";
            }

            sources.Insert(0, new NamedSource(name, used));
        }

        return sources;
    }

    /// <summary>Has new versions looked for there, and keeps the other sources.</summary>
    public void SaveSource(string source) => Save(ReadSources(), source);

    public void Save(IEnumerable<NamedSource> sources, string? used)
    {
        Directory.CreateDirectory(folder);
        var settings = new Settings(used, sources.ToDictionary(s => s.Name, s => s.Location));
        File.WriteAllBytes(FilePath, JsonSerializer.SerializeToUtf8Bytes(settings, Json));
    }

    public static bool IsSame(string location, string? other) => string.Equals(location, other, StringComparison.OrdinalIgnoreCase);

    private static bool IsAddress(string location) => Uri.TryCreate(location, UriKind.Absolute, out var uri) && !uri.IsFile;

    private Settings Read()
    {
        try
        {
            return (File.Exists(FilePath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(FilePath), Json) : null) ?? new Settings(null, null);
        }
        catch (JsonException ex)
        {
            throw new CliException($"{FilePath} cannot be read: {ex.Message}");
        }
    }

    /// <param name="Source">The address or folder in use, not its name: versions of the command that know no names read it too.</param>
    private sealed record Settings(string? Source, Dictionary<string, string>? Sources);
}
