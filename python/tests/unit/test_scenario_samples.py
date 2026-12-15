from __future__ import annotations

import asyncio
from typing import Any, cast
from unittest.mock import patch

import pytest
from agent_framework import Message

from agent_framework_mongodb import AndFilter, EqualFilter, InFilter, MongoDBRAGResult
from samples.memory_and_rag import FixtureChatClient
from samples.memory_quickstart import run_memory_quickstart
from samples.on_demand_retrieval_tool import build_retrieval_tool
from samples.structured_metadata_retrieval import RetrievalPlan


class StubRAGProvider:
    async def search(self, query: str) -> list[MongoDBRAGResult]:
        assert query == "authorized question"
        return [
            MongoDBRAGResult(
                id="source-1",
                text="authorized answer",
                score=1.0,
                metadata={},
                raw_document={},
                source_name="fixture",
            )
        ]


class StubMemoryProvider:
    def __init__(self) -> None:
        self.session_id = ""
        self.messages: list[Message] = []
        self.responses: list[list[Message]] = []
        self.cleared_sessions: list[str] = []
        self.events: list[str] = []

    async def __aenter__(self) -> StubMemoryProvider:
        return self

    async def __aexit__(self, *args: object) -> None:
        return None

    async def ensure_vector_search_index(self, *, wait_until_ready: bool) -> None:
        assert wait_until_ready
        self.events.append("ensure")

    async def store(self, messages: list[Message], *, session_id: str) -> None:
        assert messages
        assert session_id
        self.session_id = session_id
        self.messages = messages
        self.events.append("store")

    async def search(self, query: str, *, session_id: str, exact: bool) -> list[Message]:
        assert session_id == self.session_id
        assert query == "preferred database"
        assert exact
        self.events.append("search")
        return self.responses.pop(0) if self.responses else self.messages

    async def clear_session(self, session_id: str) -> None:
        self.cleared_sessions.append(session_id)


async def test_memory_quickstart_keep_preserves_the_sample_session() -> None:
    provider = StubMemoryProvider()

    await run_memory_quickstart(cast(Any, provider), keep=True)

    assert provider.events == ["ensure", "store", "search"]
    assert provider.cleared_sessions == []


async def test_memory_quickstart_waits_for_the_stored_message(
    capsys: pytest.CaptureFixture[str],
) -> None:
    provider = StubMemoryProvider()
    provider.responses = [[], [Message("user", ["unrelated"], message_id="other")]]

    with patch("samples.memory_quickstart.asyncio.sleep") as sleep:
        await run_memory_quickstart(cast(Any, provider))

    assert sleep.await_count == 2
    sleep.assert_awaited_with(1)
    assert capsys.readouterr().out.strip() == "MongoDB is my preferred database."
    assert provider.cleared_sessions == [provider.session_id]


async def test_memory_quickstart_cleans_up_after_visibility_timeout() -> None:
    provider = StubMemoryProvider()
    provider.responses = [[]]

    with patch("samples.memory_quickstart.asyncio.timeout", return_value=asyncio.timeout(0)):
        with pytest.raises(TimeoutError, match="not searchable within 30 seconds"):
            await run_memory_quickstart(cast(Any, provider))

    assert provider.cleared_sessions == [provider.session_id]


async def test_on_demand_tool_exposes_only_query_text() -> None:
    retrieval = build_retrieval_tool(cast(Any, StubRAGProvider()))

    assert retrieval.parameters()["properties"] == {"query": {"title": "Query", "type": "string"}}
    assert (
        await retrieval.invoke(
            arguments={"query": "authorized question"},
            skip_parsing=True,
        )
        == "[fixture] authorized answer"
    )


def test_structured_plan_translates_only_to_typed_filters() -> None:
    translated = RetrievalPlan(
        query="question",
        category="security",
        visibility=("public", "internal"),
    ).to_filter()

    assert translated == AndFilter(
        EqualFilter("metadata.category", "security"),
        InFilter("visibility", ("public", "internal")),
    )


async def test_memory_and_rag_fixture_reports_attributed_context() -> None:
    response = await FixtureChatClient().get_response(
        [
            Message(
                "system",
                ["memory"],
                additional_properties={"_attribution": {"source_id": "mongodb-memory"}},
            ),
            Message(
                "system",
                ["knowledge"],
                additional_properties={"_attribution": {"source_id": "mongodb-rag"}},
            ),
        ]
    )

    assert response.text == (
        "Fixture response observed attributed context from: mongodb-memory, mongodb-rag."
    )
