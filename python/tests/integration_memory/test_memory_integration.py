from __future__ import annotations

import os
import uuid
from collections.abc import Awaitable, Sequence
from datetime import UTC, datetime, timedelta
from typing import Any

import pytest
from agent_framework import Embedding, GeneratedEmbeddings, Message
from pymongo import AsyncMongoClient

from agent_framework_mongodb import MongoDBMemoryContextProvider

pytestmark = pytest.mark.integration_memory


class IntegrationEmbeddingGenerator:
    additional_properties: dict[str, Any] = {}

    async def _generate(self, values: Sequence[str]) -> GeneratedEmbeddings[list[float], Any]:
        vectors = [
            [1.0, 0.0, 0.0] if "blue" in value.lower() else [0.0, 1.0, 0.0] for value in values
        ]
        return GeneratedEmbeddings([Embedding(vector=vector) for vector in vectors])

    def get_embeddings(
        self,
        values: Sequence[str],
        *,
        options: Any | None = None,
    ) -> Awaitable[GeneratedEmbeddings[list[float], Any]]:
        del options
        return self._generate(values)


@pytest.fixture
def mongodb_settings() -> tuple[str, str]:
    uri = os.getenv("MONGODB_URI")
    database = os.getenv("MONGODB_DATABASE")
    if not uri or not database:
        pytest.skip("MONGODB_URI and MONGODB_DATABASE are required for integration-memory tests")
    return uri, database


async def test_memory_storage_retrieval_and_targeted_cleanup(
    mongodb_settings: tuple[str, str],
) -> None:
    uri, database_name = mongodb_settings
    collection_name = f"af_memory_test_{uuid.uuid4().hex}"
    client: AsyncMongoClient[dict[str, Any]] = AsyncMongoClient(uri)
    provider = MongoDBMemoryContextProvider(
        IntegrationEmbeddingGenerator(),
        mongo_client=client,
        database_name=database_name,
        collection_name=collection_name,
        vector_dimensions=3,
        application_id="integration-memory",
        user_id="user-a",
        num_candidates=10,
    )
    other_tenant_provider = MongoDBMemoryContextProvider(
        IntegrationEmbeddingGenerator(),
        mongo_client=client,
        database_name=database_name,
        collection_name=collection_name,
        vector_dimensions=3,
        application_id="integration-memory",
        user_id="user-b",
        num_candidates=10,
    )
    try:
        await provider.store(
            [Message("user", ["Remember that blue is preferred."], message_id="fixture-1")],
            session_id="session-a",
        )
        await other_tenant_provider.store(
            [
                Message(
                    "user",
                    ["Cross-tenant blue must never be returned."],
                    message_id="fixture-cross-tenant",
                )
            ],
            session_id="session-b",
        )
        await client[database_name][collection_name].insert_one(
            {
                "_id": "legacy-system",
                "role": "system",
                "content": "Legacy configuration note about blue.",
                "created_at": datetime.now(UTC),
                "content_embedding": [1.0, 0.0, 0.0],
                "application_id": "integration-memory",
                "user_id": "user-a",
            }
        )
        await provider.ensure_vector_search_index(wait_until_ready=True, timeout=120)
        results = await provider.search("blue", exact=True, max_results=10)
        assert [message.text for message in results] == ["Remember that blue is preferred."]
        assert await provider.clear_session("session-a") == 1
        assert await other_tenant_provider.clear_session("session-b") == 1
    finally:
        assert collection_name.startswith("af_memory_test_")
        await client[database_name].drop_collection(collection_name)
        await provider.close()
        await other_tenant_provider.close()
        await client.close()


async def test_content_administration_preserves_other_users(
    mongodb_settings: tuple[str, str],
) -> None:
    uri, database_name = mongodb_settings
    collection_name = f"af_memory_test_{uuid.uuid4().hex}"
    async with AsyncMongoClient[dict[str, Any]](uri) as client:
        collection = client[database_name][collection_name]

        def provider(user_id: str | None) -> MongoDBMemoryContextProvider:
            return MongoDBMemoryContextProvider(
                IntegrationEmbeddingGenerator(),
                collection=collection,
                vector_dimensions=3,
                application_id="app",
                user_id=user_id,
            )

        first, other, shared = provider("first"), provider("other"), provider(None)
        try:
            start = datetime.now(UTC) - timedelta(seconds=1)
            for memory in (first, other, shared):
                assert (
                    await memory.store(
                        [Message("user", [memory.user_id or "shared"], message_id="same-id")],
                        session_id="same-session",
                    )
                    == 1
                )
                assert await memory.store([Message("user", ["legacy"])]) == 1
            end = datetime.now(UTC) + timedelta(seconds=1)

            for memory in (first, other, shared):
                page = await memory.list_memories(session_id="same-session")
                assert [(item.text, item.message_id) for item in page.items] == [
                    (memory.user_id or "shared", "same-id")
                ]

            assert await first.delete_by_message_id("same-id", session_id="same-session") == 1
            assert await shared.delete_by_time_range(start, end) == 2
            assert [
                (item.text, item.message_id) for item in (await first.list_memories()).items
            ] == [("legacy", None)]
            assert {item.text for item in (await other.list_memories()).items} == {
                "other",
                "legacy",
            }
        finally:
            await collection.drop()


