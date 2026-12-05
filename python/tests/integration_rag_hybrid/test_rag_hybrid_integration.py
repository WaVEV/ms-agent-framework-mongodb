from __future__ import annotations

import asyncio
import os
import uuid
from collections.abc import Awaitable, Sequence
from typing import Any

import pytest
from agent_framework import Embedding, GeneratedEmbeddings
from pymongo import AsyncMongoClient

from agent_framework_mongodb import (
    EqualFilter,
    MongoDBCapabilityError,
    MongoDBRAGParentOptions,
    MongoDBRAGProvider,
    MongoDBRAGProviderOptions,
    MongoDBRAGResult,
    MongoDBSearchMode,
)

pytestmark = pytest.mark.integration_rag_hybrid


class IntegrationEmbeddingGenerator:
    additional_properties: dict[str, Any] = {}

    async def _generate(self, values: Sequence[str]) -> GeneratedEmbeddings[list[float], Any]:
        return GeneratedEmbeddings([Embedding(vector=[1.0, 0.0, 0.0]) for _ in values])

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
        pytest.skip(
            "MONGODB_URI and MONGODB_DATABASE are required for integration-rag-hybrid tests"
        )
    return uri, database


async def test_hybrid_rrf_deduplicates_weights_and_excludes_cross_tenant_candidates(
    mongodb_settings: tuple[str, str],
) -> None:
    uri, database_name = mongodb_settings
    unique = uuid.uuid4().hex
    collection_name = f"af_rag_hybrid_test_{unique}"
    vector_index = f"af_rag_hybrid_vector_{unique}"
    search_index = f"af_rag_hybrid_search_{unique}"
    client: AsyncMongoClient[dict[str, Any]] = AsyncMongoClient(uri)
    collection = client[database_name][collection_name]

    def provider(vector_weight: float, text_weight: float) -> MongoDBRAGProvider:
        return MongoDBRAGProvider(
            MongoDBRAGProviderOptions(
                mode=MongoDBSearchMode.HYBRID_RRF,
                vector_dimensions=3,
                vector_index_name=vector_index,
                search_index_name=search_index,
                filter=EqualFilter("tenant_id", "tenant-a"),
                top_k=3,
                num_candidates=10,
                vector_weight=vector_weight,
                text_weight=text_weight,
            ),
            embedding_generator=IntegrationEmbeddingGenerator(),
            collection=collection,
        )

    vector_favored = provider(10.0, 0.0)
    text_favored = provider(0.0, 10.0)
    parent_search = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=MongoDBSearchMode.HYBRID_RRF,
            vector_dimensions=3,
            vector_index_name=vector_index,
            search_index_name=search_index,
            filter=EqualFilter("tenant_id", "tenant-a"),
            top_k=1,
            num_candidates=10,
            parent=MongoDBRAGParentOptions(),
        ),
        embedding_generator=IntegrationEmbeddingGenerator(),
        collection=collection,
    )
    try:
        await collection.insert_many(
            [
                {
                    "_id": "vector-first",
                    "tenant_id": "tenant-a",
                    "content": "semantic-only material",
                    "embedding": [1.0, 0.0, 0.0],
                },
                {
                    "_id": "text-first",
                    "tenant_id": "tenant-a",
                    "content": "hybridkeyword",
                    "embedding": [0.0, 1.0, 0.0],
                },
                {
                    "_id": "both-branches",
                    "tenant_id": "tenant-a",
                    "content": (
                        "filler filler filler filler filler hybridkeyword "
                        "filler filler filler filler filler"
                    ),
                    "embedding": [0.8, 0.6, 0.0],
                },
                {
                    "_id": "forbidden",
                    "tenant_id": "tenant-b",
                    "content": "hybridkeyword hybridkeyword hybridkeyword hybridkeyword",
                    "embedding": [1.0, 0.0, 0.0],
                },
            ]
        )
        await parent_search.ensure_vector_search_index(
            wait_until_ready=True,
            timeout=180,
            poll_interval=2,
        )
        await parent_search.ensure_search_index(
            wait_until_ready=True,
            timeout=180,
            poll_interval=2,
        )
        try:
            await vector_favored.validate_capabilities(refresh=True)
            vector_results = await vector_favored.search("hybridkeyword")
            text_results = await text_favored.search("hybridkeyword")
        except MongoDBCapabilityError as exc:
            pytest.skip(
                "native hybrid deployment capability positively detected as unavailable: "
                f"{type(exc).__name__}: {exc}"
            )

        assert vector_results[0].id == "vector-first"
        assert text_results[0].id == "text-first"
        assert vector_results[0].id != text_results[0].id
        for results in (vector_results, text_results):
            identifiers = [result.id for result in results]
            assert "forbidden" not in identifiers
            assert identifiers.count("both-branches") == 1
            assert len(identifiers) == len(set(identifiers))
            assert all(result.score > 0 for result in results)

        await collection.insert_many(
            [
                {
                    "_id": "same-collection-parent",
                    "tenant_id": "tenant-a",
                    "record_type": "parent",
                    "content": "parentkeyword parentkeyword parentkeyword",
                    "embedding": [1.0, 0.0, 0.0],
                },
                {
                    "_id": "same-collection-child",
                    "parent_id": "same-collection-parent",
                    "tenant_id": "tenant-a",
                    "record_type": "child",
                    "content": "parentkeyword",
                    "embedding": [0.9, 0.435889894, 0.0],
                },
            ]
        )
        try:
            parent_results = []
            for _ in range(60):
                parent_results = await parent_search.search("parentkeyword")
                if parent_results:
                    break
                await asyncio.sleep(2)
        except MongoDBCapabilityError as exc:
            pytest.skip(
                "native hybrid deployment capability positively detected as unavailable: "
                f"{type(exc).__name__}: {exc}"
            )
        assert [(result.id, result.text) for result in parent_results] == [
            (
                "same-collection-parent",
                "parentkeyword parentkeyword parentkeyword",
            )
        ]
    finally:
        assert collection_name.startswith("af_rag_hybrid_test_")
        await client[database_name].drop_collection(collection_name)
        await vector_favored.close()
        await text_favored.close()
        await parent_search.close()
        await client.close()


