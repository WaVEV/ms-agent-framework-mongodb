from __future__ import annotations

import os
import uuid
from collections.abc import AsyncIterator
from typing import Any

import pytest
from pymongo import AsyncMongoClient
from pymongo.asynchronous.collection import AsyncCollection


@pytest.fixture
async def index_collection() -> AsyncIterator[AsyncCollection[dict[str, Any]]]:
    uri = os.getenv("MONGODB_URI")
    database = os.getenv("MONGODB_DATABASE")
    if not uri or not database:
        pytest.skip("MONGODB_URI and MONGODB_DATABASE are required for indexing integration tests")

    async with AsyncMongoClient[dict[str, Any]](uri) as client:
        collection = client[database][f"af_index_test_{uuid.uuid4().hex}"]
        try:
            yield collection
        finally:
            await collection.drop()
