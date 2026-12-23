"""Opt in with MONGODB_AUTOMATED_EMBEDDING_MODEL on Atlas with rank fusion."""

from __future__ import annotations

import asyncio
import os
import uuid
from typing import Any

import pytest
from pymongo import AsyncMongoClient

from agent_framework_mongodb import (
    EqualFilter,
    MongoDBRAGProvider,
    MongoDBRAGProviderOptions,
    MongoDBSearchMode,
)

pytestmark = pytest.mark.integration_rag_hybrid


async def test_hybrid_automated_embedding_retrieves_without_keyword_overlap() -> None:
    uri = os.getenv("MONGODB_URI")
    database = os.getenv("MONGODB_DATABASE")
    model = os.getenv("MONGODB_AUTOMATED_EMBEDDING_MODEL")
    if not uri or not database or not model:
        pytest.skip("Set MONGODB_URI, MONGODB_DATABASE and MONGODB_AUTOMATED_EMBEDDING_MODEL")

    async with AsyncMongoClient[dict[str, Any]](uri) as client:
        collection = client[database][f"af_auto_hybrid_test_{uuid.uuid4().hex}"]
        provider = MongoDBRAGProvider(
            MongoDBRAGProviderOptions(
                mode=MongoDBSearchMode.HYBRID_RRF,
                automated_embedding_model=model,
                vector_index_name="auto_vector",
                search_index_name="auto_text",
                filter=EqualFilter("tenant_id", "a"),
            ),
            collection=collection,
        )
        query = "What causes daytime darkness during lunar alignment?"
        try:
            # Only the vector branch can match the authorized passage.
            await collection.insert_many(
                [
                    {
                        "_id": "authorized",
                        "tenant_id": "a",
                        "content": "A solar eclipse happens when the Moon blocks sunlight.",
                    },
                    {"_id": "private", "tenant_id": "b", "content": query},
                ]
            )
            await provider.ensure_vector_search_index(wait_until_ready=True, timeout=300)
            await provider.ensure_search_index(wait_until_ready=True, timeout=300)
            async with asyncio.timeout(180):
                while not (results := await provider.search(query)):
                    await asyncio.sleep(5)
            assert [item.id for item in results] == ["authorized"]
        finally:
            await collection.drop()
