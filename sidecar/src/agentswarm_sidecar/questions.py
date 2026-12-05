"""The ``ask_person`` tool: how the agent leaves a decision to a person.

The agent asks its open questions in one call, each with the options it sees and the ones it
recommends, and ends its turn. The questions ride on the session's ``result`` event; the worker
keeps the session, and the person's answers resume it as its next message.
"""

from __future__ import annotations

from typing import Any

from claude_agent_sdk import McpSdkServerConfig, create_sdk_mcp_server, tool

SERVER = "agentswarm"
TOOL = "ask_person"
QUALIFIED_NAME = f"mcp__{SERVER}__{TOOL}"

MAX_QUESTIONS = 4
MIN_OPTIONS = 2
MAX_OPTIONS = 5

DESCRIPTION = (
    "Leave decisions to a person: the one who gave you this task. Use it only for a choice that changes "
    "the outcome and that neither the task, the code nor the repository's conventions settle; decide "
    "minor choices yourself. Ask all your open questions in one call, each with the options you see and "
    "the one you recommend (with multi_select, any you recommend). After the call, end your turn at once "
    "without further changes: the answers arrive as your next message, however long that takes."
)

INPUT_SCHEMA: dict[str, Any] = {
    "type": "object",
    "properties": {
        "questions": {
            "type": "array",
            "minItems": 1,
            "maxItems": MAX_QUESTIONS,
            "items": {
                "type": "object",
                "properties": {
                    "id": {"type": "string", "description": "A short id, unique among these questions."},
                    "question": {"type": "string", "description": "The question, as the person reads it."},
                    "context": {"type": "string", "description": "Why it matters, what it affects."},
                    "multi_select": {
                        "type": "boolean",
                        "description": "True if any number of the options may be chosen together.",
                    },
                    "options": {
                        "type": "array",
                        "minItems": MIN_OPTIONS,
                        "maxItems": MAX_OPTIONS,
                        "items": {
                            "type": "object",
                            "properties": {
                                "id": {"type": "string", "description": "A short id, unique within the question."},
                                "label": {"type": "string", "description": "The option in a few words."},
                                "description": {"type": "string", "description": "What choosing it means."},
                                "recommended": {"type": "boolean", "description": "True for the option you recommend."},
                            },
                            "required": ["id", "label"],
                        },
                    },
                },
                "required": ["id", "question", "options"],
            },
        }
    },
    "required": ["questions"],
}


class QuestionError(ValueError):
    """The agent's questions are malformed; the message tells it what to fix."""


def _text(obj: dict[str, Any], key: str, where: str, required: bool = True) -> str | None:
    value = obj.get(key)
    if value is None and not required:
        return None
    if not isinstance(value, str) or not value.strip():
        raise QuestionError(f"{where}: '{key}' must be a non-empty string")
    return value.strip()


def parse_questions(args: Any) -> list[dict[str, Any]]:
    """The questions of one call in the protocol's shape, or a ``QuestionError`` saying what is wrong."""
    questions = args.get("questions") if isinstance(args, dict) else None
    if not isinstance(questions, list) or not 1 <= len(questions) <= MAX_QUESTIONS:
        raise QuestionError(f"'questions' must list 1 to {MAX_QUESTIONS} questions")

    parsed: list[dict[str, Any]] = []
    for index, question in enumerate(questions, start=1):
        if not isinstance(question, dict):
            raise QuestionError(f"question {index} must be an object")
        qid = _text(question, "id", f"question {index}")
        where = f"question '{qid}'"
        multi = question.get("multi_select", False)
        if not isinstance(multi, bool):
            raise QuestionError(f"{where}: 'multi_select' must be true or false")

        options = question.get("options")
        if not isinstance(options, list) or not MIN_OPTIONS <= len(options) <= MAX_OPTIONS:
            raise QuestionError(f"{where}: 'options' must list {MIN_OPTIONS} to {MAX_OPTIONS} options")
        parsed_options = []
        for position, option in enumerate(options, start=1):
            if not isinstance(option, dict):
                raise QuestionError(f"{where}: option {position} must be an object")
            oid = _text(option, "id", f"{where}, option {position}")
            recommended = option.get("recommended", False)
            if not isinstance(recommended, bool):
                raise QuestionError(f"{where}, option '{oid}': 'recommended' must be true or false")
            entry: dict[str, Any] = {"id": oid, "label": _text(option, "label", f"{where}, option '{oid}'")}
            if description := _text(option, "description", f"{where}, option '{oid}'", required=False):
                entry["description"] = description
            entry["recommended"] = recommended
            parsed_options.append(entry)

        if len({o["id"] for o in parsed_options}) != len(parsed_options):
            raise QuestionError(f"{where}: option ids must be unique")
        recommended_count = sum(o["recommended"] for o in parsed_options)
        if not multi and recommended_count != 1:
            raise QuestionError(f"{where}: recommend exactly one option, since only one can be chosen")

        entry_q: dict[str, Any] = {"id": qid, "question": _text(question, "question", where)}
        if context := _text(question, "context", where, required=False):
            entry_q["context"] = context
        entry_q["multi_select"] = multi
        entry_q["options"] = parsed_options
        parsed.append(entry_q)

    if len({q["id"] for q in parsed}) != len(parsed):
        raise QuestionError("question ids must be unique")
    return parsed


class Questions:
    """What the agent asked in one session, in order."""

    def __init__(self) -> None:
        self.asked: list[dict[str, Any]] = []

    def ask(self, args: Any) -> list[dict[str, Any]]:
        parsed = parse_questions(args)
        taken = {q["id"] for q in self.asked}
        if clash := [q["id"] for q in parsed if q["id"] in taken]:
            raise QuestionError(f"already asked: {', '.join(clash)}")
        self.asked.extend(parsed)
        return parsed


def _reply(text: str, is_error: bool = False) -> dict[str, Any]:
    reply: dict[str, Any] = {"content": [{"type": "text", "text": text}]}
    if is_error:
        reply["is_error"] = True
    return reply


async def handle_ask(questions: Questions, args: Any) -> dict[str, Any]:
    """The tool's answer to one call: a confirmation, or what to fix."""
    try:
        parsed = questions.ask(args)
    except QuestionError as exc:
        return _reply(f"The questions were not sent: {exc}. Fix them and call {TOOL} again.", is_error=True)
    return _reply(
        f"{len(parsed)} question(s) sent to a person. End your turn now, without further changes; "
        "the answers arrive as your next message."
    )


def ask_person_server(questions: Questions) -> McpSdkServerConfig:
    """An in-process MCP server with the ``ask_person`` tool, recording into ``questions``."""

    @tool(TOOL, DESCRIPTION, INPUT_SCHEMA)
    async def ask_person(args: dict[str, Any]) -> dict[str, Any]:
        return await handle_ask(questions, args)

    return create_sdk_mcp_server(SERVER, tools=[ask_person])
