import asyncio

import pytest
from claude_agent_sdk import (
    AssistantMessage,
    ResultMessage,
    StreamEvent,
    SystemMessage,
    TextBlock,
    ToolUseBlock,
)

from agentswarm_sidecar.protocol import ProtocolError, ResponseStreams, StartRequest, translate
from agentswarm_sidecar.runner import build_options, run_session

START = {"type": "start", "prompt": "Add a README", "cwd": "/work/t1"}


def result_message(**overrides):
    values = dict(
        subtype="success",
        duration_ms=10,
        duration_api_ms=8,
        is_error=False,
        num_turns=3,
        session_id="s-1",
        total_cost_usd=0.12,
        usage={
            "input_tokens": 100,
            "cache_creation_input_tokens": 20,
            "cache_read_input_tokens": 5,
            "output_tokens": 40,
        },
        result="Done.",
    )
    values.update(overrides)
    return ResultMessage(**values)


def test_start_request_is_parsed_with_defaults():
    request = StartRequest.parse(START)

    assert request.prompt == "Add a README"
    assert request.allowed_tools == []
    assert request.resume_session_id is None


@pytest.mark.parametrize(
    "line",
    [
        {"type": "cancel"},
        {"type": "start", "cwd": "/w"},
        {"type": "start", "prompt": " ", "cwd": "/w"},
        {"type": "start", "prompt": "p", "cwd": "/w", "allowed_tools": "Bash"},
        ["start"],
    ],
)
def test_malformed_start_request_is_rejected(line):
    with pytest.raises(ProtocolError):
        StartRequest.parse(line)


def test_options_carry_the_request():
    request = StartRequest.parse(
        {**START, "allowed_tools": ["Read", "Edit"], "max_turns": 7, "resume_session_id": "s-0"}
    )

    options = build_options(request)

    assert options.cwd == "/work/t1"
    assert options.allowed_tools == ["Read", "Edit", "mcp__agentswarm__ask_person"]
    assert options.max_turns == 7
    assert options.resume == "s-0"


def test_session_gets_claude_codes_prompt_with_the_rules_and_only_project_settings():
    request = StartRequest.parse({**START, "system_prompt_append": "Work unattended."})

    options = build_options(request)

    assert options.system_prompt == {"type": "preset", "preset": "claude_code", "append": "Work unattended."}
    assert options.setting_sources == ["project"]
    assert build_options(StartRequest.parse(START)).system_prompt == {"type": "preset", "preset": "claude_code"}


def test_sdk_messages_become_events():
    init = SystemMessage(subtype="init", data={"session_id": "s-1"})
    assistant = AssistantMessage(
        content=[
            TextBlock(text="Looking at the repo."),
            ToolUseBlock(id="u1", name="Read", input={"file_path": "a"}),
        ],
        model="claude-opus-5-5",
    )

    assert translate(init) == [{"type": "session_started", "session_id": "s-1"}]
    assert translate(assistant) == [
        {"type": "message", "text": "Looking at the repo."},
        {"type": "tool_use", "name": "Read"},
    ]
    assert translate(SystemMessage(subtype="compact_boundary", data={})) == []


def test_result_carries_the_outcome():
    [event] = translate(result_message())

    assert event == {
        "type": "result",
        "session_id": "s-1",
        "is_error": False,
        "subtype": "success",
        "num_turns": 3,
        "text": "Done.",
    }


USAGE = {
    "input_tokens": 100,
    "cache_creation_input_tokens": 20,
    "cache_read_input_tokens": 5,
    "output_tokens": 40,
}


def assistant(text="Hi", message_id="msg-1", usage=None):
    return AssistantMessage(
        content=[TextBlock(text=text)],
        model="claude-opus-5-5",
        usage=USAGE if usage is None else usage,
        message_id=message_id,
    )


def test_assistant_message_reports_its_responses_tokens_by_kind():
    assert translate(assistant()) == [
        {"type": "message", "text": "Hi"},
        {
            "type": "usage",
            "message_id": "msg-1",
            "model": "claude-opus-5-5",
            "input_tokens": 100,
            "cache_creation_tokens": 20,
            "cache_read_tokens": 5,
            "output_tokens": 40,
        },
    ]


