"""Runs one agent session and reports it as protocol events."""

from __future__ import annotations

from collections.abc import AsyncIterator, Callable
from typing import Any

from claude_agent_sdk import ClaudeAgentOptions, query

from .protocol import Event, ResponseStreams, StartRequest, translate
from .questions import SERVER, Questions, ask_person_server, tool_names

QueryFn = Callable[..., AsyncIterator[Any]]
Emit = Callable[[Event], None]


def build_options(request: StartRequest, questions: Questions | None = None) -> ClaudeAgentOptions:
    """Claude Code's own system prompt with the worker's rules appended, and the repository's
    project settings and CLAUDE.md, but none of the settings of the account the worker runs as.
    The agent asks a person through ``ask_person``, which records into ``questions``; Claude Code's
    own AskUserQuestion has nobody to answer it here. While a task branch has no name, the agent
    proposes one through ``propose_branch_name``."""
    system_prompt: dict[str, str] = {"type": "preset", "preset": "claude_code"}
    if request.system_prompt_append:
        system_prompt["append"] = request.system_prompt_append
    questions = questions or Questions(request.unnamed_branches)
    return ClaudeAgentOptions(
        cwd=request.cwd,
        allowed_tools=[*request.allowed_tools, *tool_names(questions)],
        disallowed_tools=["AskUserQuestion"],
        mcp_servers={SERVER: ask_person_server(questions)},
        permission_mode=request.permission_mode,  # type: ignore[arg-type]
        max_turns=request.max_turns,
        max_budget_usd=request.max_budget_usd,
        model=request.model,
        system_prompt=system_prompt,  # type: ignore[arg-type]
        setting_sources=["project"],
        resume=request.resume_session_id,
        # For the final token counts of each response; see ResponseStreams.
        include_partial_messages=True,
    )


async def run_session(
    request: StartRequest, emit: Emit, query_fn: QueryFn = query, questions: Questions | None = None
) -> None:
    """Streams the session's events to ``emit``; ends with ``result`` or ``error``. A result
    carries the questions the agent asked a person, if it asked any."""
    got_result = False
    last_usage: Event | None = None
    streams = ResponseStreams()
    questions = questions or Questions(request.unnamed_branches)
    try:
        async for message in query_fn(prompt=request.prompt, options=build_options(request, questions)):
            for event in translate(message, streams):
                if event["type"] == "usage":
                    # The messages of one response repeat its usage; one copy is enough.
                    if event == last_usage:
                        continue
                    last_usage = event
                if event["type"] == "result":
                    got_result = True
                    if questions.asked:
                        event["questions"] = questions.asked
                emit(event)
    except Exception as exc:  # noqa: BLE001 - every failure is reported to the worker
        emit({"type": "error", "message": f"{type(exc).__name__}: {exc}"})
        return

    if not got_result:
        emit({"type": "error", "message": "the session ended without a result"})
