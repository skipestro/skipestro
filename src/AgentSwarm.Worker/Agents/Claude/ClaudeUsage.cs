using System.Text.Json;

namespace AgentSwarm.Worker.Agents.Claude;

/// <summary>
/// Reads the tokens of a session's model responses from the transcript Claude Code keeps of it, and from those of
/// its subagents in the folder next to it. Each call goes on where the last one ended, also in a later turn of the
/// session; a worker started anew reads a session from its beginning, which does no harm, since the master counts a
/// response once. The transcript's format is not documented: what cannot be read is left out, never an error.
/// </summary>
internal sealed class ClaudeUsage(ILogger logger)
{
    private readonly Dictionary<string, long> _read = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The usage of the responses written since the last call, one event per response.</summary>
    public IReadOnlyList<AgentEvent> Read(string transcript)
    {
        var usage = new Dictionary<string, AgentEvent>(StringComparer.Ordinal);
        try
        {
            ReadFile(transcript, usage);
            var subagents = Path.Combine(Path.ChangeExtension(transcript, null), "subagents");
            if (Directory.Exists(subagents))
            {
                foreach (var file in Directory.EnumerateFiles(subagents, "*.jsonl", SearchOption.AllDirectories))
                {
                    ReadFile(file, usage);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(ex, "Could not read the tokens of a session from {Transcript}.", transcript);
        }

        return [.. usage.Values];
    }

    private void ReadFile(string path, Dictionary<string, AgentEvent> usage)
    {
        var file = new FileInfo(path);
        var from = _read.GetValueOrDefault(path);
        if (!file.Exists || file.Length <= from)
        {
            return;
        }

        // Claude Code goes on writing to it.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(from, SeekOrigin.Begin);
        using var content = new MemoryStream();
        stream.CopyTo(content);
        var written = content.GetBuffer().AsMemory(0, (int)content.Length);

        // A line still being written is left for the next call.
        for (int end; (end = written.Span.IndexOf((byte)'\n')) >= 0; written = written[(end + 1)..])
        {
            // The lines of one response repeat its id; the last one has the final counts.
            if (UsageOf(written[..end]) is { } response)
            {
                usage[response.MessageId!] = response;
            }

            from += end + 1;
        }

        _read[path] = from;
    }

    private static AgentEvent? UsageOf(ReadOnlyMemory<byte> line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            if (Property(json.RootElement, "type") is not { ValueKind: JsonValueKind.String } type || !type.ValueEquals("assistant") ||
                Property(json.RootElement, "message") is not { } message ||
                Property(message, "id") is not { ValueKind: JsonValueKind.String } id ||
                Property(message, "usage") is not { } usage)
            {
                return null;
            }

            var response = new AgentEvent(
                AgentEvent.Usage,
                MessageId: id.GetString(),
                Model: Property(message, "model") is { ValueKind: JsonValueKind.String } model ? model.GetString() : null,
                InputTokens: Count(usage, "input_tokens"),
                CacheCreationTokens: Count(usage, "cache_creation_input_tokens"),
                CacheReadTokens: Count(usage, "cache_read_input_tokens"),
                OutputTokens: Count(usage, "output_tokens"));

            // Messages Claude Code writes itself, such as an API error, have no tokens.
            return response is { InputTokens: 0, CacheCreationTokens: 0, CacheReadTokens: 0, OutputTokens: 0 } ? null : response;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static long Count(JsonElement usage, string name) =>
        Property(usage, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) ? count : 0;

    private static JsonElement? Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;
}
