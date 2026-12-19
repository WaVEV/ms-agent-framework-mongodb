import os
import uuid
from typing import Any

import pytest
from agent_framework import Content, Message
from pymongo import AsyncMongoClient

from agent_framework_mongodb import (
    MongoDBHistoryProvider,
    MongoDBHistoryProviderOptions,
    MongoDBPersistenceError,
)

pytestmark = pytest.mark.integration_history


async def test_oversized_attachment_leaves_no_partial_batch_or_reservation() -> None:
    uri = os.getenv("MONGODB_URI")
    database = os.getenv("MONGODB_DATABASE")
    if not uri or not database:
        pytest.skip("MONGODB_URI and MONGODB_DATABASE are required for integration-history tests")

    async with AsyncMongoClient[dict[str, Any]](uri) as client:
        collection = client[database][f"af_history_size_{uuid.uuid4().hex}"]
        provider = MongoDBHistoryProvider(
            collection,
            options=MongoDBHistoryProviderOptions(tenant_id="tenant", session_id="session"),
        )
        try:
            await provider.ensure_indexes()
            prompt = Message("user", ["Read this PDF."], message_id="prompt")
            # Base64 encoding expands 12 MiB to 16 MiB before the BSON envelope.
            boundary = 12 * 1024 * 1024
            oversized = Content.from_data(b"x" * boundary, "application/pdf")
            with pytest.raises(MongoDBPersistenceError, match="limit 16777216 bytes"):
                await provider.save_messages(
                    "session", [prompt, Message("assistant", [oversized], message_id="pdf")]
                )
            assert await collection.count_documents({}) == 0

            attachment = Content.from_data(b"x" * (boundary - 4096), "application/pdf")
            await provider.save_messages(
                "session", [prompt, Message("assistant", [attachment], message_id="pdf")]
            )
            restored = await provider.get_messages("session")
            assert [item.message_id for item in restored] == ["prompt", "pdf"]
            assert restored[1].contents[0].uri == attachment.uri
        finally:
            await collection.drop()