def test_message_without_an_id_reports_no_usage():
    assert [e["type"] for e in translate(assistant(message_id=None))] == ["message"]


def test_usage_repeated_by_the_messages_of_one_response_is_reported_once():
    async def fake_query(prompt, options):
        yield assistant("First block")
        yield assistant("Second block")
        yield assistant("Final block", usage={**USAGE, "output_tokens": 90})
        yield assistant("Next response", message_id="msg-2")
        yield result_message()

    usage = [(e["message_id"], e["output_tokens"]) for e in run(fake_query) if e["type"] == "usage"]

    assert usage == [("msg-1", 40), ("msg-1", 90), ("msg-2", 40)]


def stream(event, parent=None):
    return StreamEvent(uuid="u", session_id="s-1", event=event, parent_tool_use_id=parent)


def message_start(message_id, output_tokens=1):
    return {
        "type": "message_start",
        "message": {
            "id": message_id,
            "model": "claude-haiku-5-5",
            "usage": {**USAGE, "output_tokens": output_tokens},
        },
    }


def message_delta(output_tokens):
    return {"type": "message_delta", "delta": {"stop_reason": "tool_use"}, "usage": {"output_tokens": output_tokens}}


def test_session_asks_for_stream_events():
    assert build_options(StartRequest.parse(START)).include_partial_messages is True


def test_a_responses_final_tokens_come_from_its_message_delta():
    streams = ResponseStreams()

    assert translate(stream(message_start("msg-1")), streams) == []
    assert translate(stream({"type": "content_block_delta", "delta": {"text": "Hi"}}), streams) == []
    assert translate(stream(message_delta(264)), streams) == [
        {
            "type": "usage",
            "message_id": "msg-1",
            "model": "claude-haiku-5-5",
            "input_tokens": 100,
            "cache_creation_tokens": 20,
            "cache_read_tokens": 5,
            "output_tokens": 264,
        }
    ]
    assert translate(stream({"type": "message_stop"}), streams) == []


def test_stream_events_without_streams_to_follow_report_nothing():
    assert translate(stream(message_start("msg-1"))) == []
    assert translate(stream(message_delta(264))) == []


def test_a_subagents_responses_are_not_mixed_with_the_main_agents():
    streams = ResponseStreams()
    translate(stream(message_start("main-1")), streams)
    translate(stream(message_start("sub-1"), parent="tool-7"), streams)

    [sub] = translate(stream(message_delta(30), parent="tool-7"), streams)
    [main] = translate(stream(message_delta(500)), streams)

    assert (sub["message_id"], sub["output_tokens"]) == ("sub-1", 30)
    assert (main["message_id"], main["output_tokens"]) == ("main-1", 500)


def test_session_reports_a_responses_final_tokens_after_its_partial_ones():
    async def fake_query(prompt, options):
        yield stream(message_start("msg-1"))
        yield assistant("Writing the file", usage={**USAGE, "output_tokens": 16})
        yield stream(message_delta(386))
        yield result_message()

    usage = [(e["message_id"], e["output_tokens"]) for e in run(fake_query) if e["type"] == "usage"]

    assert usage == [("msg-1", 16), ("msg-1", 386)]


def run(query_fn):
    events = []
    asyncio.run(run_session(StartRequest.parse(START), events.append, query_fn))
    return events


def test_session_events_are_streamed_in_order():
    async def fake_query(prompt, options):
        assert prompt == "Add a README"
        yield SystemMessage(subtype="init", data={"session_id": "s-1"})
        yield AssistantMessage(content=[TextBlock(text="Hi")], model="m")
        yield result_message()

    assert [e["type"] for e in run(fake_query)] == ["session_started", "message", "result"]


def test_sdk_failure_is_reported_as_an_error_event():
    async def failing_query(prompt, options):
        yield SystemMessage(subtype="init", data={"session_id": "s-1"})
        raise RuntimeError("CLI not found")

    events = run(failing_query)

    assert events[-1] == {"type": "error", "message": "RuntimeError: CLI not found"}


def test_session_without_a_result_is_an_error():
    async def silent_query(prompt, options):
        yield SystemMessage(subtype="init", data={"session_id": "s-1"})

    assert run(silent_query)[-1]["type"] == "error"
