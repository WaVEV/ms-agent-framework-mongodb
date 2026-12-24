from __future__ import annotations

import asyncio
from collections.abc import Awaitable, Sequence
from types import SimpleNamespace
from typing import Any, cast

import pytest
from agent_framework import (
    AgentSession,
    Embedding,
    GeneratedEmbeddings,
    Message,
    SessionContext,
)
from bson import ObjectId
from pymongo.errors import OperationFailure

from agent_framework_mongodb import (
    EqualFilter,
    GreaterThanOrEqualFilter,
    MongoDBCapabilityError,
    MongoDBConfigurationError,
    MongoDBIndexMismatchError,
    MongoDBMappingError,
    MongoDBRAGContextProvider,
    MongoDBRAGParentOptions,
    MongoDBRAGProvider,
    MongoDBRAGProviderOptions,
    MongoDBRAGSearchOptions,
    MongoDBRetrievalError,
    MongoDBSearchMode,
    MongoDBTransientRetrievalError,
)


class FakeEmbeddingGenerator:
    additional_properties: dict[str, Any] = {}

    def __init__(self) -> None:
        self.calls: list[list[str]] = []

    async def _generate(self, values: Sequence[str]) -> GeneratedEmbeddings[list[float], Any]:
        self.calls.append(list(values))
        return GeneratedEmbeddings([Embedding(vector=[1.0, 0.0, 0.5]) for _ in values])

    def get_embeddings(
        self,
        values: Sequence[str],
        *,
        options: Any | None = None,
    ) -> Awaitable[GeneratedEmbeddings[list[float], Any]]:
        del options
        return self._generate(values)


class FakeCursor:
    def __init__(
        self,
        documents: list[dict[str, Any]],
        error: BaseException | None = None,
    ) -> None:
        self.documents = documents
        self.error = error

    async def to_list(self, *, length: int | None) -> list[dict[str, Any]]:
        if self.error is not None:
            raise self.error
        return self.documents if length is None else self.documents[:length]


class FakeDatabase:
    def __init__(self) -> None:
        self.command_calls: list[dict[str, Any] | str] = []
        self.explain_error: BaseException | None = None
        self.server_version = "8.0.0"
        self.collections: dict[str, FakeCollection] = {}

    def __getitem__(self, name: str) -> FakeCollection:
        return self.collections[name]

    async def command(self, command: dict[str, Any] | str) -> dict[str, Any]:
        self.command_calls.append(command)
        if command == "buildInfo":
            return {"version": self.server_version}
        if command == "hello":
            return {"msg": "isdbgrid"}
        if isinstance(command, dict) and "explain" in command and self.explain_error is not None:
            raise self.explain_error
        return {"ok": 1}


class FakeCollection:
    name = "knowledge"

    def __init__(self) -> None:
        self.database = FakeDatabase()
        self.pipeline: list[dict[str, Any]] | None = None
        self.pipelines: list[list[dict[str, Any]]] = []
        self.documents: list[dict[str, Any]] = []
        self.aggregate_responses: list[list[dict[str, Any]]] = []
        self.aggregate_error: BaseException | None = None
        self.cursor_error: BaseException | None = None
        self.search_indexes: list[dict[str, Any]] = [
            {
                "name": "knowledge_vector",
                "type": "vectorSearch",
                "status": "READY",
                "queryable": True,
                "latestDefinition": {
                    "fields": [
                        {
                            "type": "vector",
                            "path": "embedding",
                            "numDimensions": 3,
                            "similarity": "cosine",
                        },
                        {"type": "filter", "path": "tenant_id"},
                        {"type": "filter", "path": "published_year"},
                        {"type": "filter", "path": "record_type"},
                    ]
                },
            },
            {
                "name": "knowledge_search",
                "type": "search",
                "status": "READY",
                "queryable": True,
                "latestDefinition": {
                    "mappings": {
                        "dynamic": True,
                        "fields": {
                            "content": {
                                "type": "string",
                                "analyzer": "lucene.standard",
                                "searchAnalyzer": "lucene.standard",
                            },
                            "tenant_id": {"type": "token"},
                            "published_year": {"type": "number"},
                            "record_type": {"type": "token"},
                        },
                    }
                },
            },
        ]

    async def aggregate(self, pipeline: list[dict[str, Any]]) -> FakeCursor:
        self.pipeline = pipeline
        self.pipelines.append(pipeline)
        if self.aggregate_error is not None:
            raise self.aggregate_error
        documents = self.aggregate_responses.pop(0) if self.aggregate_responses else self.documents
        return FakeCursor(documents, self.cursor_error)

    async def list_search_indexes(self, *, name: str) -> FakeCursor:
        return FakeCursor([index for index in self.search_indexes if index["name"] == name])


def hybrid_options(**overrides: Any) -> MongoDBRAGProviderOptions:
    values: dict[str, Any] = {
        "mode": MongoDBSearchMode.HYBRID_RRF,
        "vector_dimensions": 3,
        "vector_index_name": "knowledge_vector",
        "search_index_name": "knowledge_search",
        "filter": EqualFilter("tenant_id", "tenant-a"),
    }
    values.update(overrides)
    return MongoDBRAGProviderOptions(**values)