async def test_exact_memory_scope_preserves_existing_sparse_documents(
    mongodb_settings: tuple[str, str],
) -> None:
    uri, database_name = mongodb_settings
    collection_name = f"af_memory_test_{uuid.uuid4().hex}"
    async with AsyncMongoClient[dict[str, Any]](uri) as client:
        collection = client[database_name][collection_name]
        app = MongoDBMemoryContextProvider(
            IntegrationEmbeddingGenerator(),
            collection=collection,
            vector_dimensions=3,
            application_id="app",
        )
        user = MongoDBMemoryContextProvider(
            IntegrationEmbeddingGenerator(),
            collection=collection,
            vector_dimensions=3,
            application_id="app",
            user_id="user-a",
        )
        user_without_app = MongoDBMemoryContextProvider(
            IntegrationEmbeddingGenerator(),
            collection=collection,
            vector_dimensions=3,
            user_id="user-a",
        )
        scopes = {
            "shared-a": {"application_id": "app", "session_id": "session-a"},
            "shared-b": {"application_id": "app", "session_id": "session-b", "user_id": None},
            "shared-null": {"application_id": "app", "agent_id": None, "user_id": None},
            "user-a": {"application_id": "app", "user_id": "user-a"},
            "user-a-session-b": {
                "application_id": "app",
                "agent_id": None,
                "user_id": "user-a",
                "session_id": "session-b",
            },
            "user-b": {"application_id": "app", "user_id": "user-b"},
            "agent": {"application_id": "app", "agent_id": "agent-a"},
            "user-agent": {"application_id": "app", "agent_id": "agent-a", "user_id": "user-a"},
            "user-other-app": {"application_id": "other", "user_id": "user-a"},
            "user-no-app": {"user_id": "user-a"},
            "user-null-app": {"application_id": None, "user_id": "user-a"},
        }
        try:
            created_at = datetime.now(UTC)
            await collection.insert_many(
                [
                    {
                        "_id": memory_id,
                        "role": "user",
                        "content": memory_id,
                        "created_at": created_at,
                        "session_id": "session-a",
                        app.vector_field: [1.0, 0.0, 0.0],
                        **scope,
                    }
                    for memory_id, scope in scopes.items()
                ]
            )
            await app.ensure_vector_search_index(wait_until_ready=True, timeout=120)

            for exact in (False, True):
                assert {m.text for m in await app.search("blue", exact=exact)} == {
                    "shared-a",
                    "shared-b",
                    "shared-null",
                }
                assert {m.text for m in await user.search("blue", exact=exact)} == {
                    "user-a",
                    "user-a-session-b",
                }
                assert {m.text for m in await user_without_app.search("blue", exact=exact)} == {
                    "user-no-app",
                    "user-null-app",
                }
            assert {m.text for m in await app.search("blue", session_id="session-a")} == {
                "shared-a",
                "shared-null",
            }

            assert {item.memory_id for item in (await app.list_metadata()).items} == {
                "shared-a",
                "shared-b",
                "shared-null",
            }
            assert [
                item.memory_id for item in (await user.list_metadata(session_id="session-a")).items
            ] == ["user-a"]
            assert await app.delete_memory("user-a") == 0
            assert await app.clear_session("session-a") == 2
            assert await app.clear_session("session-a") == 0
            assert await app.delete_memory("shared-b") == 1
            assert await user.clear_user() == 2
            assert await user.clear_user() == 0

            remaining = await collection.distinct("_id")
            assert set(remaining) == scopes.keys() - {
                "shared-a",
                "shared-b",
                "shared-null",
                "user-a",
                "user-a-session-b",
            }
        finally:
            await collection.drop()
