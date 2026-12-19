from __future__ import annotations

import asyncio
import runpy
from collections.abc import Awaitable, Sequence
from dataclasses import replace
from pathlib import Path
from typing import Any

import pytest
from agent_framework import Embedding, GeneratedEmbeddings

from agent_framework_mongodb import (
    MongoDBIndexFailedError,
    MongoDBIndexMismatchError,
    MongoDBIndexNotReadyError,
    MongoDBIndexState,
    MongoDBMemoryContextProvider,
    MongoDBRAGContextProvider,
    MongoDBRAGProvider,
    MongoDBRAGProviderOptions,
    MongoDBRegularIndexDefinition,
    MongoDBSearchMode,
    MongoDBTimeoutError,
    MongoDBVectorIndexDefinition,
)


class Embeddings:
    additional_properties: dict[str, Any] = {}

    def get_embeddings(
        self, values: Sequence[str], *, options: Any | None = None
    ) -> Awaitable[GeneratedEmbeddings[list[float], Any]]:
        del options

        async def generate() -> GeneratedEmbeddings[list[float], Any]:
            return GeneratedEmbeddings([Embedding(vector=[1.0, 0.0, 0.5]) for _ in values])

        return generate()


class Cursor:
    def __init__(self, documents: list[dict[str, Any]]) -> None:
        self.documents = documents

    async def to_list(self, *, length: int | None) -> list[dict[str, Any]]:
        return self.documents if length is None else self.documents[:length]


class Collection:
    def __init__(self) -> None:
        self.search_indexes: list[dict[str, Any]] = []
        self.regular_indexes: list[dict[str, Any]] = [{"name": "_id_", "key": {"_id": 1}}]
        self.created: list[Any] = []
        self.updated: list[tuple[str, dict[str, Any]]] = []
        self.dropped_search: list[str] = []
        self.dropped_regular: list[str] = []
        self.search_index_reads = 0

    async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
        self.search_index_reads += 1
        documents = self.search_indexes
        if name is not None:
            documents = [item for item in documents if item["name"] == name]
        return Cursor(documents)

    async def create_search_index(self, model: Any) -> str:
        self.created.append(model)
        document = model.document
        self.search_indexes.append(
            {
                "name": document["name"],
                "type": document.get("type", "search"),
                "status": "BUILDING",
                "queryable": False,
                "latestDefinition": document["definition"],
            }
        )
        return str(document["name"])

    async def update_search_index(self, name: str, definition: dict[str, Any]) -> None:
        self.updated.append((name, definition))

    async def drop_search_index(self, name: str) -> None:
        self.dropped_search.append(name)
        self.search_indexes = [item for item in self.search_indexes if item["name"] != name]

    async def list_indexes(self) -> Cursor:
        return Cursor(self.regular_indexes)

    async def create_index(self, keys: Any, **kwargs: Any) -> str:
        self.regular_indexes.append({"name": kwargs["name"], "key": dict(keys), **kwargs})
        return str(kwargs["name"])

    async def drop_index(self, name: str) -> None:
        self.dropped_regular.append(name)
        self.regular_indexes = [item for item in self.regular_indexes if item["name"] != name]


class SequencedCollection(Collection):
    def __init__(self, responses: list[list[dict[str, Any]]]) -> None:
        super().__init__()
        self.responses = responses

    async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
        del name
        self.search_index_reads += 1
        position = min(self.search_index_reads - 1, len(self.responses) - 1)
        return Cursor(self.responses[position])

    async def create_search_index(self, model: Any) -> str:
        self.created.append(model)
        return str(model.document["name"])


class BlockingCollection(Collection):
    def __init__(self) -> None:
        super().__init__()
        self.request_started = asyncio.Event()
        self.request_cancelled = False

    async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
        del name
        self.request_started.set()
        try:
            await asyncio.Event().wait()
        except asyncio.CancelledError:
            self.request_cancelled = True
            raise
        raise AssertionError("unreachable")


class FailingOnCancellationCollection(Collection):
    def __init__(self) -> None:
        super().__init__()
        self.request_started = asyncio.Event()
        self.child_failure = RuntimeError("child failed while cancellation completed")

    async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
        del name
        self.request_started.set()
        try:
            await asyncio.Event().wait()
        except asyncio.CancelledError:
            raise self.child_failure
        raise AssertionError("unreachable")


