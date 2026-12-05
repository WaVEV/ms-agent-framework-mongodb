"""Store and query plain text with MongoDB Automated Embedding."""

from __future__ import annotations

import asyncio
import os
from collections.abc import Awaitable, Callable
from dataclasses import replace
from typing import Any, TypeVar
from uuid import uuid4

from agent_framework import Message
from pymongo import AsyncMongoClient

from agent_framework_mongodb import (
    EqualFilter,
    MongoDBMemoryContextProvider,
    MongoDBRAGProvider,
    MongoDBRAGProviderOptions,
    MongoDBSearchMode,
)

_T = TypeVar("_T")


def required_environment(name: str) -> str:
    value = os.getenv(name)
    if not value:
        raise RuntimeError(f"Set {name} before running the Automated Embedding quickstart.")
    return value


async def wait_for_results(search: Callable[[], Awaitable[list[_T]]]) -> list[_T]:
    # Search indexes can be queryable before newly written text is embedded.
    async with asyncio.timeout(90):
        while True:
            if results := await search():
                return results
            await asyncio.sleep(3)


async def main() -> None:
    uri = required_environment("MONGODB_URI")
    database = required_environment("MONGODB_DATABASE")
    model = os.getenv("MONGODB_AUTOMATED_EMBEDDING_MODEL", "voyage-4")
    scope = f"sample-auto-embedding-{uuid4().hex}"

    async with AsyncMongoClient[dict[str, Any]](uri) as client:
        memory = MongoDBMemoryContextProvider(
            automated_embedding_model=model,
            collection=client[database]["sample_auto_memory"],
            application_id="automated-embedding-quickstart",
            user_id=scope,
            index_name="sample_auto_memory_vector",
        )
        knowledge = client[database]["sample_auto_knowledge"]
        options = MongoDBRAGProviderOptions(
            mode=MongoDBSearchMode.HYBRID_RRF,
            automated_embedding_model=model,
            vector_index_name="sample_auto_knowledge_vector",
            search_index_name="sample_auto_knowledge_text",
            filter=EqualFilter("tenant_id", scope),
        )
        rag = MongoDBRAGProvider(options, collection=knowledge)
        try:
            await memory.store(
                [Message("user", ["My preferred database is MongoDB."])], session_id=scope
            )
            await knowledge.insert_one(
                {
                    "tenant_id": scope,
                    "content": "Automated Embedding indexes text and accepts text queries.",
                }
            )

            # Provision these indexes explicitly with an index-management identity.
            await memory.ensure_vector_search_index(wait_until_ready=True)
            await rag.ensure_vector_search_index(wait_until_ready=True)
            await rag.ensure_search_index(wait_until_ready=True)

            memories = await wait_for_results(lambda: memory.search("preferred database"))
            query = "Automated Embedding queries"
            vector_rag = MongoDBRAGProvider(
                replace(options, mode=MongoDBSearchMode.VECTOR_ANN, search_index_name=None),
                collection=knowledge,
            )
            # Confirm the RAG text has been embedded before running the hybrid query.
            await wait_for_results(lambda: vector_rag.search(query))
            passages = await rag.search(query)
            if not passages:
                raise RuntimeError("Hybrid RAG returned no passages for the indexed sample text.")
            print(f"Memory: {memories[0].text}")
            print(f"Hybrid RAG: {passages[0].text}")
        finally:
            await memory.clear_session(scope)
            await knowledge.delete_many({"tenant_id": scope})


if __name__ == "__main__":
    asyncio.run(main())
