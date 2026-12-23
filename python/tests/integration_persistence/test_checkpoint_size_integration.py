import os
import uuid
from typing import Any

import pytest
from agent_framework import WorkflowCheckpoint
from pymongo import AsyncMongoClient

from agent_framework_mongodb import (
    MongoDBCheckpointStorage,
    MongoDBCheckpointStorageOptions,
    MongoDBPersistenceError,
)

pytestmark = pytest.mark.integration_persistence


async def test_rejected_checkpoint_does_not_consume_a_sequence() -> None:
    uri = os.getenv("MONGODB_URI")
    if not uri:
        pytest.skip("MONGODB_URI is required for integration-persistence tests")
    database = os.getenv("MONGODB_DATABASE", "agent_framework_mongodb_tests")
    async with AsyncMongoClient[dict[str, Any]](uri) as client:
        collection = client[database][f"af_checkpoint_size_{uuid.uuid4().hex}"]
        storage = MongoDBCheckpointStorage(
            collection,
            options=MongoDBCheckpointStorageOptions(
                tenant_id="tenant", workflow_name="approval", session_id="run"
            ),
        )
        try:
            await storage.ensure_indexes()
            limit = 16 * 1024 * 1024
            checkpoint = WorkflowCheckpoint(
                workflow_name="approval",
                graph_signature_hash="graph-v1",
                state={"attachment": b"x" * limit},
            )
            with pytest.raises(MongoDBPersistenceError, match="limit 16777216 bytes"):
                await storage.save(checkpoint)
            assert await collection.count_documents({}) == 0

            checkpoint.state["attachment"] = b"x" * (limit - 4096)
            checkpoint_id = await storage.save(checkpoint)
            document = await collection.find_one({"checkpoint_id": checkpoint_id}, {"sequence": 1})
            assert document is not None and document["sequence"] == 1
            restored = await storage.load(checkpoint_id)
            assert restored.state["attachment"] == checkpoint.state["attachment"]
        finally:
            await collection.drop()