class FailingCollection(Collection):
    async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
        del name
        raise RuntimeError("ordinary child failure")


class TimingOutCollection(Collection):
    async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
        del name
        raise TimeoutError


def memory(collection: Collection) -> MongoDBMemoryContextProvider:
    return MongoDBMemoryContextProvider(
        Embeddings(),
        vector_dimensions=3,
        application_id="app",
        retention=__import__("datetime").timedelta(days=7),
        collection=collection,  # type: ignore[arg-type]
    )


def rag(collection: Collection) -> MongoDBRAGContextProvider:
    direct = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=MongoDBSearchMode.HYBRID_RRF,
            vector_dimensions=3,
            vector_index_name="knowledge_vector",
            search_index_name="knowledge_search",
        ),
        embedding_generator=Embeddings(),
        collection=collection,  # type: ignore[arg-type]
    )
    return MongoDBRAGContextProvider(direct)


@pytest.fixture
def auto_embed_index() -> dict[str, Any]:
    return {
        "name": "knowledge_vector",
        "type": "vectorSearch",
        "status": "READY",
        "queryable": True,
        "latestDefinitionVersion": {"version": 1},
        "latestDefinition": {
            "fields": [
                {
                    "type": "autoEmbed",
                    "path": "content",
                    "modality": "text",
                    "model": "voyage-4",
                }
            ]
        },
    }


def automated_rag(index: dict[str, Any], similarity: str) -> MongoDBRAGProvider:
    collection = Collection()
    collection.search_indexes.append(index)
    return MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=MongoDBSearchMode.VECTOR_ANN,
            automated_embedding_model="voyage-4",
            vector_index_name="knowledge_vector",
            similarity=similarity,
        ),
        collection=collection,  # type: ignore[arg-type]
    )


async def test_memory_vector_facade_reports_building_then_ready_and_drops_explicitly() -> None:
    collection = Collection()
    provider = memory(collection)

    accepted = await provider.create_vector_search_index()
    assert accepted.state is MongoDBIndexState.BUILDING
    assert accepted.queryable is False

    collection.search_indexes[0]["status"] = "READY"
    collection.search_indexes[0]["queryable"] = True
    ready = await provider.wait_until_vector_search_index_ready(timeout=0.1, poll_interval=0.01)
    assert ready.state is MongoDBIndexState.READY
    assert ready.definition.name == "agent_framework_memory"

    await provider.drop_vector_search_index()
    assert collection.dropped_search == ["agent_framework_memory"]


async def test_automated_vector_index_creates_and_validates_model_path_and_filters() -> None:
    collection = Collection()
    provider = MongoDBMemoryContextProvider(
        automated_embedding_model="voyage-4",
        user_id="test-user",
        collection=collection,  # type: ignore[arg-type]
    )

    accepted = await provider.create_vector_search_index()
    definition = accepted.definition
    assert isinstance(definition, MongoDBVectorIndexDefinition)
    assert definition.automated_embedding_model == "voyage-4"
    assert definition.dimensions is None
    stored = collection.search_indexes[0]
    assert stored["type"] == "vectorSearch"
    fields = stored["latestDefinition"]["fields"]
    assert fields[0] == {
        "type": "autoEmbed",
        "path": "content",
        "modality": "text",
        "model": "voyage-4",
        "similarity": "cosine",
    }
    assert definition.document()["fields"] == fields
    assert {field["path"] for field in fields[1:]} == {
        "application_id",
        "agent_id",
        "user_id",
        "session_id",
    }

    stored.update(status="READY", queryable=True)
    fields[0].pop("similarity")  # Atlas can omit default settings in an index definition.
    observed = replace(definition, filter_paths=tuple(sorted(definition.filter_paths)))
    assert (await provider.validate_vector_search_index()).definition == observed
    assert (await provider.list_vector_search_indexes())[0].definition == observed

    fields[0]["numDimensions"] = 512
    inspected = (await provider.inspect_vector_search_index()).definition
    assert isinstance(inspected, MongoDBVectorIndexDefinition)
    assert inspected.dimensions == 512
    serialized = inspected.document()["fields"]
    assert isinstance(serialized, list)
    assert serialized[0]["numDimensions"] == 512
    del fields[0]["numDimensions"]

    fields[0]["model"] = "voyage-4-lite"
    with pytest.raises(MongoDBIndexMismatchError, match="model or modality"):
        await provider.validate_vector_search_index()
    await provider.ensure_vector_search_index(wait_until_ready=False)
    assert collection.updated == [(provider.index_name, definition.document())]

    fields[0].update(model="voyage-4", path="somewhere_else")
    with pytest.raises(MongoDBIndexMismatchError, match="path"):
        await provider.validate_vector_search_index()
    fields[0]["path"] = "content"
    fields.pop()
    with pytest.raises(MongoDBIndexMismatchError, match="missing required filter paths"):
        await provider.validate_vector_search_index()


