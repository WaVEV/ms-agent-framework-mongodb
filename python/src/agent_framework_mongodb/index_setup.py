"""Optional startup provisioning and read-only validation."""

from __future__ import annotations

from .checkpointing import MongoDBCheckpointStorage
from .history import MongoDBHistoryProvider
from .memory import MongoDBMemoryContextProvider
from .rag import MongoDBRAGContextProvider, MongoDBRAGProvider
from .session_store import MongoDBSessionStore


class MongoDBIndexSetup:
    """Run one startup step for the providers used by an application."""

    @staticmethod
    async def ensure_all(
        *,
        history: MongoDBHistoryProvider | None = None,
        sessions: MongoDBSessionStore | None = None,
        checkpoints: MongoDBCheckpointStorage | None = None,
        memory: MongoDBMemoryContextProvider | None = None,
        rag: MongoDBRAGProvider | MongoDBRAGContextProvider | None = None,
        wait_for_search_indexes: bool = False,
    ) -> None:
        """Explicitly provision configured indexes, optionally awaiting queryability."""
        for store in (history, sessions, checkpoints):
            if store is not None:
                await store.ensure_indexes()
        if memory is not None:
            await memory.ensure_vector_search_index(wait_until_ready=wait_for_search_indexes)
        if rag is not None:
            direct = rag.provider if isinstance(rag, MongoDBRAGContextProvider) else rag
            await direct.ensure_indexes(wait_until_ready=wait_for_search_indexes)

    @staticmethod
    async def validate_all(
        *,
        history: MongoDBHistoryProvider | None = None,
        sessions: MongoDBSessionStore | None = None,
        checkpoints: MongoDBCheckpointStorage | None = None,
        memory: MongoDBMemoryContextProvider | None = None,
        rag: MongoDBRAGProvider | MongoDBRAGContextProvider | None = None,
        require_ready: bool = True,
    ) -> None:
        """Check definitions without writes and raise on the first invalid index."""
        for store in (history, sessions, checkpoints):
            if store is not None:
                await store.validate_indexes()
        if memory is not None:
            await memory.validate_vector_search_index(require_ready=require_ready)
        if rag is not None:
            direct = rag.provider if isinstance(rag, MongoDBRAGContextProvider) else rag
            await direct.validate_indexes(require_ready=require_ready)
