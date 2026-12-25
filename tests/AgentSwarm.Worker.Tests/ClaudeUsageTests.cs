using System.Globalization;
using AgentSwarm.Worker.Agents.Claude;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentSwarm.Worker.Tests;

public sealed class ClaudeUsageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("agentswarm-usage-").FullName;
    private readonly string _transcript;
    private readonly ClaudeUsage _usage = new(NullLogger.Instance);

    public ClaudeUsageTests() => _transcript = Path.Combine(_root, "s-1.jsonl");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Response_of_several_lines_is_reported_once_with_its_last_counts()
    {
        File.WriteAllText(_transcript, Response("m1", 1) + """{"type":"user","message":{"content":"hi"}}""" + "\n" + Response("m1", 7) + Response("m2", 3));

        var usage = _usage.Read(_transcript);

        Assert.Equal([("m1", 7L), ("m2", 3L)], usage.Select(u => (u.MessageId!, u.OutputTokens!.Value)));
        Assert.Equal(("claude-x", 2L, 4L, 5L), (usage[0].Model, usage[0].InputTokens, usage[0].CacheCreationTokens, usage[0].CacheReadTokens));
    }

    [Fact]
    public void Each_read_goes_on_after_the_last_whole_line()
    {
        var second = Response("m2", 3);
        File.WriteAllText(_transcript, Response("m1", 1) + second[..20]);
        Assert.Equal(["m1"], _usage.Read(_transcript).Select(u => u.MessageId));

        File.AppendAllText(_transcript, second[20..]);
        Assert.Equal(["m2"], _usage.Read(_transcript).Select(u => u.MessageId));
        Assert.Empty(_usage.Read(_transcript));
    }

    [Fact]
    public void Responses_of_subagents_count_too()
    {
        File.WriteAllText(_transcript, Response("m1", 1));
        var folder = Directory.CreateDirectory(Path.Combine(_root, "s-1", "subagents")).FullName;
        File.WriteAllText(Path.Combine(folder, "agent-a.jsonl"), Response("m2", 2));

        Assert.Equal(["m1", "m2"], _usage.Read(_transcript).Select(u => u.MessageId));
    }

    [Fact]
    public void What_is_not_a_response_with_tokens_is_left_out()
    {
        string[] lines =
        [
            "not json",
            "[]",
            """{"type":1}""",
            """{"type":"assistant","message":"text"}""",
            """{"type":"assistant","message":{"id":"m0","usage":{"input_tokens":"many","output_tokens":null}}}""",
        ];
        File.WriteAllText(_transcript, string.Join('\n', lines) + "\n" + Response("m1", 1));

        Assert.Equal(["m1"], _usage.Read(_transcript).Select(u => u.MessageId));
        Assert.Empty(_usage.Read(Path.Combine(_root, "missing.jsonl")));
    }

    [Fact]
    public void Transcript_is_read_while_it_is_written()
    {
        using var writer = new StreamWriter(new FileStream(_transcript, FileMode.Create, FileAccess.Write, FileShare.Read));
        writer.Write(Response("m1", 1));
        writer.Flush();

        Assert.Single(_usage.Read(_transcript));
    }

    private static string Response(string id, int output) =>
        """{"type":"assistant","message":{"id":"ID","model":"claude-x","usage":{"input_tokens":2,"cache_creation_input_tokens":4,"cache_read_input_tokens":5,"output_tokens":OUT}}}"""
            .Replace("ID", id, StringComparison.Ordinal)
            .Replace("OUT", output.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) + "\n";
}
