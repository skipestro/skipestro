using System.Text.Json;

namespace AgentSwarm.Worker.Agents;

/// <summary>
/// Reads the lines an agent adds to its record of a session, a file of JSON lines. Each call goes on where the last one
/// ended, also in a later turn of the session; a worker started anew reads a session from its beginning, which does
/// no harm, since the master counts a response once. The records' formats are not documented: what cannot be read is
/// left out, never an error.
/// </summary>
internal sealed class TranscriptReader
{
    private readonly Dictionary<string, long> _read = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What <paramref name="usageOf"/> makes of each line added since the last call; null for lines without usage.</summary>
    public IEnumerable<AgentEvent> Read(string path, Func<JsonElement, AgentEvent?> usageOf)
    {
        var file = new FileInfo(path);
        var from = _read.GetValueOrDefault(path);
        if (!file.Exists || file.Length <= from)
        {
            return [];
        }

        // The agent goes on writing to it.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(from, SeekOrigin.Begin);
        using var content = new MemoryStream();
        stream.CopyTo(content);
        var written = content.GetBuffer().AsMemory(0, (int)content.Length);
        var usage = new List<AgentEvent>();

        // A line still being written is left for the next call.
        for (int end; (end = written.Span.IndexOf((byte)'\n')) >= 0; written = written[(end + 1)..])
        {
            if (UsageOf(written[..end], usageOf) is { } response)
            {
                usage.Add(response);
            }

            from += end + 1;
        }

        _read[path] = from;
        return usage;
    }

    public static long Count(JsonElement usage, string name) =>
        Property(usage, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) ? count : 0;

    public static string? Text(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static JsonElement? Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    private static AgentEvent? UsageOf(ReadOnlyMemory<byte> line, Func<JsonElement, AgentEvent?> usageOf)
    {
        try
        {
            using var json = JsonDocument.Parse(line);

            // Messages an agent writes itself, such as an API error, have no tokens.
            return usageOf(json.RootElement) is { } usage and not { InputTokens: 0, CacheCreationTokens: 0, CacheReadTokens: 0, OutputTokens: 0 } ? usage : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