async def test_hybrid_index_facades_handle_atlas_local_index_metadata() -> None:
    collection = Collection()
    provider = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=MongoDBSearchMode.HYBRID_RRF,
            automated_embedding_model="voyage-4",
            vector_index_name="knowledge_vector",
            search_index_name="knowledge_search",
        ),
        collection=collection,  # type: ignore[arg-type]
    )
    await provider.create_vector_search_index()
    await provider.create_search_index()
    vector_index, search_index = collection.search_indexes
    for index in (vector_index, search_index):
        del index["type"]
        index.update(status="READY", queryable=True)

    assert [index.definition.name for index in await provider.list_vector_search_indexes()] == [
        "knowledge_vector"
    ]
    assert [index.definition.name for index in await provider.list_search_indexes()] == [
        "knowledge_search"
    ]
    vector = await provider.ensure_vector_search_index(wait_until_ready=True, timeout=0.1)
    search = await provider.ensure_search_index(wait_until_ready=True, timeout=0.1)
    assert vector.state is MongoDBIndexState.READY
    assert search.state is MongoDBIndexState.READY
    assert collection.updated == []

    vector_index["type"] = "search"
    with pytest.raises(MongoDBIndexMismatchError, match="wrong index type"):
        await provider.validate_vector_search_index()


async def test_automated_index_reads_effective_similarity_from_active_definition(
    auto_embed_index: dict[str, Any],
) -> None:
    field = auto_embed_index["latestDefinition"]["fields"][0]
    auto_embed_index["statusDetail"] = [
        {
            "mainIndex": {
                "definitionVersion": {"version": 1},
                "definition": {
                    "fields": [{**field, "quantization": "float", "similarity": "dotProduct"}]
                },
            },
        }
    ]
    provider = automated_rag(auto_embed_index, "dotProduct")

    inspected = await provider.inspect_vector_search_index()
    validated = await provider.validate_vector_search_index()
    assert isinstance(inspected.definition, MongoDBVectorIndexDefinition)
    assert inspected.definition.similarity == "dotProduct"
    assert validated.definition == inspected.definition

    cosine_provider = automated_rag(auto_embed_index, "cosine")
    with pytest.raises(MongoDBIndexMismatchError, match="wrong similarity"):
        await cosine_provider.validate_vector_search_index()

    # An explicit setting in the requested definition takes precedence.
    field["similarity"] = "cosine"
    assert (await cosine_provider.validate_vector_search_index()).definition == (
        await cosine_provider.inspect_vector_search_index()
    ).definition


@pytest.mark.parametrize(
    "quantization, expected",
    [
        (None, "cosine"),
        ("scalar", "cosine"),
        ("float", "dotProduct"),
        ("binary", "euclidean"),
        ("binaryNoRescore", "euclidean"),
    ],
)
async def test_automated_index_infers_similarity_without_active_definition(
    auto_embed_index: dict[str, Any], quantization: str | None, expected: str
) -> None:
    field = auto_embed_index["latestDefinition"]["fields"][0]
    if quantization is not None:
        field["quantization"] = quantization
    result = await automated_rag(auto_embed_index, expected).validate_vector_search_index()

    assert isinstance(result.definition, MongoDBVectorIndexDefinition)
    assert result.definition.similarity == expected


