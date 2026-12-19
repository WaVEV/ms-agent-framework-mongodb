"""Opt in with MONGODB_AUTOMATED_EMBEDDING_MODEL on a supported Atlas deployment."""

from __future__ import annotations

import asyncio
import os
import uuid
from typing import Any

import pytest
from agent_framework import Message
from pymongo import AsyncMongoClient

from agent_framework_mongodb import MongoDBMemoryContextProvider, MongoDBVectorIndexDefinition

pytestmark = pytest.mark.integration_memory


async def test_atlas_embeds_plain_memory_text_and_isolates_users() -> None:
    uri = os.getenv("MONGODB_URI")
    database = os.getenv("MONGODB_DATABASE")
    model = os.getenv("MONGODB_AUTOMATED_EMBEDDING_MODEL")
    if not uri or not database or not model:
        pytest.skip("Set MONGODB_URI, MONGODB_DATABASE and MONGODB_AUTOMATED_EMBEDDING_MODEL")

    async with AsyncMongoClient[dict[str, Any]](uri) as client:
        collection = client[database][f"af_memory_auto_test_{uuid.uuid4().hex}"]
        providers = [
            MongoDBMemoryContextProvider(
                collection=collection,
                application_id="integration-memory",
                user_id=user,
                automated_embedding_model=model,
            )
            for user in ("alice", "bob")
        ]
        texts = ("My preferred database is MongoDB.", "My preferred database is Redis.")
        try:
            for provider, text in zip(providers, texts, strict=True):
                assert await provider.store([Message("user", [text])], session_id="shared") == 1
            assert await collection.count_documents({"content_embedding": {"$exists": True}}) == 0

            await providers[0].ensure_vector_search_index(wait_until_ready=True, timeout=300)
            index = await providers[0].validate_vector_search_index()
            assert isinstance(index.definition, MongoDBVectorIndexDefinition)
            assert index.definition.path == "content"
            assert index.definition.automated_embedding_model == model

            # A queryable index may still be embedding the documents.
            async with asyncio.timeout(180):
                for provider, text in zip(providers, texts, strict=True):
                    while not (results := await provider.search("preferred database")):
                        await asyncio.sleep(5)
                    assert [result.text for result in results] == [text]
        finally:
            await collection.drop()
