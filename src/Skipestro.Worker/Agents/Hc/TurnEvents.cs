using System.Text.Json.Nodes;
using Skipestro.Contracts;

namespace Skipestro.Worker.Agents.Hc;

/// <summary>
/// Makes events of what the hooks of one turn report. An agent shows its text in pieces, and hooks that run beside each other may report
/// out of order: whatever comes after a message that is not finished waits a moment for the rest of it, and a tool call for the text it
/// was announced with, which Claude Code reports after it as often as before.
/// </summary>
internal sealed class TurnEvents(string questionTool, string workingDirectory, TimeProvider? timeProvider = null)
{
    /// <summary>How long the rest of a message is waited for once something else has happened.</summary>
    internal static readonly TimeSpan RestOfMessage = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long after a tool call its text may still come. Longer, and the text of the next response would be taken for it. The calls of one
    /// response follow each other within that time too.
    /// </summary>
    internal static readonly TimeSpan TextOfTool = TimeSpan.FromMilliseconds(750);

    private const int MaxDetailLength = 300;

    // What says best what a tool is used on, by the names Claude Code and Qwen Code give their tools' parameters.
    private static readonly string[] Details = ["file_path", "absolute_path", "notebook_path", "command", "pattern", "path", "url", "query", "description"];

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly List<JsonNode> _inputs = [];
    private readonly List<PersonMessage> _expected = [];
    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);

    private Shown? _shown;
    private string? _reported;
    private string? _lastText;
    private string? _lastTool;
    private long? _waitingSince;

    // When the tool calls that have come but not been told yet were last joined by another, and how many there are.
    private long _toolsSince;
    private int _tools;

    // When the last text was finished, or a tool call told that belongs to it.
    private long? _announcedAt;

    /// <summary>The session, once it has started.</summary>
    public string? SessionId { get; private set; }

    /// <summary>The session's transcript as its hooks name it.</summary>
    public string? Transcript { get; private set; }

    public void Add(IEnumerable<JsonNode> inputs)
    {
        _inputs.AddRange(inputs);
        var tools = _inputs.Count(IsTool);
        if (tools > _tools)
        {
            _toolsSince = _time.GetTimestamp();
        }

        _tools = tools;
    }

    /// <summary>Has the agent's taking up of the message reported.</summary>
    public void Expect(PersonMessage message) => _expected.Add(message);

    /// <summary>What has happened since the last call, last what there is of a message still being written.</summary>
    public IEnumerable<AgentEvent> Take()
    {
        while (_inputs.Count > 0)
        {
            var input = _inputs[0];
            if (IsText(input))
            {
                _inputs.RemoveAt(0);
                foreach (var finished in Show(input))
                {
                    yield return finished;
                }

                continue;
            }

            if (_shown is not null && NameOf(input) != "Stop")
            {
                // The rest of the message may be further on.
                if (_inputs.FindIndex(i => IsText(i) && MessageOf(i) == _shown.Id) is var next and >= 0)
                {
                    var rest = _inputs[next];
                    _inputs.RemoveAt(next);
                    foreach (var finished in Show(rest))
                    {
                        yield return finished;
                    }

                    continue;
                }

                _waitingSince ??= _time.GetTimestamp();
                if (_time.GetElapsedTime(_waitingSince.Value) < RestOfMessage)
                {
                    break;
                }

                if (Finish(_shown.Text) is { } cut)
                {
                    yield return cut;
                }
            }

            if (IsTool(input))
            {
                if (_announcedAt is not { } announced || _time.GetElapsedTime(announced) >= TextOfTool)
                {
                    // Once the turn has gone on otherwise, no more text comes for the call.
                    var next = _inputs.FindIndex(i => IsText(i) || NameOf(i) is "Stop" or "StopFailure" or "UserPromptSubmit");
                    if (next >= 0 && IsText(_inputs[next]))
                    {
                        var late = _inputs[next];
                        _inputs.RemoveAt(next);
                        foreach (var finished in Show(late))
                        {
                            yield return finished;
                        }

                        continue;
                    }

                    if (next < 0 && _time.GetElapsedTime(_toolsSince) < TextOfTool)
                    {
                        break;
                    }
                }
                else
                {
                    _announcedAt = _time.GetTimestamp();
                }

                _tools--;
            }

            _inputs.RemoveAt(0);
            Transcript = (string?)input["transcript_path"] ?? Transcript;
            foreach (var agentEvent in Translate(input))
            {
                SessionId = agentEvent.SessionId ?? SessionId;
                _lastTool = agentEvent.Name ?? _lastTool;
                yield return agentEvent;
            }
        }

        if (_shown is { Text: { Length: > 0 } text } && text != _reported)
        {
            _reported = text;
            yield return new AgentEvent(AgentEvent.Draft, MessageId: _shown.Id, Text: text);
        }
    }

    private static string? NameOf(JsonNode input) => (string?)input["hook_event_name"];

    private static string? MessageOf(JsonNode input) => (string?)input["message_id"];

    private static bool IsTool(JsonNode input) => NameOf(input) == "PreToolUse";

    private static bool IsText(JsonNode input) => NameOf(input) == "MessageDisplay";

    /// <summary>Adds a piece of a message, and tells the messages finished by it: its own, if nothing is missing any more, and one another has begun after.</summary>
    private List<AgentEvent> Show(JsonNode input)
    {
        // A piece of a finished message may still come late.
        var finished = new List<AgentEvent>();
        if (MessageOf(input) is not { } id || _finished.Contains(id))
        {
            return finished;
        }

        if (_shown?.Id != id)
        {
            if (_shown is not null && Finish(_shown.Text) is { } before)
            {
                finished.Add(before);
            }

            _shown = new Shown(id);
            _reported = null;
            _waitingSince = null;
        }

        _shown.Add(input);
        if (_shown.Complete && Finish(_shown.Text) is { } whole)
        {
            finished.Add(whole);
        }

        return finished;
    }

    private AgentEvent? Finish(string text)
    {
        var id = _shown!.Id;
        _finished.Add(id);
        _shown = null;
        _waitingSince = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        _announcedAt = _time.GetTimestamp();

        _lastText = text.Trim();
        return new AgentEvent(AgentEvent.AgentMessage, MessageId: id, Text: _lastText);
    }

    private IEnumerable<AgentEvent> Translate(JsonNode input)
    {
        var session = (string?)input["session_id"];
        var text = (string?)input["last_assistant_message"];
        switch (NameOf(input))
        {
            // Also sent when the session's context is compacted.
            case "SessionStart" when session != SessionId:
                yield return new AgentEvent(AgentEvent.SessionStarted, session);
                break;

            case "UserPromptSubmit":
                foreach (var message in Read((string?)input["prompt"] ?? ""))
                {
                    yield return new AgentEvent(AgentEvent.MessageRead, MessageId: message.Id);
                }

                break;

            case "PreToolUse":
                var tool = (string?)input["tool_name"];
                yield return new AgentEvent(AgentEvent.ToolUse, Name: tool, Text: DetailOf(input["tool_input"]));
                if (tool == questionTool)
                {
                    yield return new AgentEvent(AgentEvent.AgentMessage, Text: TerminalWait.Question);
                }

                break;

            // A question is followed by one too, though it needs no permission.
            case "Notification" when (string?)input["notification_type"] == "permission_prompt" && _lastTool != questionTool:
                yield return new AgentEvent(AgentEvent.AgentMessage, Text: TerminalWait.Permission + (string?)input["message"]);
                break;

            case "Stop":
                // Shown already, as a rule, but for an agent that does not report what it shows.
                if (_shown is not null)
                {
                    if (Finish(string.IsNullOrWhiteSpace(text) ? _shown.Text : text) is { } last)
                    {
                        yield return last;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(text) && !string.Equals(text.Trim(), _lastText, StringComparison.Ordinal))
                {
                    yield return new AgentEvent(AgentEvent.AgentMessage, Text: text);
                }

                yield return new AgentEvent(AgentEvent.Result, session, text, IsError: false, Subtype: "success");
                break;

            case "StopFailure":
                yield return new AgentEvent(AgentEvent.Result, session, text, IsError: true, Subtype: (string?)input["error"]);
                break;
        }
    }

    /// <summary>The messages handed to the agent that a prompt it takes up holds; several may come as one prompt.</summary>
    private List<PersonMessage> Read(string prompt)
    {
        var read = new List<PersonMessage>();
        var rest = Plain(prompt);
        foreach (var message in _expected)
        {
            var text = Plain(message.Text);
            if (rest.IndexOf(text, StringComparison.Ordinal) is var at and >= 0)
            {
                rest = rest[(at + text.Length)..];
                read.Add(message);
            }
        }

        _expected.RemoveAll(read.Contains);
        return read;
    }

    private static string Plain(string text) => text.ReplaceLineEndings("\n").Trim();

    private string? DetailOf(JsonNode? toolInput)
    {
        if (toolInput is not JsonObject parameters)
        {
            return null;
        }

        var detail = Details.Select(d => parameters[d] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        if (detail is null)
        {
            return null;
        }

        if (detail.Length > workingDirectory.Length + 1
            && detail.Replace('\\', '/').StartsWith(workingDirectory.Replace('\\', '/') + "/", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            detail = detail[(workingDirectory.Length + 1)..];
        }

        return detail.Length > MaxDetailLength ? detail[..MaxDetailLength] : detail;
    }

    /// <summary>A message as far as it has been shown. Claude Code reports each new piece with its number, Qwen Code all there is so far.</summary>
    private sealed class Shown(string id)
    {
        private readonly SortedDictionary<int, string> _pieces = [];
        private string _whole = "";
        private bool _final;
        private int _last = -1;

        public string Id => id;

        public string Text => _pieces.Count > 0 ? string.Concat(_pieces.Values) : _whole;

        public bool Complete => _final && (_last < 0 || _pieces.Count == _last + 1);

        public void Add(JsonNode input)
        {
            if ((string?)input["delta"] is { } piece)
            {
                var index = (int?)input["index"] ?? _pieces.Count;
                _pieces[index] = piece;
                if ((bool?)input["final"] == true)
                {
                    (_final, _last) = (true, index);
                }

                return;
            }

            var text = (string?)input["displayed_text"] ?? "";
            _final = (bool?)input["is_final"] == true;

            // One that ran longer than the hook after it reports less than is known already.
            if (_final || text.Length > _whole.Length)
            {
                _whole = text;
            }
        }
    }
}