def document_keys(value: object) -> set[str]:
    if isinstance(value, dict):
        result: set[str] = set()
        for key, child in cast(dict[object, object], value).items():
            if isinstance(key, str):
                result.add(key)
            result.update(document_keys(child))
        return result
    if isinstance(value, list):
        result = set()
        for child in cast(list[object], value):
            result.update(document_keys(child))
        return result
    return set()


@pytest.mark.parametrize("mode", list(MongoDBSearchMode))
@pytest.mark.parametrize("entry_point", ["validate_capabilities", "search"])
async def test_rejects_reranking_on_mongodb_8(
    mode: MongoDBSearchMode,
    entry_point: str,
) -> None:
    collection = FakeCollection()
    vector = mode is not MongoDBSearchMode.FULL_TEXT
    full_text = mode in (MongoDBSearchMode.FULL_TEXT, MongoDBSearchMode.HYBRID_RRF)
    embeddings = FakeEmbeddingGenerator() if vector else None
    provider = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=mode,
            vector_index_name="knowledge_vector" if vector else None,
            vector_dimensions=3 if vector else None,
            search_index_name="knowledge_search" if full_text else None,
            rerank_model="rerank-2.5",
        ),
        embedding_generator=embeddings,
        collection=collection,  # type: ignore[arg-type]
    )

    with pytest.raises(MongoDBCapabilityError, match=r"\$rerank requires MongoDB Atlas 9\.0"):
        if entry_point == "search":
            await provider.search("question")
        else:
            await provider.validate_capabilities()

    assert collection.database.command_calls == ["buildInfo"]
    assert collection.pipelines == []
    assert embeddings is None or embeddings.calls == []


@pytest.mark.parametrize("mode", [MongoDBSearchMode.VECTOR_ANN, MongoDBSearchMode.FULL_TEXT])
async def test_validation_and_search_share_rerank_version_cache(mode: MongoDBSearchMode) -> None:
    collection = FakeCollection()
    collection.database.server_version = "9.0.0"
    vector = mode is MongoDBSearchMode.VECTOR_ANN
    provider = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=mode,
            vector_index_name="knowledge_vector" if vector else None,
            vector_dimensions=3 if vector else None,
            search_index_name=None if vector else "knowledge_search",
            rerank_model="rerank-2.5",
        ),
        embedding_generator=FakeEmbeddingGenerator() if vector else None,
        collection=collection,  # type: ignore[arg-type]
    )

    assert (await provider.validate_capabilities()).supported
    assert (await provider.validate_capabilities()).supported
    assert collection.database.command_calls == ["buildInfo"]

    await provider.search("first question")
    await provider.search("second question")
    assert collection.database.command_calls == ["buildInfo"]
    assert len(collection.pipelines) == 2

    collection.database.server_version = "8.0.0"
    with pytest.raises(MongoDBCapabilityError, match=r"Detected server version: 8\.0\.0"):
        await provider.validate_capabilities(refresh=True)
    with pytest.raises(MongoDBCapabilityError, match=r"Detected server version: 8\.0\.0"):
        await provider.search("third question")
    assert collection.database.command_calls == ["buildInfo", "buildInfo"]
    assert len(collection.pipelines) == 2


@pytest.mark.parametrize("mode", [MongoDBSearchMode.VECTOR_ENN, MongoDBSearchMode.HYBRID_RRF])
async def test_failed_rerank_refresh_invalidates_cached_capability(mode: MongoDBSearchMode) -> None:
    collection = FakeCollection()
    collection.database.server_version = "9.0.0"
    collection.search_indexes[0]["latestDefinition"]["fields"][0] = {
        "type": "autoEmbed",
        "path": "content",
        "modality": "text",
        "model": "voyage-4",
    }
    provider = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=mode,
            vector_index_name="knowledge_vector",
            search_index_name="knowledge_search" if mode is MongoDBSearchMode.HYBRID_RRF else None,
            automated_embedding_model="voyage-4",
            rerank_model="rerank-2.5",
        ),
        collection=collection,  # type: ignore[arg-type]
    )

    assert (await provider.validate_capabilities()).supported
    collection.database.server_version = "8.0.0"
    with pytest.raises(MongoDBCapabilityError, match=r"Detected server version: 8\.0\.0"):
        await provider.validate_capabilities(refresh=True)
    with pytest.raises(MongoDBCapabilityError, match=r"Detected server version: 8\.0\.0"):
        await provider.search("question")
    assert collection.pipelines == []


@pytest.mark.parametrize(
    ("stage", "code", "expected_error", "expected_message"),
    [
        (
            "$rerank",
            40324,
            MongoDBCapabilityError,
            "The required MongoDB RAG capability is unavailable",
        ),
        (
            "$rankFusion",
            40324,
            MongoDBCapabilityError,
            "The required MongoDB RAG capability is unavailable",
        ),
        ("$rerank", None, MongoDBRetrievalError, "MongoDB RAG retrieval failed"),
    ],
)
async def test_native_reranking_uses_structured_error_translation(
    stage: str,
    code: int | None,
    expected_error: type[MongoDBCapabilityError] | type[MongoDBRetrievalError],
    expected_message: str,
) -> None:
    collection = FakeCollection()
    collection.database.server_version = "9.0.0"
    failure = OperationFailure(f"Unrecognized pipeline stage name: '{stage}'", code=code)
    collection.aggregate_error = failure
    provider = MongoDBRAGProvider(
        hybrid_options(rerank_model="rerank-2.5"),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )
    with pytest.raises(expected_error, match=expected_message) as captured:
        await provider.search("question")
    assert captured.value.__cause__ is failure
    if expected_error is MongoDBRetrievalError:
        collection.aggregate_error = None
        await provider.search("retry")
        assert len(collection.pipelines) == 2


