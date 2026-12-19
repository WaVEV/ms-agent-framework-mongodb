"""Opt in with MONGODB_RERANK_MODEL on Atlas with Native Reranking enabled."""

from __future__ import annotations

import asyncio
import math
import os
import uuid
from dataclasses import replace
from typing import Any

import pytest
from pymongo import AsyncMongoClient

from agent_framework_mongodb import (
    EqualFilter,
    MongoDBRAGProvider,
    MongoDBRAGProviderOptions,
    MongoDBSearchMode,
)

pytestmark = pytest.mark.integration_rag_search


async def test_native_reranking_limits_tenant_results_and_preserves_search_scores() -> None:
    uri = os.getenv("MONGODB_URI")
    database = os.getenv("MONGODB_DATABASE")
    model = os.getenv("MONGODB_RERANK_MODEL")
    if not uri or not database or not model:
        pytest.skip("Set MONGODB_URI, MONGODB_DATABASE and MONGODB_RERANK_MODEL")

    async with AsyncMongoClient[dict[str, Any]](uri) as client:
        collection = client[database][f"af_rerank_test_{uuid.uuid4().hex}"]
        options = MongoDBRAGProviderOptions(
            mode=MongoDBSearchMode.FULL_TEXT,
            search_index_name="rerank_search",
            filter=EqualFilter("tenant_id", "a"),
            top_k=3,
        )
        baseline = MongoDBRAGProvider(options, collection=collection)
        reranked = MongoDBRAGProvider(
            replace(options, top_k=2, rerank_model=model, rerank_candidates=3),
            collection=collection,
        )
        query = "telescope maintenance"
        try:
            await collection.insert_many(
                [
                    {"_id": "lens", "tenant_id": "a", "content": "Telescope lens maintenance"},
                    {"_id": "mount", "tenant_id": "a", "content": "Telescope mount repairs"},
                    {"_id": "guide", "tenant_id": "a", "content": "Telescope guide"},
                    {"_id": "private", "tenant_id": "b", "content": query},
                ]
            )
            await baseline.ensure_search_index(wait_until_ready=True, timeout=300)
            async with asyncio.timeout(120):
                while len(candidates := await baseline.search(query)) < 3:
                    await asyncio.sleep(2)
            scores = {item.id: item.score for item in candidates}
            assert set(scores) == {"lens", "mount", "guide"}

            results = await reranked.search(query)
            assert len({item.id for item in results}) == len(results) == 2
            assert results[0].score >= results[1].score
            for item in results:
                assert item.id in scores
                assert item.score == item.rerank_score
                assert item.score_details is not None
                retrieval = item.score_details["retrieval_score"]
                assert isinstance(retrieval, float)
                assert math.isclose(retrieval, scores[item.id], rel_tol=1e-6)
        finally:
            await collection.drop()
