"""Store and query plain text with MongoDB Automated Embedding."""

from __future__ import annotations

import asyncio
import os
from typing import Any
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


def required_environment(name: str) -> str:
    value = os.getenv(name)
    if not value:
        raise RuntimeError(f"Set {name} before running the Automated Embedding quickstart.")
    return value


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
                    "content": "A solar eclipse happens when the Moon blocks sunlight.",
                }
            )

            # Provision these indexes explicitly with an index-management identity.
            await memory.ensure_vector_search_index(wait_until_ready=True)
            await rag.ensure_vector_search_index(wait_until_ready=True)
            await rag.ensure_search_index(wait_until_ready=True)

            memory_query = "preferred database"
            # The passage shares no terms with this query, so it is retrieved by the vector branch.
            rag_query = "What causes daytime darkness during lunar alignment?"
            memories = await memory.search(memory_query)
            passages = await rag.search(rag_query)

            # Ready indexes can still be processing new text. Share one retry across both searches.
            if not memories or not passages:
                print("Waiting one minute before retrying a search with no results.")
                await asyncio.sleep(60)
                if not memories:
                    memories = await memory.search(memory_query)
                if not passages:
                    passages = await rag.search(rag_query)

            if not memories:
                raise RuntimeError(
                    "Memory returned no results. The sample text may still be indexing."
                )
            if not passages:
                raise RuntimeError(
                    "Hybrid RAG returned no passages. The sample text may still be indexing."
                )
            print(f"Memory: {memories[0].text}")
            print(f"Hybrid RAG: {passages[0].text}")
        finally:
            await memory.clear_session(scope)
            await knowledge.delete_many({"tenant_id": scope})


if __name__ == "__main__":
    asyncio.run(main())