@pytest.mark.parametrize("mode", list(MongoDBSearchMode))
@pytest.mark.parametrize("refresh", [False, True])
async def test_reranked_pipeline_rejection_expires_or_can_be_refreshed(
    mode: MongoDBSearchMode, refresh: bool, monkeypatch: pytest.MonkeyPatch
) -> None:
    now = 100.0
    monkeypatch.setattr(
        "agent_framework_mongodb.rag.provider.time", SimpleNamespace(monotonic=lambda: now)
    )
    collection = FakeCollection()
    collection.database.server_version = "9.0.0"
    vector = mode is not MongoDBSearchMode.FULL_TEXT
    full_text = mode in (MongoDBSearchMode.FULL_TEXT, MongoDBSearchMode.HYBRID_RRF)
    provider = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=mode,
            vector_index_name="knowledge_vector" if vector else None,
            vector_dimensions=3 if vector else None,
            search_index_name="knowledge_search" if full_text else None,
            rerank_model="rerank-2.5",
        ),
        embedding_generator=FakeEmbeddingGenerator() if vector else None,
        collection=collection,  # type: ignore[arg-type]
        capability_cache_ttl=10,
    )
    assert (await provider.validate_capabilities()).supported
    failure = OperationFailure("Unrecognized pipeline stage name: '$rerank'", code=40324)
    collection.aggregate_error = failure
    with pytest.raises(MongoDBCapabilityError):
        await provider.search("first")

    collection.aggregate_error = None
    now += 9
    with pytest.raises(MongoDBCapabilityError) as validation:
        await provider.validate_capabilities()
    assert validation.value.__cause__ is failure
    with pytest.raises(MongoDBCapabilityError) as search:
        await provider.search("cached")
    assert search.value.__cause__ is failure
    assert len(collection.pipelines) == 1

    if not refresh:
        now += 1
    assert (await provider.validate_capabilities(refresh=refresh)).supported
    await provider.search("retry")
    assert len(collection.pipelines) == 2


async def test_full_text_rerank_pipeline_preserves_search_score_and_limits_results() -> None:
    collection = FakeCollection()
    collection.database.server_version = "9.0.0"
    provider = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=MongoDBSearchMode.FULL_TEXT,
            search_index_name="knowledge_search",
            filter=EqualFilter("tenant_id", "tenant-a"),
            rerank_model="rerank-2.5",
            rerank_candidates=30,
            top_k=3,
        ),
        collection=collection,  # type: ignore[arg-type]
    )

    await provider.search("question")

    assert collection.pipeline == [
        {
            "$search": {
                "index": "knowledge_search",
                "compound": {
                    "must": [{"text": {"query": "question", "path": ["content"]}}],
                    "filter": [{"equals": {"path": "tenant_id", "value": "tenant-a"}}],
                },
            }
        },
        {"$limit": 30},
        {"$set": {"_ragScore": {"$meta": "searchScore"}}},
        {
            "$rerank": {
                "query": {"text": "question"},
                "path": ["content"],
                "numDocsToRerank": 30,
                "model": "rerank-2.5",
            }
        },
        {"$limit": 3},
        {"$set": {"_ragRerankScore": {"$meta": "score"}}},
    ]


async def test_enn_retrieves_rerank_candidates_before_applying_top_k() -> None:
    collection = FakeCollection()
    collection.database.server_version = "9.0.0"
    provider = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=MongoDBSearchMode.VECTOR_ENN,
            vector_index_name="knowledge_vector",
            vector_dimensions=3,
            rerank_model="rerank-2.5",
            rerank_candidates=12,
            top_k=3,
        ),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    await provider.search("question")

    pipeline = collection.pipelines[0]
    vector = pipeline[0]["$vectorSearch"]
    assert vector["exact"] is True
    assert "numCandidates" not in vector
    assert vector["limit"] == 12
    assert pipeline[-3]["$rerank"]["numDocsToRerank"] == 12
    assert pipeline[-2] == {"$limit": 3}


