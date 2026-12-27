using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSwarm.Contracts;

namespace AgentSwarm.Cli.Components;

/// <summary>What a worker is to be: its machine and user, what it takes tasks on, repositories alone and workspaces, and its components with their parameters.</summary>
internal sealed record WorkerDescription(
    string Target,
    IReadOnlyList<string> Repositories,
    IReadOnlyList<string> Workspaces,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Components)
{
    public WorkerDescription With(string component, IReadOnlyDictionary<string, string> parameters) =>
        this with { Components = new Dictionary<string, IReadOnlyDictionary<string, string>>(Components) { [component] = parameters } };
}

/// <summary>The descriptions of workers in the person's folder, <c>workers/&lt;id&gt;.json</c>.</summary>
internal sealed class WorkerDescriptions(string folder)
{
    private static readonly JsonSerializerOptions Written = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    public string PathOf(string id) => Subjects.IsValidToken(id)
        ? Path.Combine(folder, "workers", $"{id}.json")
        : throw new CliException($"'{id}' cannot be the id of a worker.");

    public bool Has(string id) => File.Exists(PathOf(id));

    public WorkerDescription Read(string id)
    {
        var path = PathOf(id);
        if (!File.Exists(path))
        {
            throw new CliException($"The worker '{id}' has no description in {path}: 'agentswarm worker export {id}' writes one from what it is now.");
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: Lenient)!.AsObject();
            if (root.Select(p => p.Key).FirstOrDefault(k => k is not ("target" or "repositories" or "workspaces" or "components")) is { } unknown)
            {
                throw new CliException($"{path} has '{unknown}', which says nothing of a worker; it takes target, repositories, workspaces and components.");
            }

            return new WorkerDescription(
                (string?)root["target"] is { Length: > 0 } target ? target : throw new CliException($"{path} names no target."),
                Names(root["repositories"]),
                Names(root["workspaces"]),
                (root["components"]?.AsObject() ?? []).ToDictionary(
                    c => c.Key,
                    c => (IReadOnlyDictionary<string, string>)(c.Value?.AsObject() ?? []).ToDictionary(p => p.Key, p => p.Value?.ToString() ?? "")));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or ArgumentException)
        {
            throw new CliException($"{path} cannot be read: {ex.Message}");
        }
    }

    private static List<string> Names(JsonNode? list) => list?.AsArray().Select(name => (string)name!).ToList() ?? [];

    public void Save(string id, WorkerDescription description)
    {
        var path = PathOf(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new { target = description.Target, repositories = description.Repositories, workspaces = description.Workspaces, components = description.Components }, Written) + "\n");
    }
}