async def test_automated_index_ignores_stale_and_unrelated_active_fields(
    auto_embed_index: dict[str, Any],
) -> None:
    field = auto_embed_index["latestDefinition"]["fields"][0]
    effective = {**field, "similarity": "dotProduct"}
    auto_embed_index["statusDetail"] = [
        {
            "mainIndex": {
                "definitionVersion": {"version": 0},
                "definition": {"fields": [effective]},
            }
        },
        {
            "mainIndex": {
                "definitionVersion": {"version": 1},
                "definition": {
                    "fields": [
                        {**effective, "path": "title"},
                        {**effective, "type": "vector"},
                        {**effective, "similarity": 42},
                    ]
                },
            }
        },
    ]
    provider = automated_rag(auto_embed_index, "cosine")

    result = await provider.validate_vector_search_index()
    assert isinstance(result.definition, MongoDBVectorIndexDefinition)
    assert result.definition.similarity == "cosine"
    with pytest.raises(MongoDBIndexMismatchError, match="wrong similarity"):
        await automated_rag(auto_embed_index, "dotProduct").validate_vector_search_index()


@pytest.mark.parametrize(
    "metadata",
    [
        {"latestDefinitionVersion": None},
        {"statusDetail": "invalid"},
        {"statusDetail": [None, {"mainIndex": None}]},
        {
            "statusDetail": [
                {"mainIndex": {"definitionVersion": {"version": 1}, "definition": None}},
                {
                    "mainIndex": {
                        "definitionVersion": {"version": 1},
                        "definition": {"fields": "invalid"},
                    }
                },
            ]
        },
    ],
)
async def test_automated_index_ignores_malformed_active_metadata(
    auto_embed_index: dict[str, Any], metadata: dict[str, Any]
) -> None:
    auto_embed_index["statusDetail"] = []
    auto_embed_index.update(metadata)

    result = await automated_rag(auto_embed_index, "cosine").validate_vector_search_index()
    assert isinstance(result.definition, MongoDBVectorIndexDefinition)
    assert result.definition.similarity == "cosine"


@pytest.mark.parametrize(
    "definition, message",
    [
        (None, "no inspectable definition"),
        ({"fields": {}}, "no fields definition"),
        ({"fields": [None, "invalid"]}, "no fields definition"),
    ],
)
async def test_automated_index_rejects_malformed_requested_definition(
    auto_embed_index: dict[str, Any], definition: object, message: str
) -> None:
    auto_embed_index["latestDefinition"] = definition

    with pytest.raises(MongoDBIndexMismatchError, match=message):
        await automated_rag(auto_embed_index, "cosine").validate_vector_search_index()


@pytest.mark.parametrize("definition", [None, {}])
async def test_automated_index_rejects_unknown_index_type(
    auto_embed_index: dict[str, Any], definition: object
) -> None:
    del auto_embed_index["type"]
    auto_embed_index["latestDefinition"] = definition

    with pytest.raises(MongoDBIndexMismatchError, match="wrong index type"):
        await automated_rag(auto_embed_index, "cosine").validate_vector_search_index()


@pytest.mark.parametrize("existing_automated", [False, True])
async def test_memory_ensure_does_not_replace_an_index_from_the_other_embedding_mode(
    existing_automated: bool,
) -> None:
    collection = Collection()
    manual = memory(collection)
    automated = MongoDBMemoryContextProvider(
        automated_embedding_model="voyage-4",
        application_id="app",
        collection=collection,  # type: ignore[arg-type]
    )
    existing, target = (automated, manual) if existing_automated else (manual, automated)
    await existing.create_vector_search_index()
    collection.search_indexes[0].update(status="READY", queryable=True)

    with pytest.raises(MongoDBIndexMismatchError, match="Use a different index name"):
        await target.ensure_vector_search_index(wait_until_ready=False)

    assert collection.updated == []
    await existing.validate_vector_search_index()


