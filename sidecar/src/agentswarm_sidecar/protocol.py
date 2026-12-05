"""Messages between the worker and the sidecar: JSON objects, one per line.

The worker writes a ``start`` request first and may later write ``cancel``. The
sidecar writes events: ``session_started``, ``message``, ``tool_use``, then
exactly one of ``result``, ``error`` or ``cancelled``, and exits.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any

from claude_agent_sdk import (
    AssistantMessage,
    ResultMessage,
    SystemMessage,
    TextBlock,
    ToolUseBlock,
)

Event = dict[str, Any]


class ProtocolError(ValueError):
    """A request from the worker is malformed."""


@dataclass(frozen=True)
class StartRequest:
    prompt: str
    cwd: str
    allowed_tools: list[str] = field(default_factory=list)
    permission_mode: str | None = None
    max_turns: int | None = None
    max_budget_usd: float | None = None
    model: str | None = None
    system_prompt_append: str | None = None
    resume_session_id: str | None = None

    @staticmethod
    def parse(obj: Any) -> StartRequest:
        if not isinstance(obj, dict) or obj.get("type") != "start":
            raise ProtocolError("the first line must be a 'start' request")
        prompt = obj.get("prompt")
        cwd = obj.get("cwd")
        if not isinstance(prompt, str) or not prompt.strip():
            raise ProtocolError("'prompt' must be a non-empty string")
        if not isinstance(cwd, str) or not cwd:
            raise ProtocolError("'cwd' must be a non-empty string")
        allowed = obj.get("allowed_tools") or []
        if not isinstance(allowed, list) or not all(isinstance(t, str) for t in allowed):
            raise ProtocolError("'allowed_tools' must be a list of strings")
        return StartRequest(
            prompt=prompt,
            cwd=cwd,
            allowed_tools=allowed,
            permission_mode=obj.get("permission_mode"),
            max_turns=obj.get("max_turns"),
            max_budget_usd=obj.get("max_budget_usd"),
            model=obj.get("model"),
            system_prompt_append=obj.get("system_prompt_append"),
            resume_session_id=obj.get("resume_session_id"),
        )


def translate(message: Any) -> list[Event]:
    """Turns one SDK message into the events the worker cares about."""
    if isinstance(message, SystemMessage):
        if message.subtype == "init" and message.data.get("session_id"):
            return [{"type": "session_started", "session_id": message.data["session_id"]}]
        return []

    if isinstance(message, AssistantMessage):
        events: list[Event] = []
        for block in message.content:
            if isinstance(block, TextBlock) and block.text.strip():
                events.append({"type": "message", "text": block.text})
            elif isinstance(block, ToolUseBlock):
                events.append({"type": "tool_use", "name": block.name})
        return events

    if isinstance(message, ResultMessage):
        usage = message.usage or {}
        input_tokens = sum(
            int(usage.get(key) or 0)
            for key in ("input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens")
        )
        return [
            {
                "type": "result",
                "session_id": message.session_id,
                "is_error": message.is_error,
                "subtype": message.subtype,
                "num_turns": message.num_turns,
                "cost_usd": message.total_cost_usd,
                "input_tokens": input_tokens,
                "output_tokens": int(usage.get("output_tokens") or 0),
                "text": message.result,
            }
        ]

    return []
