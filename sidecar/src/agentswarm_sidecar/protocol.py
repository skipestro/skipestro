"""Messages between the worker and the sidecar: JSON objects, one per line.

The worker writes a ``start`` request first and may later write ``cancel``. The
sidecar writes events: ``session_started``, ``message``, ``tool_use`` and ``usage``
(the tokens of one model response), then exactly one of ``result``, ``error`` or
``cancelled``, and exits. A ``result`` lists the ``questions`` the agent asked a person, if any.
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
        if usage := usage_of(message):
            events.append(usage)
        return events

    if isinstance(message, ResultMessage):
        return [
            {
                "type": "result",
                "session_id": message.session_id,
                "is_error": message.is_error,
                "subtype": message.subtype,
                "num_turns": message.num_turns,
                "text": message.result,
            }
        ]

    return []


def usage_of(message: AssistantMessage) -> Event | None:
    """The tokens of the model response a message belongs to. One response can arrive as several
    messages with the same id, so the master keys usage by it; a message without an id
    cannot be told apart from its siblings and is left out."""
    usage = message.usage
    if not usage or not message.message_id:
        return None
    return {
        "type": "usage",
        "message_id": message.message_id,
        "model": message.model,
        "input_tokens": int(usage.get("input_tokens") or 0),
        "cache_creation_tokens": int(usage.get("cache_creation_input_tokens") or 0),
        "cache_read_tokens": int(usage.get("cache_read_input_tokens") or 0),
        "output_tokens": int(usage.get("output_tokens") or 0),
    }