async def test_automated_hybrid_rrf_queries_text_and_preserves_tenant_filter(
    mongodb_settings: tuple[str, str],
) -> None:
    model = os.getenv("MONGODB_TEST_AUTOMATED_EMBEDDING_MODEL")
    if not model:
        pytest.skip("Set MONGODB_TEST_AUTOMATED_EMBEDDING_MODEL on a compatible deployment.")

    uri, database_name = mongodb_settings
    collection_name = f"af_rag_hybrid_auto_test_{uuid.uuid4().hex}"
    async with AsyncMongoClient[dict[str, Any]](uri) as client:
        database = client[database_name]
        collection = database[collection_name]
        provider = MongoDBRAGProvider(
            MongoDBRAGProviderOptions(
                mode=MongoDBSearchMode.HYBRID_RRF,
                automated_embedding_model=model,
                vector_index_name="auto_vector",
                search_index_name="hybrid_text",
                filter=EqualFilter("tenant_id", "tenant-a"),
            ),
            collection=collection,
        )
        try:
            await collection.insert_many(
                [
                    {"_id": "both-branches", "tenant_id": "tenant-a", "content": "penguin"},
                    {
                        "_id": "semantic-only",
                        "tenant_id": "tenant-a",
                        "content": "Flightless aquatic birds live near Antarctica.",
                    },
                    {"_id": "forbidden", "tenant_id": "tenant-b", "content": "penguin"},
                ]
            )
            await provider.ensure_vector_search_index(wait_until_ready=True, timeout=180)
            await provider.ensure_search_index(wait_until_ready=True, timeout=180)

            results: list[MongoDBRAGResult] = []
            for _ in range(30):
                results = await provider.search("penguin")
                if any(result.id == "semantic-only" for result in results):
                    break
                await asyncio.sleep(2)

            assert sorted(str(result.id) for result in results) == [
                "both-branches",
                "semantic-only",
            ]
        finally:
            await database.drop_collection(collection_name)
