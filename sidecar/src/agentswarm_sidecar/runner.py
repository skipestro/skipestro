"""Runs one agent session and reports it as protocol events."""

from __future__ import annotations

from collections.abc import AsyncIterator, Callable
from typing import Any

from claude_agent_sdk import ClaudeAgentOptions, query

from .protocol import Event, StartRequest, translate

QueryFn = Callable[..., AsyncIterator[Any]]
Emit = Callable[[Event], None]


def build_options(request: StartRequest) -> ClaudeAgentOptions:
    """Claude Code's own system prompt with the worker's rules appended, and the repository's
    project settings and CLAUDE.md, but none of the settings of the account the worker runs as."""
    system_prompt: dict[str, str] = {"type": "preset", "preset": "claude_code"}
    if request.system_prompt_append:
        system_prompt["append"] = request.system_prompt_append
    return ClaudeAgentOptions(
        cwd=request.cwd,
        allowed_tools=list(request.allowed_tools),
        permission_mode=request.permission_mode,  # type: ignore[arg-type]
        max_turns=request.max_turns,
        max_budget_usd=request.max_budget_usd,
        model=request.model,
        system_prompt=system_prompt,  # type: ignore[arg-type]
        setting_sources=["project"],
        resume=request.resume_session_id,
    )


async def run_session(request: StartRequest, emit: Emit, query_fn: QueryFn = query) -> None:
    """Streams the session's events to ``emit``; ends with ``result`` or ``error``."""
    got_result = False
    last_usage: Event | None = None
    try:
        async for message in query_fn(prompt=request.prompt, options=build_options(request)):
            for event in translate(message):
                if event["type"] == "usage":
                    # The messages of one response repeat its usage; one copy is enough.
                    if event == last_usage:
                        continue
                    last_usage = event
                got_result = got_result or event["type"] == "result"
                emit(event)
    except Exception as exc:  # noqa: BLE001 - every failure is reported to the worker
        emit({"type": "error", "message": f"{type(exc).__name__}: {exc}"})
        return

    if not got_result:
        emit({"type": "error", "message": "the session ended without a result"})
