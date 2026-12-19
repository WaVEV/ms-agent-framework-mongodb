from __future__ import annotations

import asyncio
from typing import Any

import pytest
from pymongo.asynchronous.collection import AsyncCollection

from agent_framework_mongodb import (
    MongoDBIndexMissingError,
    MongoDBIndexSetup,
    MongoDBSessionStore,
    MongoDBSessionStoreOptions,
)

pytestmark = pytest.mark.integration_indexing


async def test_concurrent_first_reads_provision_session_indexes(
    index_collection: AsyncCollection[dict[str, Any]],
) -> None:
    store = MongoDBSessionStore(
        index_collection,
        options=MongoDBSessionStoreOptions(tenant_id="tenant", auto_create_indexes=True),
    )
    assert index_collection.name not in await index_collection.database.list_collection_names()
    results = await asyncio.gather(store.get("one"), store.get("two"))
    assert results == [None, None]
    indexes = await index_collection.index_information()
    assert indexes["session_store_scope_identity"]["unique"] is True
    assert indexes["session_store_expiration"]["expireAfterSeconds"] == 0
    await store.validate_indexes()

    assert await store.get("three") is None
    assert await index_collection.index_information() == indexes


async def test_startup_validation_leaves_missing_indexes_for_explicit_setup(
    index_collection: AsyncCollection[dict[str, Any]],
) -> None:
    store = MongoDBSessionStore(
        index_collection, options=MongoDBSessionStoreOptions(tenant_id="tenant")
    )
    await index_collection.create_index("unrelated")
    before = await index_collection.index_information()
    assert await store.get("one") is None
    with pytest.raises(MongoDBIndexMissingError):
        await MongoDBIndexSetup.validate_all(sessions=store)
    assert await index_collection.index_information() == before

    await MongoDBIndexSetup.ensure_all(sessions=store)
    after = await index_collection.index_information()
    assert "session_store_scope_version" in after
    assert after["unrelated_1"] == before["unrelated_1"]
    await MongoDBIndexSetup.validate_all(sessions=store)
    await MongoDBIndexSetup.ensure_all(sessions=store)
    assert await index_collection.index_information() == after
