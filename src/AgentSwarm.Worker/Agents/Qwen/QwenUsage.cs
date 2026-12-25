using System.Text.Json;

namespace AgentSwarm.Worker.Agents.Qwen;

/// <summary>
/// Reads the tokens of a session's model responses from the record Qwen Code keeps of it,
/// <c>chats/&lt;session&gt;.jsonl</c>, and from those of its subagents in <c>subagents/&lt;session&gt;/</c> beside that folder.
/// </summary>
internal sealed class QwenUsage(ILogger logger)
{
    private readonly TranscriptReader _reader = new();
    private string? _model;

    /// <summary>The usage of the responses written since the last call, one event per response.</summary>
    public IReadOnlyList<AgentEvent> Read(string transcript)
    {
        var usage = new List<AgentEvent>();
        try
        {
            usage.AddRange(_reader.Read(transcript, UsageOf));
            _model = usage.LastOrDefault()?.Model ?? _model;
            var subagents = Path.Combine(Path.GetDirectoryName(transcript)!, "..", "subagents", Path.GetFileNameWithoutExtension(transcript));
            if (Directory.Exists(subagents))
            {
                foreach (var file in Directory.EnumerateFiles(subagents, "*.jsonl"))
                {
                    // Their lines do not name the model, which is the session's.
                    usage.AddRange(_reader.Read(file, UsageOf).Select(u => u with { Model = u.Model ?? _model }));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(ex, "Could not read the tokens of a session from {Transcript}.", transcript);
        }

        return usage;
    }

    private static AgentEvent? UsageOf(JsonElement line)
    {
        // The line's own id, as it does not have that of the response.
        if (TranscriptReader.Text(line, "type") != "assistant" ||
            TranscriptReader.Text(line, "uuid") is not { } id ||
            TranscriptReader.Property(line, "usageMetadata") is not { } usage)
        {
            return null;
        }

        // The tokens read from a cache are among those of the prompt.
        var cached = TranscriptReader.Count(usage, "cachedContentTokenCount");
        return new AgentEvent(
            AgentEvent.Usage,
            MessageId: id,
            Model: TranscriptReader.Text(line, "model"),
            InputTokens: Math.Max(0, TranscriptReader.Count(usage, "promptTokenCount") - cached),
            CacheCreationTokens: 0,
            CacheReadTokens: cached,
            OutputTokens: TranscriptReader.Count(usage, "candidatesTokenCount"));
    }
}