async def test_memory_regular_compound_and_ttl_indexes_are_separate_and_validated() -> None:
    collection = Collection()
    provider = memory(collection)

    created = await provider.create_regular_indexes()
    assert [result.definition.name for result in created] == [
        "memory_scope_admin",
        "memory_expiration_ttl",
    ]
    validated = await provider.validate_regular_indexes()
    assert len(validated) == 2
    assert isinstance(validated[1].definition, MongoDBRegularIndexDefinition)
    assert validated[1].definition.expire_after_seconds == 0

    collection.regular_indexes[-1]["expireAfterSeconds"] = 60
    with pytest.raises(MongoDBIndexMismatchError, match="memory_expiration_ttl"):
        await provider.validate_regular_indexes()

    repaired = await provider.update_regular_index("memory_expiration_ttl")
    assert isinstance(repaired.definition, MongoDBRegularIndexDefinition)
    assert repaired.definition.expire_after_seconds == 0
    await provider.drop_regular_index("memory_expiration_ttl")
    assert collection.dropped_regular == [
        "memory_expiration_ttl",
        "memory_expiration_ttl",
    ]


async def test_rag_context_facade_manages_vector_and_search_indexes_independently() -> None:
    collection = Collection()
    provider = rag(collection)

    vector = await provider.create_vector_search_index()
    search = await provider.create_search_index()
    collection.search_indexes.append(
        {
            "name": "unrelated_memory_vector",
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
                    }
                ]
            },
        }
    )
    assert vector.definition.index_type == "vectorSearch"
    assert isinstance(vector.definition, MongoDBVectorIndexDefinition)
    assert vector.definition.document()["fields"] == [
        {"type": "vector", "path": "embedding", "numDimensions": 3, "similarity": "cosine"}
    ]
    assert search.definition.index_type == "search"
    assert [result.definition.name for result in await provider.list_indexes()] == [
        "knowledge_vector",
        "knowledge_search",
    ]

    await provider.update_vector_search_index()
    await provider.update_search_index()
    assert [name for name, _ in collection.updated] == [
        "knowledge_vector",
        "knowledge_search",
    ]

    await provider.drop_vector_search_index()
    await provider.drop_search_index()
    assert collection.dropped_search == ["knowledge_vector", "knowledge_search"]


async def test_failed_index_is_not_automatically_retried_or_updated() -> None:
    collection = Collection()
    provider = rag(collection)
    await provider.create_vector_search_index()
    collection.search_indexes[0]["status"] = "FAILED"

    with pytest.raises(MongoDBIndexFailedError, match="explicitly update, drop, or recreate"):
        await provider.ensure_vector_search_index()
    assert collection.updated == []


async def test_wait_distinguishes_ready_not_queryable_and_timeout() -> None:
    collection = Collection()
    provider = rag(collection)
    await provider.create_vector_search_index()
    collection.search_indexes[0]["status"] = "READY"

    inspected = await provider.inspect_vector_search_index()
    assert inspected.state is MongoDBIndexState.READY_NOT_QUERYABLE
    with pytest.raises(MongoDBIndexNotReadyError, match="READY_NOT_QUERYABLE.*remediation"):
        await provider.wait_until_vector_search_index_ready(timeout=0.01, poll_interval=0.005)


async def test_cancellation_propagates_from_polling_delay() -> None:
    collection = Collection()
    provider = rag(collection)
    await provider.create_search_index()

    task = asyncio.create_task(provider.wait_until_search_index_ready(timeout=10, poll_interval=10))
    await asyncio.sleep(0)
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task


async def test_external_cancellation_interrupts_an_active_poll_request() -> None:
    collection = BlockingCollection()
    provider = rag(collection)

    task = asyncio.create_task(
        provider.wait_until_vector_search_index_ready(timeout=10, poll_interval=1)
    )
    await collection.request_started.wait()
    task.cancel()

    with pytest.raises(asyncio.CancelledError):
        await task
    assert collection.request_cancelled is True


async def test_parent_cancellation_wins_when_child_fails_during_cancellation() -> None:
    collection = FailingOnCancellationCollection()
    provider = rag(collection)
    task = asyncio.create_task(
        provider.wait_until_vector_search_index_ready(timeout=10, poll_interval=1)
    )
    await collection.request_started.wait()

    task.cancel()

    with pytest.raises(asyncio.CancelledError):
        await task
    assert collection.child_failure.__traceback__ is not None


