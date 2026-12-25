using System.Text.Json;

namespace AgentSwarm.Worker.Agents.Claude;

/// <summary>
/// Reads the tokens of a session's model responses from the transcript Claude Code keeps of it, and from those of
/// its subagents in the folder next to it.
/// </summary>
internal sealed class ClaudeUsage(ILogger logger)
{
    private readonly TranscriptReader _reader = new();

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
        // The lines of one response repeat its id; the last one has the final counts.
        foreach (var response in _reader.Read(path, UsageOf))
        {
            usage[response.MessageId!] = response;
        }
    }

    private static AgentEvent? UsageOf(JsonElement line) =>
        TranscriptReader.Text(line, "type") == "assistant" &&
        TranscriptReader.Property(line, "message") is { } message &&
        TranscriptReader.Text(message, "id") is { } id &&
        TranscriptReader.Property(message, "usage") is { } usage
            ? new AgentEvent(
                AgentEvent.Usage,
                MessageId: id,
                Model: TranscriptReader.Text(message, "model"),
                InputTokens: TranscriptReader.Count(usage, "input_tokens"),
                CacheCreationTokens: TranscriptReader.Count(usage, "cache_creation_input_tokens"),
                CacheReadTokens: TranscriptReader.Count(usage, "cache_read_input_tokens"),
                OutputTokens: TranscriptReader.Count(usage, "output_tokens"))
            : null;
}