@pytest.mark.parametrize("mode", [MongoDBSearchMode.VECTOR_ANN, MongoDBSearchMode.HYBRID_RRF])
async def test_implicit_rerank_pool_uses_per_call_candidate_budget(mode: MongoDBSearchMode) -> None:
    collection = FakeCollection()
    collection.database.server_version = "9.0.0"
    hybrid = mode is MongoDBSearchMode.HYBRID_RRF
    provider = MongoDBRAGProvider(
        hybrid_options(
            mode=mode,
            search_index_name="knowledge_search" if hybrid else None,
            top_k=5,
            rerank_model="rerank-2.5",
        ),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    await provider.search("smaller budget", options=MongoDBRAGSearchOptions(num_candidates=10))
    await provider.search("default budget")

    default_limit, default_candidates = (50, 1000) if hybrid else (20, 400)
    expectations = [(10, 10, 10), (20, default_limit, default_candidates)]
    for pipeline, (pool, limit, candidates) in zip(collection.pipelines, expectations, strict=True):
        assert pipeline[-3]["$rerank"]["numDocsToRerank"] == pool
        assert pipeline[-2] == {"$limit": 5}
        if hybrid:
            assert pipeline[-4] == {"$limit": pool}
            branches = pipeline[0]["$rankFusion"]["input"]["pipelines"]
            vector = branches["vector"][0]["$vectorSearch"]
            assert branches["text"][-1] == {"$limit": limit}
        else:
            vector = pipeline[0]["$vectorSearch"]
        assert vector["limit"] == limit
        assert vector["numCandidates"] == candidates


@pytest.mark.parametrize("mode", [MongoDBSearchMode.VECTOR_ANN, MongoDBSearchMode.HYBRID_RRF])
@pytest.mark.parametrize(("pool", "expected"), [(80, 1600), (600, 10_000)])
async def test_ann_defaults_follow_rerank_limit(
    mode: MongoDBSearchMode, pool: int, expected: int
) -> None:
    collection = FakeCollection()
    collection.database.server_version = "9.0.0"
    hybrid = mode is MongoDBSearchMode.HYBRID_RRF
    provider = MongoDBRAGProvider(
        hybrid_options(
            mode=mode,
            search_index_name="knowledge_search" if hybrid else None,
            rerank_model="rerank-2.5",
            rerank_candidates=pool,
        ),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    await provider.search("reranked")
    pipeline = collection.pipelines[0]
    if hybrid:
        branches = pipeline[0]["$rankFusion"]["input"]["pipelines"]
        vector = branches["vector"][0]["$vectorSearch"]
        assert branches["text"][-1] == {"$limit": pool}
    else:
        vector = pipeline[0]["$vectorSearch"]
    assert vector["limit"] == pool
    assert vector["numCandidates"] == expected
    assert pipeline[-2] == {"$limit": 5}


async def test_hybrid_large_ann_override_does_not_expand_fusion_inputs() -> None:
    collection = FakeCollection()
    provider = MongoDBRAGProvider(
        hybrid_options(),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    await provider.search("query", options=MongoDBRAGSearchOptions(num_candidates=5000))
    branches = collection.pipelines[0][0]["$rankFusion"]["input"]["pipelines"]
    vector = branches["vector"][0]["$vectorSearch"]
    assert vector["limit"] == 50
    assert vector["numCandidates"] == 5000
    assert branches["text"][-1] == {"$limit": 50}


def test_rerank_candidate_validation_uses_effective_search_limits() -> None:
    with pytest.raises(MongoDBConfigurationError, match="requires rerank_model"):
        hybrid_options(rerank_candidates=10)
    with pytest.raises(MongoDBConfigurationError, match="through 1000"):
        hybrid_options(rerank_model="rerank-2.5", rerank_candidates=1001)
    options = hybrid_options(rerank_model="rerank-2.5", rerank_candidates=10)
    with pytest.raises(MongoDBConfigurationError, match="at least top_k"):
        options.normalize_search_options(MongoDBRAGSearchOptions(top_k=11))
    with pytest.raises(MongoDBConfigurationError, match="at least rerank_candidates"):
        options.normalize_search_options(MongoDBRAGSearchOptions(num_candidates=9))


async def test_automated_hybrid_uses_query_text_in_search_and_capability_probe() -> None:
    collection = FakeCollection()
    collection.search_indexes[0]["latestDefinition"]["fields"][0] = {
        "type": "autoEmbed",
        "path": "body.semantic_text",
        "modality": "text",
        "model": "voyage-4",
    }
    collection.documents = [{"_id": "guide-1", "content": "Rank fusion.", "_ragScore": 0.03}]
    provider = MongoDBRAGProvider(
        hybrid_options(
            vector_dimensions=None,
            automated_embedding_model="voyage-4",
            automated_embedding_field="body.semantic_text",
        ),
        collection=collection,  # type: ignore[arg-type]
    )

    assert [result.id for result in await provider.search("hybrid query")] == ["guide-1"]
    pipelines = collection.pipelines[0][0]["$rankFusion"]["input"]["pipelines"]
    vector = pipelines["vector"][0]["$vectorSearch"]
    assert vector["path"] == "body.semantic_text"
    assert vector["numCandidates"] == 1000
    assert vector["limit"] == 50
    assert pipelines["text"][-1] == {"$limit": 50}
    assert vector["query"] == {"text": "hybrid query"}
    assert "queryVector" not in vector
    assert vector["filter"] == {"tenant_id": {"$eq": "tenant-a"}}
    text = pipelines["text"][0]["$search"]["compound"]
    assert text["must"] == [{"text": {"path": ["content"], "query": "hybrid query"}}]
    assert text["filter"] == [{"equals": {"path": "tenant_id", "value": "tenant-a"}}]

    explain = collection.database.command_calls[-1]
    assert isinstance(explain, dict)
    probe_pipelines = explain["explain"]["pipeline"][0]["$rankFusion"]["input"]["pipelines"]
    probe_vector = probe_pipelines["vector"][0]["$vectorSearch"]
    assert probe_vector["path"] == "body.semantic_text"
    assert "text" in probe_vector["query"]
    assert "queryVector" not in probe_vector

    await provider.search("second query")
    assert collection.database.command_calls == ["buildInfo", "hello", explain]


@pytest.mark.parametrize("mode", [MongoDBSearchMode.VECTOR_ANN, MongoDBSearchMode.VECTOR_ENN])
async def test_automated_vector_rag_uses_the_first_text_field(mode: MongoDBSearchMode) -> None:
    collection = FakeCollection()
    collection.search_indexes[0]["latestDefinition"]["fields"][0] = {
        "type": "autoEmbed",
        "path": "passage",
        "modality": "text",
        "model": "voyage-4",
    }
    provider = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=mode,
            vector_index_name="knowledge_vector",
            text_fields=("passage", "title"),
            automated_embedding_model="voyage-4",
        ),
        collection=collection,  # type: ignore[arg-type]
    )

    await provider.search("vector query")
    vector = collection.pipelines[0][0]["$vectorSearch"]
    assert vector["path"] == "passage"
    assert vector["query"] == {"text": "vector query"}
    assert "queryVector" not in vector
    if mode is MongoDBSearchMode.VECTOR_ENN:
        assert vector["exact"] is True
        explain = collection.database.command_calls[-1]
        assert isinstance(explain, dict)
        probe = explain["explain"]["pipeline"][0]["$vectorSearch"]
        assert probe["exact"] is True
        assert "text" in probe["query"]
        assert "queryVector" not in probe
    else:
        assert vector["numCandidates"] == 100


@pytest.mark.parametrize("model", [42, b"voyage-4"])
def test_automated_rag_rejects_non_string_models(model: object) -> None:
    with pytest.raises(
        MongoDBConfigurationError, match="automated_embedding_model must be a string"
    ):
        hybrid_options(automated_embedding_model=model, vector_dimensions=None)


@pytest.mark.parametrize("model", ["", " \t\n"])
def test_automated_rag_rejects_empty_models(model: str) -> None:
    with pytest.raises(
        MongoDBConfigurationError, match="automated_embedding_model must not be empty"
    ):
        hybrid_options(automated_embedding_model=model, vector_dimensions=None)


def test_automated_rag_rejects_manual_embedding_configuration() -> None:
    with pytest.raises(MongoDBConfigurationError, match="vector_dimensions"):
        hybrid_options(automated_embedding_model="voyage-4")
    with pytest.raises(MongoDBConfigurationError, match="embedding_generator"):
        MongoDBRAGProvider(
            hybrid_options(automated_embedding_model="voyage-4", vector_dimensions=None),
            embedding_generator=FakeEmbeddingGenerator(),
        )


def test_automated_rag_rejects_full_text_mode_and_field_without_model() -> None:
    with pytest.raises(MongoDBConfigurationError, match="forbidden in full_text mode"):
        MongoDBRAGProviderOptions(
            mode=MongoDBSearchMode.FULL_TEXT,
            search_index_name="knowledge_search",
            automated_embedding_model="voyage-4",
        )
    with pytest.raises(
        MongoDBConfigurationError,
        match="automated_embedding_field requires automated_embedding_model",
    ):
        hybrid_options(automated_embedding_field="content")


async def test_hybrid_search_uses_native_rank_fusion_with_filters_in_both_inputs() -> None:
    collection = FakeCollection()
    collection.documents = [
        {
            "_id": "guide-1",
            "document_id": "guide-1",
            "content": "Native reciprocal-rank fusion.",
            "_ragScore": 0.031,
        }
    ]
    embeddings = FakeEmbeddingGenerator()
    provider = MongoDBRAGProvider(
        hybrid_options(
            id_field="document_id",
            top_k=4,
            num_candidates=20,
            vector_weight=2.0,
            text_weight=0.5,
        ),
        embedding_generator=embeddings,
        collection=collection,  # type: ignore[arg-type]
    )

    results = await provider.search(
        "hybrid query",
        options=MongoDBRAGSearchOptions(
            top_k=2,
            num_candidates=12,
            filter=GreaterThanOrEqualFilter("published_year", 2025),
            include_score_details=True,
        ),
    )

    assert embeddings.calls == [["hybrid query"]]
    assert collection.pipeline == [
        {
            "$rankFusion": {
                "input": {
                    "pipelines": {
                        "vector": [
                            {
                                "$vectorSearch": {
                                    "index": "knowledge_vector",
                                    "path": "embedding",
                                    "queryVector": [1.0, 0.0, 0.5],
                                    "numCandidates": 12,
                                    "limit": 12,
                                    "filter": {
                                        "$and": [
                                            {"tenant_id": {"$eq": "tenant-a"}},
                                            {"published_year": {"$gte": 2025}},
                                        ]
                                    },
                                }
                            }
                        ],
                        "text": [
                            {
                                "$search": {
                                    "index": "knowledge_search",
                                    "compound": {
                                        "must": [
                                            {
                                                "text": {
                                                    "query": "hybrid query",
                                                    "path": ["content"],
                                                }
                                            }
                                        ],
                                        "filter": [
                                            {
                                                "equals": {
                                                    "path": "tenant_id",
                                                    "value": "tenant-a",
                                                }
                                            },
                                            {
                                                "range": {
                                                    "path": "published_year",
                                                    "gte": 2025,
                                                }
                                            },
                                        ],
                                    },
                                }
                            },
                            {"$limit": 12},
                        ],
                    }
                },
                "combination": {"weights": {"vector": 2.0, "text": 0.5}},
                "scoreDetails": True,
            }
        },
        {
            "$set": {
                "_ragScore": {"$meta": "score"},
                "_ragScoreDetails": {"$meta": "scoreDetails"},
            }
        },
        {"$match": {"_ragScore": {"$gt": 0}}},
        {"$sort": {"_ragScore": -1, "document_id": 1}},
        {
            "$group": {
                "_id": "$document_id",
                "_ragDocument": {"$first": "$$ROOT"},
                "_ragScore": {"$first": "$_ragScore"},
            }
        },
        {"$replaceWith": {"$mergeObjects": ["$_ragDocument", {"_ragScore": "$_ragScore"}]}},
        {"$sort": {"_ragScore": -1, "document_id": 1}},
        {"$limit": 2},
    ]
    assert [(result.id, result.score) for result in results] == [("guide-1", 0.031)]
    assert collection.pipeline is not None
    assert {"$out", "$merge"}.isdisjoint(document_keys(collection.pipeline))


async def test_hybrid_validates_both_indexes_and_all_filter_paths_before_embedding() -> None:
    collection = FakeCollection()
    search_index = collection.search_indexes[1]
    search_index["latestDefinition"]["mappings"]["fields"].pop("published_year")
    embeddings = FakeEmbeddingGenerator()
    provider = MongoDBRAGProvider(
        hybrid_options(),
        embedding_generator=embeddings,
        collection=collection,  # type: ignore[arg-type]
    )

    with pytest.raises(MongoDBIndexMismatchError, match="filter"):
        await provider.search(
            "query",
            options=MongoDBRAGSearchOptions(
                filter=GreaterThanOrEqualFilter("published_year", 2025)
            ),
        )

    assert embeddings.calls == []
    assert collection.database.command_calls == []
    assert collection.pipeline is None


@pytest.mark.parametrize(
    ("index_kind", "validation_method"),
    [
        ("vector", "validate_vector_search_index"),
        ("search", "validate_search_index"),
    ],
)
async def test_parent_index_validation_requires_child_discriminator_in_both_indexes(
    index_kind: str,
    validation_method: str,
) -> None:
    collection = FakeCollection()
    if index_kind == "vector":
        fields = collection.search_indexes[0]["latestDefinition"]["fields"]
        collection.search_indexes[0]["latestDefinition"]["fields"] = [
            field for field in fields if field.get("path") != "record_type"
        ]
    else:
        collection.search_indexes[1]["latestDefinition"]["mappings"]["fields"].pop("record_type")
    provider = MongoDBRAGProvider(
        hybrid_options(parent=MongoDBRAGParentOptions()),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    with pytest.raises(MongoDBIndexMismatchError, match="record_type"):
        await getattr(provider, validation_method)()


async def test_hybrid_caches_only_confirmed_unsupported_rank_fusion_evidence() -> None:
    collection = FakeCollection()
    collection.database.explain_error = OperationFailure(
        "Unrecognized pipeline stage name: '$rankFusion'",
        code=40324,
        details={
            "codeName": "Location40324",
            "errmsg": "Unrecognized pipeline stage name: '$rankFusion'",
        },
    )
    embeddings = FakeEmbeddingGenerator()
    provider = MongoDBRAGProvider(
        hybrid_options(),
        embedding_generator=embeddings,
        collection=collection,  # type: ignore[arg-type]
    )

    for _ in range(2):
        with pytest.raises(MongoDBCapabilityError, match=r"native \$rankFusion.*unavailable"):
            await provider.search("query")

    explain_calls = [
        command
        for command in collection.database.command_calls
        if isinstance(command, dict) and "explain" in command
    ]
    assert len(explain_calls) == 1
    assert embeddings.calls == []
    assert collection.pipeline is None


async def test_hybrid_rejects_and_caches_a_confirmed_pre_8_server_before_embedding() -> None:
    collection = FakeCollection()
    collection.database.server_version = "7.0.18"
    embeddings = FakeEmbeddingGenerator()
    provider = MongoDBRAGProvider(
        hybrid_options(),
        embedding_generator=embeddings,
        collection=collection,  # type: ignore[arg-type]
    )

    for _ in range(2):
        with pytest.raises(MongoDBCapabilityError, match="MongoDB 8.0"):
            await provider.search("query")

    assert collection.database.command_calls == ["buildInfo", "hello"]
    assert embeddings.calls == []


@pytest.mark.parametrize("hydrate", [False, True])
async def test_reranked_results_and_citations_use_final_scores(hydrate: bool) -> None:
    collection = FakeCollection()
    collection.database.server_version = "9.0.0"
    children = [
        {"_id": "a", "content": "A", "parent_id": "p1", "_ragScore": 0.01, "_ragRerankScore": 0.9},
        {"_id": "b", "content": "B", "parent_id": "p2", "_ragScore": 0.03, "_ragRerankScore": 0.0},
    ]
    if hydrate:
        children.append({"_id": "c", "parent_id": "p1", "_ragScore": 0.04, "_ragRerankScore": 0.0})
        parents = [{"_id": "p2", "content": "B"}, {"_id": "p1", "content": "A"}]
        collection.aggregate_responses = [children, parents]
    else:
        collection.documents = children
    provider = MongoDBRAGProvider(
        hybrid_options(
            rerank_model="rerank-2.5",
            parent=MongoDBRAGParentOptions() if hydrate else None,
        ),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    results = await provider.search("question")

    assert [result.id for result in results] == (["p1", "p2"] if hydrate else ["a", "b"])
    for result, retrieval, rerank in zip(results, (0.01, 0.03), (0.9, 0.0), strict=True):
        assert result.score == result.rerank_score == rerank
        assert result.score_details == {
            "retrieval_score": retrieval,
            "rerank_score": rerank,
            "rerank_model": "rerank-2.5",
        }
        properties = result.to_citation().get("additional_properties")
        assert properties is not None
        assert properties["score"] == properties["rerank_score"] == rerank
        assert properties["score_details"] == result.score_details


async def test_hybrid_caches_supported_capability_and_preserves_raw_fused_score() -> None:
    collection = FakeCollection()
    document = {
        "_id": "physical-1",
        "content": "Fused result",
        "_ragScore": 0.024,
        "_ragScoreDetails": {"value": 0.024},
    }
    collection.documents = [document]
    provider = MongoDBRAGProvider(
        hybrid_options(),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    first = await provider.search("first")
    second = await provider.search("second")

    build_info, hello, explain = collection.database.command_calls
    assert (build_info, hello) == ("buildInfo", "hello")
    assert isinstance(explain, dict) and "explain" in explain
    assert len(collection.pipelines) == 2
    assert first[0].score == second[0].score == 0.024
    assert first[0].rerank_score is None
    assert first[0].score_details is None
    assert first[0].raw_document is document


@pytest.mark.parametrize("automated", [False, True])
async def test_hybrid_success_cache_expires_and_refreshes(
    automated: bool, monkeypatch: pytest.MonkeyPatch
) -> None:
    now = 100.0
    monkeypatch.setattr(
        "agent_framework_mongodb.rag.provider.time", SimpleNamespace(monotonic=lambda: now)
    )
    collection = FakeCollection()
    provider = MongoDBRAGProvider(
        hybrid_options(
            vector_dimensions=None if automated else 3,
            automated_embedding_model="voyage-4" if automated else None,
        ),
        embedding_generator=None if automated else FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
        capability_cache_ttl=10,
    )

    assert (await provider.validate_capabilities()).supported
    probe = collection.database.command_calls.copy()
    assert len(probe) == 3
    now += 9
    await provider.validate_capabilities()
    assert collection.database.command_calls == probe
    await provider.validate_capabilities(refresh=True)
    assert collection.database.command_calls == probe * 2
    now += 9
    await provider.validate_capabilities()
    assert collection.database.command_calls == probe * 2
    now += 1
    await provider.validate_capabilities()
    assert collection.database.command_calls == probe * 3


async def test_hybrid_default_id_relies_on_rank_fusion_for_deduplication() -> None:
    collection = FakeCollection()
    provider = MongoDBRAGProvider(
        hybrid_options(include_score_details=True, top_k=3),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    await provider.search("query")

    assert collection.pipelines[0][1:] == [
        {"$set": {"_ragScore": {"$meta": "score"}, "_ragScoreDetails": {"$meta": "scoreDetails"}}},
        {"$match": {"_ragScore": {"$gt": 0}}},
        {"$sort": {"_ragScore": -1, "_id": 1}},
        {"$limit": 3},
    ]


@pytest.mark.parametrize("id_fields", [{}, {"_id": None}, {"_id": ""}, {"_id": " \t\n"}])
@pytest.mark.parametrize("hydrate", [False, True])
async def test_invalid_result_id_raises_mapping_error(
    id_fields: dict[str, object], hydrate: bool
) -> None:
    collection = FakeCollection()
    document = {**id_fields, "content": "Result", "_ragScore": 0.02}
    if hydrate:
        child = {"parent_id": id_fields.get("_id") or "parent", "_ragScore": 0.02}
        collection.aggregate_responses = [[child], [document]]
    else:
        collection.documents = [document]
    provider = MongoDBRAGProvider(
        hybrid_options(parent=MongoDBRAGParentOptions() if hydrate else None),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    with pytest.raises(MongoDBMappingError, match="ID field"):
        await provider.search("query")


@pytest.mark.parametrize("identifier", [0, ObjectId()])
async def test_non_string_result_id_is_preserved(identifier: object) -> None:
    collection = FakeCollection()
    collection.documents = [{"_id": identifier, "content": "Result", "_ragScore": 0.02}]
    provider = MongoDBRAGProvider(
        hybrid_options(),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    results = await provider.search("query")
    assert results[0].id == identifier


@pytest.mark.parametrize(
    ("failure", "expected"),
    [
        (OperationFailure("unknown probe failure", code=8), MongoDBRetrievalError),
        (OperationFailure("server shutting down", code=91), MongoDBTransientRetrievalError),
        (OperationFailure("$rankFusion not supported", code=9), MongoDBConfigurationError),
    ],
)
async def test_hybrid_does_not_cache_an_inconclusive_capability_failure(
    failure: OperationFailure, expected: type[Exception]
) -> None:
    collection = FakeCollection()
    collection.database.explain_error = failure
    collection.documents = [{"_id": "doc-1", "content": "Recovered result", "_ragScore": 0.02}]
    provider = MongoDBRAGProvider(
        hybrid_options(),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    with pytest.raises(expected):
        await provider.search("first")
    collection.database.explain_error = None
    results = await provider.search("second")

    explain_calls = [
        command
        for command in collection.database.command_calls
        if isinstance(command, dict) and "explain" in command
    ]
    assert len(explain_calls) == 2
    assert [result.id for result in results] == ["doc-1"]


@pytest.mark.parametrize("boundary", ["capability", "embedding", "aggregate", "cursor"])
async def test_hybrid_propagates_cancellation_from_every_async_boundary(boundary: str) -> None:
    class CancellingEmbeddingGenerator(FakeEmbeddingGenerator):
        async def _generate(
            self,
            values: Sequence[str],
        ) -> GeneratedEmbeddings[list[float], Any]:
            del values
            raise asyncio.CancelledError

    collection = FakeCollection()
    embedding_generator: FakeEmbeddingGenerator = FakeEmbeddingGenerator()
    if boundary == "capability":
        collection.database.explain_error = asyncio.CancelledError()
    elif boundary == "embedding":
        embedding_generator = CancellingEmbeddingGenerator()
    elif boundary == "aggregate":
        collection.aggregate_error = asyncio.CancelledError()
    else:
        collection.cursor_error = asyncio.CancelledError()
    provider = MongoDBRAGProvider(
        hybrid_options(),
        embedding_generator=embedding_generator,
        collection=collection,  # type: ignore[arg-type]
    )

    with pytest.raises(asyncio.CancelledError):
        await provider.search("query")


async def test_hybrid_context_provider_fails_open_only_for_transient_retrieval(
    caplog: pytest.LogCaptureFixture,
) -> None:
    collection = FakeCollection()
    collection.aggregate_error = OperationFailure(
        "sensitive-host.invalid secret query",
        code=91,
    )
    direct = MongoDBRAGProvider(
        hybrid_options(),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )
    provider = MongoDBRAGContextProvider(direct)
    context = SessionContext(input_messages=[Message("user", ["secret hybrid query"])])

    await provider.before_run(
        agent=object(),
        session=AgentSession(),
        context=context,
        state={},
    )

    assert context.context_messages == {}
    assert "secret hybrid query" not in caplog.text
    assert "sensitive-host" not in caplog.text


async def test_hybrid_context_provider_does_not_suppress_capability_failure() -> None:
    collection = FakeCollection()
    collection.database.server_version = "7.0.18"
    provider = MongoDBRAGContextProvider(
        MongoDBRAGProvider(
            hybrid_options(),
            embedding_generator=FakeEmbeddingGenerator(),
            collection=collection,  # type: ignore[arg-type]
        )
    )

    with pytest.raises(MongoDBCapabilityError):
        await provider.before_run(
            agent=object(),
            session=AgentSession(),
            context=SessionContext(input_messages=[Message("user", ["query"])]),
            state={},
        )


async def test_hybrid_parent_hydration_reapplies_only_mandatory_authorization() -> None:
    collection = FakeCollection()
    parent_document = {
        "_id": "parent-1",
        "tenant_id": "tenant-a",
        "record_type": "parent",
        "content": "Authorized parent",
    }
    child_document = {
        "_id": "chunk-1",
        "parent_id": "parent-1",
        "tenant_id": "tenant-a",
        "record_type": "child",
        "content": "matching child",
        "_ragScore": 0.03,
    }
    collection.aggregate_responses = [[child_document], [parent_document]]
    provider = MongoDBRAGProvider(
        hybrid_options(parent=MongoDBRAGParentOptions()),
        embedding_generator=FakeEmbeddingGenerator(),
        collection=collection,  # type: ignore[arg-type]
    )

    results = await provider.search(
        "parent query",
        options=MongoDBRAGSearchOptions(filter=GreaterThanOrEqualFilter("published_year", 2025)),
    )

    assert [(result.id, result.text, result.score) for result in results] == [
        ("parent-1", "Authorized parent", 0.03)
    ]
    assert results[0].raw_document is parent_document
    rank_fusion = collection.pipelines[0][0]["$rankFusion"]
    vector_filter = rank_fusion["input"]["pipelines"]["vector"][0]["$vectorSearch"]["filter"]
    search_filter = rank_fusion["input"]["pipelines"]["text"][0]["$search"]["compound"]["filter"]
    assert vector_filter == {
        "$and": [
            {
                "$and": [
                    {"tenant_id": {"$eq": "tenant-a"}},
                    {"published_year": {"$gte": 2025}},
                ]
            },
            {"record_type": {"$eq": "child"}},
        ]
    }
    assert search_filter == [
        {
            "compound": {
                "filter": [
                    {"equals": {"path": "tenant_id", "value": "tenant-a"}},
                    {"range": {"path": "published_year", "gte": 2025}},
                ]
            }
        },
        {"equals": {"path": "record_type", "value": "child"}},
    ]
    assert collection.pipelines[1] == [
        {
            "$match": {
                "$and": [
                    {"_id": {"$in": ["parent-1"]}},
                    {"tenant_id": {"$eq": "tenant-a"}},
                ]
            }
        }
    ]
