import asyncio

import pytest
from claude_agent_sdk import AssistantMessage, ResultMessage, TextBlock

from agentswarm_sidecar.protocol import StartRequest
from agentswarm_sidecar.questions import QuestionError, Questions, handle_ask, handle_propose_branch, parse_questions
from agentswarm_sidecar.runner import build_options, run_session

START = {"type": "start", "prompt": "Add a README", "cwd": "/work/t1"}


def question(**overrides):
    values = {
        "id": "format",
        "question": "Which format?",
        "context": "The README is the project's front page.",
        "options": [
            {"id": "md", "label": "Markdown", "description": "Rendered by the forge.", "recommended": True},
            {"id": "txt", "label": "Plain text"},
        ],
    }
    values.update(overrides)
    return values


def test_questions_are_put_into_the_protocols_shape():
    assert parse_questions({"questions": [question()]}) == [
        {
            "id": "format",
            "question": "Which format?",
            "context": "The README is the project's front page.",
            "multi_select": False,
            "options": [
                {"id": "md", "label": "Markdown", "description": "Rendered by the forge.", "recommended": True},
                {"id": "txt", "label": "Plain text", "recommended": False},
            ],
        }
    ]


def test_a_multi_select_question_may_recommend_any_number_of_options():
    options = [{"id": "a", "label": "A", "recommended": True}, {"id": "b", "label": "B", "recommended": True}]
    [parsed] = parse_questions({"questions": [question(multi_select=True, options=options)]})
    assert [o["recommended"] for o in parsed["options"]] == [True, True]

    none = [{"id": "a", "label": "A"}, {"id": "b", "label": "B"}]
    assert parse_questions({"questions": [question(multi_select=True, options=none)]})


@pytest.mark.parametrize(
    "args",
    [
        {},
        {"questions": []},
        {"questions": [question(id=f"q{i}") for i in range(5)]},
        {"questions": [question(), question()]},
        {"questions": [question(question=" ")]},
        {"questions": [question(options=[{"id": "md", "label": "Markdown", "recommended": True}])]},
        {"questions": [question(options=[{"id": "a", "label": "A"}, {"id": "b", "label": "B"}])]},
        {
            "questions": [
                question(
                    options=[{"id": "a", "label": "A", "recommended": True}, {"id": "b", "label": "B", "recommended": True}]
                )
            ]
        },
        {"questions": [question(options=[{"id": "a", "label": "A", "recommended": True}, {"id": "a", "label": "B"}])]},
        {"questions": [question(multi_select="yes")]},
    ],
)
def test_malformed_questions_are_refused(args):
    with pytest.raises(QuestionError):
        parse_questions(args)


def test_the_tool_records_good_questions_and_tells_the_agent_to_end_its_turn():
    questions = Questions()

    reply = asyncio.run(handle_ask(questions, {"questions": [question()]}))

    assert "is_error" not in reply
    assert "End your turn now" in reply["content"][0]["text"]
    assert [q["id"] for q in questions.asked] == ["format"]


def test_the_tool_tells_the_agent_what_to_fix_and_records_nothing():
    questions = Questions()

    reply = asyncio.run(handle_ask(questions, {"questions": [question(options=[])]}))

    assert reply["is_error"] is True
    assert "'options'" in reply["content"][0]["text"]
    assert questions.asked == []


def test_a_question_cannot_be_asked_twice_in_a_session():
    questions = Questions()
    questions.ask({"questions": [question()]})

    with pytest.raises(QuestionError):
        questions.ask({"questions": [question()]})


def test_the_session_offers_ask_person_instead_of_ask_user_question():
    options = build_options(StartRequest.parse(START))

    assert "mcp__agentswarm__ask_person" in options.allowed_tools
    assert options.disallowed_tools == ["AskUserQuestion"]
    assert list(options.mcp_servers) == ["agentswarm"]


