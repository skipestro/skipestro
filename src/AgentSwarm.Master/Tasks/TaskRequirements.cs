using System.Text.Json;
using AgentSwarm.Contracts;

namespace AgentSwarm.Master.Tasks;

/// <summary>The components a task asks for itself, beyond what the catalog requires for its repositories.</summary>
internal static class TaskRequirements
{
    /// <summary>The names as components have them, each once.</summary>
    public static IReadOnlyList<string> Of(IEnumerable<string>? names) =>
        (names ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// What is wrong with the names, if anything. One no worker has is taken, as with <see cref="AgentName"/>.
    /// </summary>
    public static string? Error(IEnumerable<string>? names) =>
        Of(names).FirstOrDefault(name => !ComponentName.IsValid(name)) is { } wrong
            ? $"'{wrong}' cannot be the name of a component: lower-case letters, digits, '.', '_' and '-' only."
            : null;

    /// <summary>As the database keeps them; null for none.</summary>
    public static string? ToJson(IEnumerable<string>? names) => Of(names) is { Count: > 0 } some ? JsonSerializer.Serialize(some) : null;

    public static IReadOnlyList<string> FromJson(string? json) => json is null ? [] : JsonSerializer.Deserialize<List<string>>(json) ?? [];
}
