import asyncio

import pytest
from claude_agent_sdk import (
    AssistantMessage,
    ResultMessage,
    SystemMessage,
    TextBlock,
    ToolUseBlock,
)

from agentswarm_sidecar.protocol import ProtocolError, StartRequest, translate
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
    assert options.allowed_tools == ["Read", "Edit"]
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


def test_result_sums_all_input_tokens():
    [event] = translate(result_message())

    assert event == {
        "type": "result",
        "session_id": "s-1",
        "is_error": False,
        "subtype": "success",
        "num_turns": 3,
        "cost_usd": 0.12,
        "input_tokens": 125,
        "output_tokens": 40,
        "text": "Done.",
    }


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
