using System.Text.Json.Nodes;
using Skipestro.Contracts;
using Skipestro.Tests.Shared;
using Skipestro.Worker.Agents;
using Skipestro.Worker.Agents.Hc;

namespace Skipestro.Worker.Tests;

public sealed class TurnEventsTests
{
    private readonly ManualClock _clock = new();
    private readonly TurnEvents _turn;

    public TurnEventsTests() => _turn = new TurnEvents("Ask", Path.Combine(Path.GetTempPath(), "task-1"), _clock);

    [Fact]
    public void Message_of_Claude_Code_is_put_together_from_its_pieces()
    {
        Assert.Equal([(AgentEvent.Draft, "m", "One\n")], Take(Piece(0, "One\n")));
        Assert.Empty(Take());

        // The last piece, which may be empty, has overtaken the one before it.
        Assert.Empty(Take(Piece(2, "", final: true)));
        Assert.Equal([(AgentEvent.AgentMessage, "m", "One\nTwo")], Take(Piece(1, "Two\n")));
        Assert.Empty(Take(Piece(1, "Two\n")));
    }

    [Fact]
    public void Message_of_Qwen_Code_is_what_was_shown_last_whatever_comes_late()
    {
        Assert.Equal([(AgentEvent.Draft, "m", "One two")], Take(Shown("One"), Shown("One two"), Shown("One t")));
        Assert.Equal([(AgentEvent.AgentMessage, "m", "One two.")], Take(Shown("One two.", final: true), Shown("One")));
        Assert.Empty(Take(Shown("One two")));
    }

    [Fact]
    public void What_comes_after_a_message_waits_for_the_rest_of_it_but_not_forever()
    {
        Assert.Equal([(AgentEvent.Draft, "m", "Look")], Take(Shown("Look"), Tool("Read")));
        Assert.Equal([(AgentEvent.AgentMessage, "m", "Look.")], Take(Shown("Look.", final: true)).Take(1));

        Assert.Equal([(AgentEvent.Draft, "n", "And")], Take(Shown("And", id: "n"), Tool("Write")));
        _clock.Now += TurnEvents.RestOfMessage;
        Assert.Equal([(AgentEvent.AgentMessage, "n", "And"), (AgentEvent.ToolUse, null, null)], Take());
    }

    [Fact]
    public void Tool_call_stands_after_the_text_it_was_announced_with_even_if_that_comes_later()
    {
        // Calls of one response, each reported on its own.
        Assert.Empty(Take(Tool("Read", ("path", "a"))));
        _clock.Now += TurnEvents.TextOfTool / 2;
        Assert.Empty(Take(Tool("Read", ("path", "b"))));
        _clock.Now += TurnEvents.TextOfTool / 2;
        Assert.Equal(["Look.", "a", "b", "c"], Texts(Shown("Look.", final: true), Tool("Read", ("path", "c"))));

        // One without a text waits no longer than one could come, and the next text is not its own.
        _clock.Now += TurnEvents.TextOfTool;
        Assert.Empty(Take(Tool("Read", ("path", "d"))));
        _clock.Now += TurnEvents.TextOfTool;
        Assert.Equal(["d"], Texts());
        Assert.Equal(["Next.", "e"], Texts(Shown("Next.", final: true, id: "n"), Tool("Read", ("path", "e"))));

        // Nor does one wait once the turn is over.
        _clock.Now += TurnEvents.TextOfTool;
        Assert.Equal(["f", "Done."], Texts(Tool("Read", ("path", "f")), Hook("Stop", ("last_assistant_message", "Done."))).Distinct());

        IEnumerable<string?> Texts(params JsonNode[] inputs) => Take(inputs).Select(e => e.Text);
    }

    [Fact]
    public void Text_of_the_next_response_does_not_overtake_a_call_that_has_its_own()
    {
        Assert.Equal(
            ["One.", "a", "Two.", "b"],
            Take(Tool("Read", ("path", "a")), Shown("One.", final: true), Shown("Two.", final: true, id: "n"), Tool("Read", ("path", "b"))).Select(e => e.Text));
    }

    [Fact]
    public void Text_the_turn_ends_with_is_told_once()
    {
        Assert.Equal(
            [(AgentEvent.AgentMessage, "m", "Done."), (AgentEvent.Result, null, "Done.\n")],
            Take(Shown("Done.", final: true), Hook("Stop", ("last_assistant_message", "Done.\n"))));

        Assert.Equal(
            [(AgentEvent.AgentMessage, "n", "Done again."), (AgentEvent.Result, null, "Done again.")],
            Take(Shown("Done", id: "n"), Hook("Stop", ("last_assistant_message", "Done again."))));
    }

    [Fact]
    public void Prompt_tells_which_of_the_messages_handed_over_were_read()
    {
        foreach (var (id, text) in new[] { ("1", "Yes"), ("2", "Two\r\nlines"), ("3", "Yes") })
        {
            _turn.Expect(new PersonMessage(id, text));
        }

        Assert.Empty(Take(Hook("UserPromptSubmit", ("prompt", "The task"))));
        Assert.Equal([(AgentEvent.MessageRead, "1", null), (AgentEvent.MessageRead, "2", null)], Take(Hook("UserPromptSubmit", ("prompt", "Yes\n\nTwo\nlines"))));
        Assert.Equal([(AgentEvent.MessageRead, "3", null)], Take(Hook("UserPromptSubmit", ("prompt", "Yes"))));
    }

    [Fact]
    public void Tool_call_says_what_it_is_on()
    {
        var file = Path.Combine(Path.GetTempPath(), "task-1", "src", "a.cs");
        Assert.Equal(
            [Path.Combine("src", "a.cs"), "dotnet test", null],
            Take(Tool("Read", ("file_path", file)), Tool("Bash", ("command", "dotnet test")), Tool("Todo"), Hook("Stop")).Take(3).Select(e => e.Item3));
    }

    private List<(string Type, string? Id, string? Text)> Take(params JsonNode[] inputs)
    {
        _turn.Add(inputs);
        return _turn.Take().Select(e => (e.Type, e.MessageId, e.Text)).ToList();
    }

    private static JsonObject Piece(int index, string delta, bool final = false) =>
        new() { ["hook_event_name"] = "MessageDisplay", ["message_id"] = "m", ["index"] = index, ["delta"] = delta, ["final"] = final };

    private static JsonObject Shown(string text, bool final = false, string id = "m") =>
        new() { ["hook_event_name"] = "MessageDisplay", ["message_id"] = id, ["displayed_text"] = text, ["is_final"] = final };

    private static JsonObject Hook(string name, params (string Name, string Value)[] fields)
    {
        var input = new JsonObject { ["hook_event_name"] = name };
        foreach (var (field, value) in fields)
        {
            input[field] = value;
        }

        return input;
    }

    private static JsonObject Tool(string name, params (string Name, string Value)[] parameters)
    {
        var input = Hook("PreToolUse", ("tool_name", name));
        input["tool_input"] = new JsonObject(parameters.Select(p => KeyValuePair.Create<string, JsonNode?>(p.Name, p.Value)));
        return input;
    }
}