def test_the_result_carries_the_questions_the_agent_asked():
    questions = Questions()

    async def asking_query(prompt, options):
        yield AssistantMessage(content=[TextBlock(text="I need a decision.")], model="m")
        # What the tool records when the agent calls it.
        await handle_ask(questions, {"questions": [question()]})
        yield result_message()

    events = []
    asyncio.run(run_session(StartRequest.parse(START), events.append, asking_query, questions))

    assert events[-1]["type"] == "result"
    assert [q["id"] for q in events[-1]["questions"]] == ["format"]


def test_a_result_without_questions_has_none():
    async def quiet_query(prompt, options):
        yield result_message()

    events = []
    asyncio.run(run_session(StartRequest.parse(START), events.append, quiet_query))

    assert "questions" not in events[-1]


UNNAMED = {"app": "the template 'agent/{issue}-{slug}' needs {issue}, and the task has no issue"}


def proposal(**overrides):
    values = {
        "repository": "app",
        "candidates": [{"name": "fix/retry-push", "why": "fix/<slug>, as CONTRIBUTING asks"}, {"name": "retry-push"}],
    }
    values.update(overrides)
    return values


def test_a_branch_name_proposal_becomes_a_branch_name_question_with_the_templates_reason():
    questions = Questions(UNNAMED)

    reply = asyncio.run(handle_propose_branch(questions, proposal()))

    assert "End your turn now" in reply["content"][0]["text"]
    assert questions.asked == [
        {
            "id": "branch:app",
            "question": "Which name should the task branch in 'app' have?",
            "context": f"The branch template gave no name: {UNNAMED['app']}. "
            "Choose a proposed name or write your own in the note.",
            "multi_select": False,
            "kind": "branch_name",
            "repository": "app",
            "options": [
                {
                    "id": "name-1",
                    "label": "fix/retry-push",
                    "description": "fix/<slug>, as CONTRIBUTING asks",
                    "recommended": True,
                },
                {"id": "name-2", "label": "retry-push", "recommended": False},
            ],
        }
    ]


def test_the_agent_is_told_which_repositories_still_need_a_proposal():
    questions = Questions({**UNNAMED, "lib": "too long"})

    reply = asyncio.run(handle_propose_branch(questions, proposal()))

    assert "Propose names for these too" in reply["content"][0]["text"]
    assert "lib" in reply["content"][0]["text"]
    assert questions.unproposed() == ["lib"]


@pytest.mark.parametrize(
    "args",
    [
        proposal(repository="other"),
        proposal(candidates=[]),
        proposal(candidates=[{"name": "fix it"}]),
        proposal(candidates=[{"name": "a"}, {"name": "a"}]),
        proposal(candidates=[{"name": f"n{i}"} for i in range(6)]),
        proposal(candidates=["fix/x"]),
    ],
)
def test_malformed_branch_name_proposals_are_refused(args):
    questions = Questions(UNNAMED)

    reply = asyncio.run(handle_propose_branch(questions, args))

    assert reply["is_error"] is True
    assert questions.asked == []


def test_a_branch_needs_one_proposal_only():
    questions = Questions(UNNAMED)
    questions.propose_branch(proposal())

    with pytest.raises(QuestionError):
        questions.propose_branch(proposal())


def test_the_session_offers_the_branch_tool_only_while_a_branch_needs_a_name():
    assert "mcp__agentswarm__propose_branch_name" not in build_options(StartRequest.parse(START)).allowed_tools

    request = StartRequest.parse({**START, "unnamed_branches": [{"repository": "app", "reason": "no issue"}]})

    assert request.unnamed_branches == {"app": "no issue"}
    assert "mcp__agentswarm__propose_branch_name" in build_options(request).allowed_tools


def result_message():
    return ResultMessage(
        subtype="success",
        duration_ms=10,
        duration_api_ms=8,
        is_error=False,
        num_turns=1,
        session_id="s-1",
        result="Asked.",
    )
