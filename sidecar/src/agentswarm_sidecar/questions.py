"""The ``ask_person`` and ``propose_branch_name`` tools: how the agent leaves a decision to a person.

The agent asks its open questions in one call, each with the options it sees and the ones it
recommends, and ends its turn. The questions ride on the session's ``result`` event; the worker
keeps the session, and the person's answers resume it as its next message.

A task branch the master's template could not name is one such decision: the agent proposes names
for it through ``propose_branch_name``, which asks a question of the ``branch_name`` kind, and the
master takes the person's answer as the branch's name.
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


BRANCH_TOOL = "propose_branch_name"
BRANCH_QUALIFIED_NAME = f"mcp__{SERVER}__{BRANCH_TOOL}"
BRANCH_KIND = "branch_name"
MAX_CANDIDATES = MAX_OPTIONS

BRANCH_DESCRIPTION = (
    "Propose names for a task branch the swarm could not name from its template, for a person to choose "
    "from or replace. Look first at how the repository names branches: its CLAUDE.md, CONTRIBUTING and "
    "docs, and `git branch -r`. Offer up to five names that follow those conventions and that no branch "
    "has yet, the one you recommend first. Call it once per repository that needs a name, before any "
    "other work; then end your turn at once: the chosen name arrives as your next message."
)

BRANCH_INPUT_SCHEMA: dict[str, Any] = {
    "type": "object",
    "properties": {
        "repository": {"type": "string", "description": "The repository whose branch needs a name."},
        "candidates": {
            "type": "array",
            "minItems": 1,
            "maxItems": MAX_CANDIDATES,
            "items": {
                "type": "object",
                "properties": {
                    "name": {"type": "string", "description": "A branch name, such as fix/retry-push."},
                    "why": {"type": "string", "description": "Which convention it follows."},
                },
                "required": ["name"],
            },
        },
    },
    "required": ["repository", "candidates"],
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


def branch_question_id(repository: str) -> str:
    return f"branch:{repository}"


def parse_branch_proposal(args: Any, unnamed: dict[str, str]) -> dict[str, Any]:
    """The question a branch name proposal asks, or a ``QuestionError`` saying what is wrong.
    ``unnamed`` maps each repository whose branch needs a name to why the template gave none."""
    if not isinstance(args, dict):
        raise QuestionError("the arguments must be an object")
    repository = _text(args, "repository", "the proposal")
    if repository not in unnamed:
        needing = ", ".join(sorted(unnamed)) or "none"
        raise QuestionError(f"'{repository}' needs no branch name; these do: {needing}")

    candidates = args.get("candidates")
    if not isinstance(candidates, list) or not 1 <= len(candidates) <= MAX_CANDIDATES:
        raise QuestionError(f"'candidates' must list 1 to {MAX_CANDIDATES} names")
    options = []
    for position, candidate in enumerate(candidates, start=1):
        if not isinstance(candidate, dict):
            raise QuestionError(f"candidate {position} must be an object")
        name = _text(candidate, "name", f"candidate {position}")
        if any(c.isspace() for c in name):
            raise QuestionError(f"candidate '{name}' has a space; a branch name cannot")
        option: dict[str, Any] = {"id": f"name-{position}", "label": name}
        if why := _text(candidate, "why", f"candidate '{name}'", required=False):
            option["description"] = why
        option["recommended"] = position == 1
        options.append(option)
    if len({o["label"] for o in options}) != len(options):
        raise QuestionError("the candidates must differ")

    return {
        "id": branch_question_id(repository),
        "question": f"Which name should the task branch in '{repository}' have?",
        "context": f"The branch template gave no name: {unnamed[repository]}. "
        "Choose a proposed name or write your own in the note.",
        "multi_select": False,
        "kind": BRANCH_KIND,
        "repository": repository,
        "options": options,
    }


class Questions:
    """What the agent asked in one session, in order. ``unnamed`` maps each repository whose task branch
    has no name yet to why the template gave none."""

    def __init__(self, unnamed: dict[str, str] | None = None) -> None:
        self.asked: list[dict[str, Any]] = []
        self.unnamed: dict[str, str] = dict(unnamed or {})

    def ask(self, args: Any) -> list[dict[str, Any]]:
        parsed = parse_questions(args)
        self._add(parsed)
        return parsed

    def propose_branch(self, args: Any) -> dict[str, Any]:
        question = parse_branch_proposal(args, self.unnamed)
        self._add([question])
        return question

    def unproposed(self) -> list[str]:
        """The repositories still waiting for a branch name proposal."""
        asked = {q["id"] for q in self.asked}
        return sorted(r for r in self.unnamed if branch_question_id(r) not in asked)

    def _add(self, parsed: list[dict[str, Any]]) -> None:
        taken = {q["id"] for q in self.asked}
        if clash := [q["id"] for q in parsed if q["id"] in taken]:
            raise QuestionError(f"already asked: {', '.join(clash)}")
        self.asked.extend(parsed)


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


async def handle_propose_branch(questions: Questions, args: Any) -> dict[str, Any]:
    """The answer to one branch name proposal: what is left to propose, or what to fix."""
    try:
        questions.propose_branch(args)
    except QuestionError as exc:
        return _reply(f"The proposal was not sent: {exc}. Fix it and call {BRANCH_TOOL} again.", is_error=True)
    if remaining := questions.unproposed():
        return _reply(f"Proposal sent. Propose names for these too, then end your turn: {', '.join(remaining)}.")
    return _reply(
        "Proposal sent to a person. End your turn now, without further changes; the chosen name arrives as "
        "your next message."
    )


def ask_person_server(questions: Questions) -> McpSdkServerConfig:
    """An in-process MCP server with the ``ask_person`` tool, and ``propose_branch_name`` while a branch
    needs a name, recording into ``questions``."""

    @tool(TOOL, DESCRIPTION, INPUT_SCHEMA)
    async def ask_person(args: dict[str, Any]) -> dict[str, Any]:
        return await handle_ask(questions, args)

    @tool(BRANCH_TOOL, BRANCH_DESCRIPTION, BRANCH_INPUT_SCHEMA)
    async def propose_branch_name(args: dict[str, Any]) -> dict[str, Any]:
        return await handle_propose_branch(questions, args)

    tools = [ask_person, propose_branch_name] if questions.unnamed else [ask_person]
    return create_sdk_mcp_server(SERVER, tools=tools)


def tool_names(questions: Questions) -> list[str]:
    """The qualified names of the tools ``ask_person_server`` offers."""
    return [QUALIFIED_NAME, BRANCH_QUALIFIED_NAME] if questions.unnamed else [QUALIFIED_NAME]
