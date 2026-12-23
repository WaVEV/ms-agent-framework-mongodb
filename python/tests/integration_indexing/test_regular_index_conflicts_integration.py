from __future__ import annotations

from datetime import timedelta
from typing import Any

import pytest
from pymongo.asynchronous.collection import AsyncCollection

from agent_framework_mongodb import (
    MongoDBIndexMismatchError,
    MongoDBMemoryContextProvider,
    MongoDBSessionStore,
    MongoDBSessionStoreOptions,
)

pytestmark = pytest.mark.integration_indexing


async def test_session_index_name_conflict_preserves_existing_definition(
    index_collection: AsyncCollection[dict[str, Any]],
) -> None:
    name = "session_store_scope_identity"
    await index_collection.create_index("session_id", name=name)
    before = await index_collection.index_information()
    store = MongoDBSessionStore(
        index_collection,
        options=MongoDBSessionStoreOptions(tenant_id="tenant", auto_create_indexes=True),
    )
    with pytest.raises(MongoDBIndexMismatchError, match=name):
        await store.validate_indexes()
    with pytest.raises(MongoDBIndexMismatchError, match=name):
        await store.ensure_indexes()
    with pytest.raises(MongoDBIndexMismatchError, match=name) as error:
        await store.get("one")
    assert "migrate or recreate" in str(error.value)
    assert await index_collection.index_information() == before


async def test_memory_ttl_conflict_prevents_partial_provisioning(
    index_collection: AsyncCollection[dict[str, Any]],
) -> None:
    memory = MongoDBMemoryContextProvider(
        collection=index_collection,
        user_id="user",
        automated_embedding_model="voyage-4",
        retention=timedelta(days=1),
    )
    name = "memory_expiration_ttl"
    await index_collection.create_index("expires_at", name=name, expireAfterSeconds=60)
    before = await index_collection.index_information()
    with pytest.raises(MongoDBIndexMismatchError, match=name):
        await memory.ensure_regular_indexes()
    assert await index_collection.index_information() == before
    assert "memory_scope_admin" not in before
