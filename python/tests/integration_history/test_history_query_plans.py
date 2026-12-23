import json
import os
import uuid
from typing import Any

import pytest
from agent_framework import Message
from pymongo import AsyncMongoClient, monitoring

from agent_framework_mongodb import MongoDBHistoryProvider, MongoDBHistoryProviderOptions

pytestmark = pytest.mark.integration_history


class HistoryReads(monitoring.CommandListener):
    """Capture the provider's actual finds without driver session or cluster metadata."""

    def __init__(self, collection: str) -> None:
        self.collection = collection
        self.finds: list[dict[str, Any]] = []

    def started(self, event: monitoring.CommandStartedEvent) -> None:
        if event.command.get("find") == self.collection:
            keys = ("find", "filter", "sort", "limit", "singleBatch", "collation", "hint")
            self.finds.append({key: event.command[key] for key in keys if key in event.command})

    def succeeded(self, event: monitoring.CommandSucceededEvent) -> None:
        pass

    def failed(self, event: monitoring.CommandFailedEvent) -> None:
        pass


async def test_history_replay_and_legacy_check_avoid_collection_scans() -> None:
    uri = os.getenv("MONGODB_URI")
    database = os.getenv("MONGODB_DATABASE")
    if not uri or not database:
        pytest.skip("MONGODB_URI and MONGODB_DATABASE are required for integration-history tests")

    name = f"af_history_plans_{uuid.uuid4().hex}"
    reads = HistoryReads(name)
    async with AsyncMongoClient[dict[str, Any]](uri, event_listeners=[reads]) as client:
        collection = client[database][name]
        provider = MongoDBHistoryProvider(
            collection,
            options=MongoDBHistoryProviderOptions(
                tenant_id="tenant", session_id="active", max_messages=2
            ),
        )
        try:
            await provider.ensure_indexes()
            # Populate both partial indexes with unrelated sessions.
            await collection.insert_many(
                [
                    {
                        "_kind": "message",
                        "schema_version": version,
                        "session_id": f"other-{i}",
                        "tenant_id": "tenant",
                        "sequence": 1,
                        **({"scope_discriminator": "other"} if version == 2 else {}),
                    }
                    for i in range(500)
                    for version in (1, 2)
                ]
            )
            await provider.save_messages(
                "active", [Message("user", [str(i)], message_id=str(i)) for i in range(3)]
            )
            reads.finds.clear()
            restored = await provider.get_messages("active")
            assert [message.message_id for message in restored] == ["1", "2"]
            assert len(reads.finds) == 2
            for command in reads.finds:
                plan = await collection.database.command(
                    {"explain": command, "verbosity": "executionStats"}
                )
                stats = plan["executionStats"]
                # Examine the executed plan only. Rejected candidates may include scans.
                assert "COLLSCAN" not in json.dumps(stats["executionStages"], default=str)
                assert stats["totalDocsExamined"] < 500
        finally:
            await collection.drop()
