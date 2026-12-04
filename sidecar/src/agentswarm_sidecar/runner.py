"""Runs one agent session and reports it as protocol events."""

from __future__ import annotations

from collections.abc import AsyncIterator, Callable
from typing import Any

from claude_agent_sdk import ClaudeAgentOptions, query

from .protocol import Event, StartRequest, translate

QueryFn = Callable[..., AsyncIterator[Any]]
Emit = Callable[[Event], None]


def build_options(request: StartRequest) -> ClaudeAgentOptions:
    return ClaudeAgentOptions(
        cwd=request.cwd,
        allowed_tools=list(request.allowed_tools),
        permission_mode=request.permission_mode,  # type: ignore[arg-type]
        max_turns=request.max_turns,
        max_budget_usd=request.max_budget_usd,
        model=request.model,
        system_prompt=request.system_prompt,
        resume=request.resume_session_id,
    )


async def run_session(request: StartRequest, emit: Emit, query_fn: QueryFn = query) -> None:
    """Streams the session's events to ``emit``; ends with ``result`` or ``error``."""
    got_result = False
    try:
        async for message in query_fn(prompt=request.prompt, options=build_options(request)):
            for event in translate(message):
                got_result = got_result or event["type"] == "result"
                emit(event)
    except Exception as exc:  # noqa: BLE001 - every failure is reported to the worker
        emit({"type": "error", "message": f"{type(exc).__name__}: {exc}"})
        return

    if not got_result:
        emit({"type": "error", "message": "the session ended without a result"})
