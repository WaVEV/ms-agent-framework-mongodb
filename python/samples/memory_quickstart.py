"""Minimal MongoDB Memory provisioning and direct-API quickstart."""

from __future__ import annotations

import argparse
import asyncio
import os
from collections.abc import Awaitable, Sequence
from typing import Any
from uuid import uuid4

from agent_framework import Embedding, GeneratedEmbeddings, Message

from agent_framework_mongodb import MongoDBMemoryContextProvider


class DemoEmbeddingGenerator:
    """Deterministic local vectors for setup demonstration only."""

    additional_properties: dict[str, Any] = {}

    async def _generate(self, values: Sequence[str]) -> GeneratedEmbeddings[list[float], Any]:
        return GeneratedEmbeddings(
            [Embedding(vector=[float(len(value)), 1.0, 0.0]) for value in values]
        )

    def get_embeddings(
        self,
        values: Sequence[str],
        *,
        options: Any | None = None,
    ) -> Awaitable[GeneratedEmbeddings[list[float], Any]]:
        del options
        return self._generate(values)


def required_environment(name: str) -> str:
    value = os.getenv(name)
    if not value:
        raise RuntimeError(f"Set {name} before running the Memory quickstart.")
    return value


async def _wait_for_memory(
    provider: MongoDBMemoryContextProvider, session_id: str, message_id: str
) -> Message:
    """A ready index can take time to reflect a new write."""
    deadline = asyncio.timeout(30)
    try:
        async with deadline:
            while True:
                memories = await provider.search(
                    "preferred database", session_id=session_id, exact=True
                )
                for memory in memories:
                    if memory.message_id == message_id:
                        return memory
                await asyncio.sleep(1)
    except TimeoutError as exc:
        if not deadline.expired():
            raise
        raise TimeoutError("The stored memory was not searchable within 30 seconds.") from exc


async def run_memory_quickstart(
    provider: MongoDBMemoryContextProvider,
    *,
    keep: bool = False,
) -> None:
    """Store and retrieve one memory record with optional retention."""
    async with provider:
        # For development, set auto_create_indexes=True and omit this explicit wait.
        await provider.ensure_vector_search_index(wait_until_ready=True)
        session_id = f"quickstart-{uuid4()}"
        message_id = "quickstart-1"
        message = Message("user", ["MongoDB is my preferred database."], message_id=message_id)
        await provider.store([message], session_id=session_id)
        try:
            memory = await _wait_for_memory(provider, session_id, message_id)
            print(memory.text)
        finally:
            if keep:
                print(f"Kept session {session_id} (--keep).")
            else:
                await provider.clear_session(session_id)


def parse_args(argv: Sequence[str] | None = None) -> argparse.Namespace:
    """Parse the sample's retention option."""
    parser = argparse.ArgumentParser(description="Store and retrieve one MongoDB memory.")
    parser.add_argument(
        "--keep",
        action="store_true",
        help="retain the sample session instead of clearing it after retrieval",
    )
    return parser.parse_args(argv)


async def main(argv: Sequence[str] | None = None) -> None:
    arguments = parse_args(argv)
    provider = MongoDBMemoryContextProvider(
        DemoEmbeddingGenerator(),
        connection_string=required_environment("MONGODB_URI"),
        database_name=required_environment("MONGODB_DATABASE"),
        collection_name=required_environment("MONGODB_MEMORY_COLLECTION"),
        vector_dimensions=3,
        application_id="memory-quickstart",
        user_id="quickstart-user",
    )
    await run_memory_quickstart(provider, keep=arguments.keep)


if __name__ == "__main__":
    asyncio.run(main())