async def test_normal_child_failure_is_preserved_without_parent_cancellation() -> None:
    provider = rag(FailingCollection())

    with pytest.raises(RuntimeError, match="ordinary child failure"):
        await provider.wait_until_vector_search_index_ready(timeout=1, poll_interval=0.01)


async def test_asyncio_timeout_from_poll_request_becomes_stable_timeout_state() -> None:
    provider = rag(TimingOutCollection())

    with pytest.raises(MongoDBIndexNotReadyError, match="TIMEOUT.*remediation"):
        await provider.wait_until_search_index_ready(timeout=1, poll_interval=0.01)


async def test_asyncio_timeout_from_direct_inspection_becomes_stable_error() -> None:
    provider = rag(TimingOutCollection())

    with pytest.raises(MongoDBTimeoutError, match="inspection timed out"):
        await provider.inspect_vector_search_index()


async def test_create_acceptance_does_not_inspect_a_stale_ready_definition() -> None:
    stale_ready: dict[str, Any] = {
        "name": "knowledge_vector",
        "type": "vectorSearch",
        "status": "READY",
        "queryable": True,
        "latestDefinition": {
            "fields": [
                {
                    "type": "vector",
                    "path": "stale_embedding",
                    "numDimensions": 99,
                    "similarity": "euclidean",
                }
            ]
        },
    }
    collection = SequencedCollection([[], [stale_ready]])
    provider = rag(collection)

    accepted = await provider.ensure_vector_search_index(wait_until_ready=False)

    assert accepted.state is MongoDBIndexState.BUILDING
    assert accepted.status == "ACCEPTED"
    assert collection.search_index_reads == 1


async def test_update_acceptance_does_not_reinspect_stale_search_state() -> None:
    stale_ready: dict[str, Any] = {
        "name": "knowledge_search",
        "type": "search",
        "status": "READY",
        "queryable": True,
        "latestDefinition": {"mappings": {"dynamic": False, "fields": {}}},
    }
    collection = SequencedCollection([[stale_ready]])
    provider = rag(collection)

    accepted = await provider.ensure_search_index(wait_until_ready=False)

    assert accepted.state is MongoDBIndexState.BUILDING
    assert accepted.status == "ACCEPTED"
    assert collection.search_index_reads == 1
    assert [name for name, _ in collection.updated] == ["knowledge_search"]


async def test_wait_after_acceptance_ignores_stale_definition_until_matching_ready() -> None:
    stale_ready: dict[str, Any] = {
        "name": "knowledge_vector",
        "type": "vectorSearch",
        "status": "READY",
        "queryable": True,
        "latestDefinition": {
            "fields": [
                {
                    "type": "vector",
                    "path": "stale_embedding",
                    "numDimensions": 99,
                    "similarity": "euclidean",
                }
            ]
        },
    }
    matching_ready: dict[str, Any] = {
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
                {"type": "filter", "path": "record_type"},
            ]
        },
    }
    collection = SequencedCollection([[], [stale_ready], [matching_ready]])
    provider = rag(collection)

    ready = await provider.ensure_vector_search_index(
        wait_until_ready=True, timeout=0.1, poll_interval=0.001
    )

    assert ready.state is MongoDBIndexState.READY
    assert collection.search_index_reads == 3


def test_provisioning_sample_requires_explicit_positive_vector_dimensions(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    sample = runpy.run_path(
        str(Path(__file__).parents[2] / "samples" / "index_provisioning.py"),
        run_name="index_provisioning_test",
    )
    parse_args = sample["parse_args"]
    monkeypatch.delenv("MONGODB_RAG_VECTOR_DIMENSIONS", raising=False)

    with pytest.raises(SystemExit):
        parse_args(["--apply"])
    with pytest.raises(SystemExit):
        parse_args(["--apply", "--vector-dimensions", "0"])
    with pytest.raises(SystemExit):
        parse_args(["--vector-dimensions", "1536"])

    options = parse_args(["--apply", "--vector-dimensions", "1536"])
    assert options.vector_dimensions == 1536
