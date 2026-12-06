"""Messages between the worker and the sidecar: JSON objects, one per line.

The worker writes a ``start`` request first and may later write ``cancel``. The
sidecar writes events: ``session_started``, ``message``, ``tool_use`` and ``usage``
(the tokens of one model response, sent again as they grow), then exactly one of ``result``, ``error`` or
``cancelled``, and exits. A ``result`` lists the ``questions`` the agent asked a person, if any. A ``start``
may list ``unnamed_branches``, the repositories whose task branch has no name, each with the reason; the agent
proposes names for them, which come back as questions of the ``branch_name`` kind.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any

from claude_agent_sdk import (
    AssistantMessage,
    ResultMessage,
    StreamEvent,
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
    # Repository to why its task branch has no name: the agent proposes one for each.
    unnamed_branches: dict[str, str] = field(default_factory=dict)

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
        unnamed = obj.get("unnamed_branches") or []
        if not isinstance(unnamed, list) or not all(
            isinstance(b, dict) and isinstance(b.get("repository"), str) and isinstance(b.get("reason"), str)
            for b in unnamed
        ):
            raise ProtocolError("'unnamed_branches' must list objects with a 'repository' and a 'reason'")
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
            unnamed_branches={b["repository"]: b["reason"] for b in unnamed},
        )


class ResponseStreams:
    """Follows the stream events of the model's responses for their final token counts.

    The messages of a response carry its usage as it stood when each of its content blocks was
    complete, before the model finished: their output tokens fall short. The final counts come
    in the response's ``message_delta`` only, a stream event the SDK sends with
    ``include_partial_messages``. A response's id, model and input come in its ``message_start``;
    the main agent's responses and each subagent's stream apart, told by ``parent_tool_use_id``."""

    def __init__(self) -> None:
        self._open: dict[str | None, Event] = {}

    def usage_of(self, message: StreamEvent) -> Event | None:
        event = message.event
        stream = message.parent_tool_use_id
        if event.get("type") == "message_start":
            response = event.get("message") or {}
            if response.get("id"):
                self._open[stream] = {
                    "message_id": response["id"],
                    "model": response.get("model"),
                    "usage": dict(response.get("usage") or {}),
                }
            return None

        if event.get("type") != "message_delta" or stream not in self._open:
            return None

        response = self._open.pop(stream)
        # The delta's counts are the response's totals; a kind it leaves out stands as it started.
        usage = response["usage"] | {k: v for k, v in (event.get("usage") or {}).items() if v is not None}
        return usage_event(response["message_id"], response["model"], usage)


def translate(message: Any, streams: ResponseStreams | None = None) -> list[Event]:
    """Turns one SDK message into the events the worker cares about. Stream events count only for
    the final usage of each response, and only with ``streams`` to follow them."""
    if isinstance(message, StreamEvent):
        usage = streams.usage_of(message) if streams else None
        return [usage] if usage else []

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
    """The tokens of the model response a message belongs to, as they stood when the message
    was complete (``ResponseStreams`` gives the final ones). One response can arrive as several
    messages with the same id, so the master keys usage by it and keeps the larger count of
    each kind; a message without an id cannot be told apart from its siblings and is left out."""
    usage = message.usage
    if not usage or not message.message_id:
        return None
    return usage_event(message.message_id, message.model, usage)


def usage_event(message_id: str, model: str | None, usage: dict[str, Any]) -> Event:
    """A ``usage`` event from the API's usage of a response."""
    return {
        "type": "usage",
        "message_id": message_id,
        "model": model,
        "input_tokens": int(usage.get("input_tokens") or 0),
        "cache_creation_tokens": int(usage.get("cache_creation_input_tokens") or 0),
        "cache_read_tokens": int(usage.get("cache_read_input_tokens") or 0),
        "output_tokens": int(usage.get("output_tokens") or 0),
    }
