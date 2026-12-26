using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentSwarm.Cli.Components;

/// <summary>A component's <c>component.json</c>.</summary>
/// <param name="Detect">
/// Paths in a worker's settings, such as <c>Agents:claude</c>, any of which says that a worker set up without a description has the component.
/// </param>
internal sealed record ComponentDefinition(
    string? Description = null,
    IReadOnlyDictionary<string, ComponentParameter>? Parameters = null,
    IReadOnlyList<string>? Detect = null)
{
    public const string FileName = "component.json";

    [JsonIgnore]
    public IReadOnlyDictionary<string, ComponentParameter> AllParameters => Parameters ?? new Dictionary<string, ComponentParameter>();
}

/// <summary>What a person decides about a component.</summary>
/// <param name="Secret">Asked for rather than written into a worker's description, and kept in the worker's settings alone.</param>
/// <param name="Setting">Where in the worker's settings the value goes, such as <c>Agents:qwen:Model</c>.</param>
internal sealed partial record ComponentParameter(
    string? Description = null,
    string? Default = null,
    bool Secret = false,
    bool Optional = false,
    string? Setting = null)
{
    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9]*\z")]
    public static partial Regex Name();
}

internal static class ComponentJson
{
    /// <summary>For what is signed and stored; a newer command may have written more than this one knows.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    /// <summary>For what a person writes, where an unknown name is a slip.</summary>
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>Reads a <c>component.json</c>; throws with all that is wrong with it.</summary>
    public static ComponentDefinition ReadDefinition(string component, string text)
    {
        ComponentDefinition definition;
        try
        {
            definition = JsonSerializer.Deserialize<ComponentDefinition>(text, Strict) ?? throw new JsonException("it holds nothing.");
        }
        catch (JsonException ex)
        {
            throw new CliException($"The {ComponentDefinition.FileName} of '{component}' cannot be read: {ex.Message}");
        }

        var errors = new List<string>();
        foreach (var (name, parameter) in definition.AllParameters)
        {
            if (!ComponentParameter.Name().IsMatch(name))
            {
                errors.Add($"'{name}' cannot be the name of a parameter; use letters and digits.");
            }

            if (parameter.Secret && (parameter.Setting is null || parameter.Default is not null))
            {
                errors.Add($"the secret '{name}' needs a setting to be kept in, and no default.");
            }

            if (parameter.Setting is { } setting && !IsPath(setting))
            {
                errors.Add($"'{setting}' of '{name}' is no path in the settings; write it as Agents:qwen:Model.");
            }
        }

        errors.AddRange((definition.Detect ?? []).Where(p => !IsPath(p)).Select(p => $"'{p}' in detect is no path in the settings."));
        return errors.Count == 0
            ? definition
            : throw new CliException($"The {ComponentDefinition.FileName} of '{component}' is wrong: {string.Join(' ', errors)}");
    }

    private static bool IsPath(string path) => path.Split(':').All(part => !string.IsNullOrWhiteSpace(part));
}
