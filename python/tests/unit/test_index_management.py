from __future__ import annotations

import asyncio
import runpy
from collections.abc import Awaitable, Sequence
from dataclasses import replace
from pathlib import Path
from typing import Any, cast
from unittest.mock import AsyncMock, patch

import pytest
from agent_framework import AgentResponse, Embedding, GeneratedEmbeddings, Message, SessionContext
from pymongo.errors import (
    ConnectionFailure,
    DuplicateKeyError,
    NetworkTimeout,
    OperationFailure,
    PyMongoError,
)

from agent_framework_mongodb import (
    EqualFilter,
    MongoDBAuthorizationError,
    MongoDBCapabilityError,
    MongoDBCheckpointStorage,
    MongoDBCheckpointStorageOptions,
    MongoDBConfigurationError,
    MongoDBHistoryProvider,
    MongoDBHistoryProviderOptions,
    MongoDBIndexFailedError,
    MongoDBIndexMismatchError,
    MongoDBIndexMissingError,
    MongoDBIndexNotReadyError,
    MongoDBIndexSetup,
    MongoDBIndexState,
    MongoDBMemoryContextProvider,
    MongoDBRAGContextProvider,
    MongoDBRAGProvider,
    MongoDBRAGProviderOptions,
    MongoDBRAGSearchOptions,
    MongoDBRegularIndexDefinition,
    MongoDBSearchMode,
    MongoDBSessionStore,
    MongoDBSessionStoreOptions,
    MongoDBTimeoutError,
    MongoDBTransientPersistenceError,
    MongoDBTransientRetrievalError,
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
        self.name = "test_collection"
        self.database = AsyncMock()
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


def memory(
    collection: Collection, *, auto_create_indexes: bool = False
) -> MongoDBMemoryContextProvider:
    return MongoDBMemoryContextProvider(
        Embeddings(),
        vector_dimensions=3,
        auto_create_indexes=auto_create_indexes,
        application_id="app",
        retention=__import__("datetime").timedelta(days=7),
        collection=collection,  # type: ignore[arg-type]
    )


def rag(collection: Collection, *, auto_create_indexes: bool = False) -> MongoDBRAGContextProvider:
    direct = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=MongoDBSearchMode.HYBRID_RRF,
            auto_create_indexes=auto_create_indexes,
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


@pytest.mark.parametrize("operation", ["create", "update", "drop"])
@pytest.mark.parametrize("vector", [True, False], ids=["vector", "full_text"])
async def test_search_index_command_failure_preserves_context_and_cause(
    operation: str, vector: bool
) -> None:
    collection = Collection()
    provider = rag(collection)
    name = "knowledge_vector" if vector else "knowledge_search"
    commands = {
        "create": provider.create_vector_search_index if vector else provider.create_search_index,
        "update": provider.update_vector_search_index if vector else provider.update_search_index,
        "drop": provider.drop_vector_search_index if vector else provider.drop_search_index,
    }
    failure = OperationFailure("secret command", code=13)
    with patch.object(collection, f"{operation}_search_index", side_effect=failure):
        with pytest.raises(MongoDBIndexFailedError, match=f"{operation} index '{name}'") as error:
            await commands[operation]()
    assert error.value.__cause__ is failure
    assert "secret" not in str(error.value)


@pytest.mark.parametrize("operation", ["create", "drop"])
async def test_memory_regular_index_command_failure_preserves_context_and_cause(
    operation: str,
) -> None:
    collection = Collection()
    provider = memory(collection)
    failure = OperationFailure("secret command", code=13)
    with patch.object(collection, f"{operation}_index", side_effect=failure):
        with pytest.raises(
            MongoDBIndexFailedError, match=f"{operation} regular index 'memory_scope_admin'"
        ) as error:
            if operation == "create":
                await provider.create_regular_indexes()
            else:
                await provider.drop_regular_index("memory_scope_admin")
    assert error.value.__cause__ is failure
    assert "secret" not in str(error.value)


@pytest.mark.parametrize(
    "options",
    [
        {"unique": True},
        {"sparse": True},
        {"partialFilterExpression": {"tenant": {"$eq": "secret-tenant"}}},
        {"expireAfterSeconds": 60},
    ],
)
async def test_memory_rejects_incompatible_regular_indexes_without_replacement(
    options: dict[str, Any],
) -> None:
    collection = Collection()
    provider = memory(collection)
    await provider.create_regular_indexes()
    ttl = collection.regular_indexes[-1]
    ttl.update(options)
    inspected = await provider.inspect_regular_index("memory_expiration_ttl")
    assert isinstance(inspected.definition, MongoDBRegularIndexDefinition)
    assert inspected.definition.unique is options.get("unique", False)
    assert inspected.definition.sparse is options.get("sparse", False)
    assert inspected.definition.partial_filter_expression == options.get("partialFilterExpression")
    assert "secret-tenant" not in repr(inspected)
    with pytest.raises(MongoDBIndexMismatchError, match="memory_expiration_ttl"):
        await provider.validate_regular_indexes()

    # A later conflict must be detected before creating an earlier missing index.
    del collection.regular_indexes[1]
    before = [dict(index) for index in collection.regular_indexes]
    for provision in (provider.ensure_regular_indexes, provider.create_regular_indexes):
        with pytest.raises(MongoDBIndexMismatchError, match="migrate or recreate") as error:
            await provision()
        assert "secret-tenant" not in str(error.value)
        assert collection.regular_indexes == before
        assert not collection.dropped_regular


async def test_regular_index_inspection_snapshots_nested_partial_filters() -> None:
    collection = Collection()
    provider = memory(collection)
    await provider.create_regular_indexes()
    values = ["active", "archived"]
    collection.regular_indexes[1]["partialFilterExpression"] = {"status": {"$in": values}}
    inspected = await provider.inspect_regular_index("memory_scope_admin")
    values.clear()
    assert isinstance(inspected.definition, MongoDBRegularIndexDefinition)
    assert inspected.definition.partial_filter_expression == {
        "status": {"$in": ("active", "archived")}
    }
    with pytest.raises(MongoDBIndexMismatchError, match="memory_scope_admin"):
        await provider.ensure_regular_indexes()
    assert not collection.dropped_regular


async def test_memory_regular_index_defaults_and_positional_constructor() -> None:
    collection = Collection()
    provider = memory(collection)
    created = await provider.ensure_regular_indexes()
    assert created[-1].definition == MongoDBRegularIndexDefinition(
        "memory_expiration_ttl", (("expires_at", 1),), 0, None, "regular"
    )
    collection.regular_indexes[-1].update(unique=False, sparse=False)
    assert await provider.validate_regular_indexes() == created
    assert await provider.ensure_regular_indexes() == created
    assert len(collection.regular_indexes) == 3
    assert not collection.dropped_regular


@pytest.mark.parametrize("code", [85, 86])
async def test_explicit_and_first_use_regular_index_conflicts_require_migration(code: int) -> None:
    collection = Collection()
    store = MongoDBSessionStore(
        cast(Any, collection),
        options=MongoDBSessionStoreOptions(tenant_id="tenant", auto_create_indexes=True),
    )
    failure = OperationFailure("secret server details", code=code)
    with patch.object(collection, "create_index", side_effect=failure):
        with pytest.raises(MongoDBIndexMismatchError) as explicit:
            await store.ensure_indexes()
        with pytest.raises(MongoDBIndexMismatchError) as automatic:
            await store.get("session")
    for error in (explicit.value, automatic.value):
        assert error.__cause__ is failure
        assert "session_store_scope_identity" in str(error)
        assert "migrate or recreate" in str(error)
        assert "secret" not in str(error)
    assert not collection.dropped_regular


async def test_regular_index_validation_guidance_across_stores() -> None:
    collection = Collection()
    stores = (
        MongoDBHistoryProvider(
            cast(Any, collection),
            options=MongoDBHistoryProviderOptions(tenant_id="tenant", session_id="session"),
        ),
        MongoDBSessionStore(
            cast(Any, collection), options=MongoDBSessionStoreOptions(tenant_id="tenant")
        ),
        MongoDBCheckpointStorage(
            cast(Any, collection),
            options=MongoDBCheckpointStorageOptions(
                tenant_id="tenant", workflow_name="workflow", session_id="session"
            ),
        ),
    )
    for store in stores:
        names = await store.ensure_indexes()
        await store.validate_indexes()
        index = next(item for item in collection.regular_indexes if item["name"] == names[0])
        index["sparse"] = True
        with pytest.raises(MongoDBIndexMismatchError, match="migrate or recreate") as error:
            await store.validate_indexes()
        assert names[0] in str(error.value)
        assert "ensure_indexes()" not in str(error.value)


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


@pytest.mark.parametrize("vector", [True, False])
@pytest.mark.parametrize(
    "diagnostic",
    [
        {"message": "secret command"},
        {"errorMessage": "secret filter"},
        {"statusDetail": "secret mapping"},
        {"statusDetail": [{"message": "secret value"}]},
    ],
)
async def test_failed_index_is_redacted_and_never_automatically_updated(
    vector: bool, diagnostic: dict[str, Any]
) -> None:
    collection = Collection()
    provider = rag(collection)
    create = provider.create_vector_search_index if vector else provider.create_search_index
    ensure = provider.ensure_vector_search_index if vector else provider.ensure_search_index
    await create()
    collection.search_indexes[0].update(status="FAILED", **diagnostic)
    with pytest.raises(
        MongoDBIndexFailedError, match="FAILED.*explicitly update, drop, or recreate"
    ) as error:
        await ensure()
    assert "secret" not in str(error.value)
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


class BuildingCollection(Collection):
    """Keep builds pending and reject inspection before collection creation."""

    async def aggregate(self, pipeline: list[dict[str, Any]]) -> Cursor:
        return Cursor([])

    async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
        assert self.database.create_collection.await_count > 0
        return await super().list_search_indexes(name=name)


class ReadyCollection(BuildingCollection):
    async def create_search_index(self, model: Any) -> str:
        name = await super().create_search_index(model)
        self.search_indexes[-1].update(status="READY", queryable=True)
        return name


@pytest.mark.parametrize("invalid", [1, "false", None])
def test_auto_setup_requires_a_boolean(invalid: Any) -> None:
    collection = Collection()
    with pytest.raises(MongoDBConfigurationError, match="auto_create_indexes must be a boolean"):
        memory(collection, auto_create_indexes=invalid)
    collection.database.create_collection.assert_not_awaited()


async def test_auto_setup_propagates_failed_index_state_and_retries_after_repair() -> None:
    collection = ReadyCollection()
    provider = memory(collection, auto_create_indexes=True)
    await provider.create_vector_search_index()
    index = collection.search_indexes[0]
    index.update(status="FAILED", queryable=False)
    with pytest.raises(MongoDBIndexFailedError, match="FAILED") as error:
        await provider.search("query")
    assert error.value.__cause__ is None
    index.update(status="READY", queryable=True)
    collection.database.create_collection.reset_mock()
    assert await provider.search("retry") == []
    collection.database.create_collection.assert_awaited_once()
    assert len(collection.created) == 1


async def test_auto_setup_preserves_an_incompatible_full_text_index() -> None:
    collection = ReadyCollection()
    provider = auto_rag(collection, MongoDBSearchMode.FULL_TEXT)
    await provider.create_search_index()
    collection.search_indexes[0]["latestDefinition"]["mappings"]["dynamic"] = False
    with pytest.raises(MongoDBIndexMismatchError, match="dynamic mapping"):
        await provider.search("query")
    assert not collection.updated
    assert not collection.dropped_search


async def test_auto_setup_preserves_an_incompatible_definition() -> None:
    collection = ReadyCollection()
    provider = memory(collection, auto_create_indexes=True)
    await provider.create_vector_search_index()
    collection.search_indexes[0]["latestDefinition"]["fields"][0]["numDimensions"] = 4
    with pytest.raises(MongoDBIndexMismatchError):
        await provider.search("query")
    assert not collection.updated
    assert not collection.dropped_search


async def test_absent_collection_during_inspection_is_a_missing_index() -> None:
    class MissingCollection(Collection):
        async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
            raise OperationFailure("collection missing", code=26)

    collection = MissingCollection()
    provider = memory(collection, auto_create_indexes=True)
    with pytest.raises(
        MongoDBIndexMissingError, match=f"{provider.index_name}.*NamespaceNotFound.*26"
    ):
        await MongoDBIndexSetup.validate_all(memory=provider)
    collection.database.create_collection.assert_not_awaited()


async def test_memory_first_use_serializes_setup_and_warns_once_after_drop(
    caplog: pytest.LogCaptureFixture,
) -> None:
    collection = ReadyCollection()
    provider = memory(collection, auto_create_indexes=True)

    async def yield_during_setup(*args: Any, **kwargs: Any) -> None:
        # Let the second search reach the setup lock before the first one finishes.
        await asyncio.sleep(0)

    collection.database.create_collection.side_effect = yield_during_setup
    collection.database.create_collection.assert_not_awaited()
    assert await asyncio.gather(provider.search("one"), provider.search("two")) == [[], []]
    assert len(collection.created) == 1
    assert "still building" not in caplog.text
    collection.database.create_collection.assert_awaited_once_with(
        collection.name, check_exists=False
    )
    await provider.drop_vector_search_index()
    assert await provider.search("three") == []
    assert await provider.search("four") == []
    assert caplog.text.count("is missing. Run ensure_vector_search_index()") == 1


async def test_memory_retries_failed_setup_and_tolerates_concurrent_collection_creation() -> None:
    collection = ReadyCollection()
    provider = memory(collection, auto_create_indexes=True)
    command = 'not authorized to execute command {create: "secret-tenant"}'
    failure = OperationFailure(command, code=13, details={"errmsg": command})
    collection.database.create_collection.side_effect = [
        failure,
        OperationFailure("already exists", code=48),
    ]
    with pytest.raises(MongoDBIndexFailedError, match="Unauthorized.*13") as error:
        await provider.search("one")
    assert error.value.__cause__ is failure
    assert "secret-tenant" not in str(error.value)
    assert await provider.search("two") == []
    assert len(collection.created) == 1


@pytest.mark.parametrize("vector", [True, False])
async def test_index_creation_reports_server_reason_and_original_cause(vector: bool) -> None:
    failure = OperationFailure(
        "create failed",
        code=26,
        details={
            "codeName": "NamespaceNotFound",
            "errmsg": "collection secret-tenant.kb missing",
            "other": "secret",
        },
    )

    class FailingCreate(ReadyCollection):
        async def create_search_index(self, model: Any) -> str:
            raise failure

    provider = rag(FailingCreate())
    ensure = provider.ensure_vector_search_index if vector else provider.ensure_search_index
    with pytest.raises(MongoDBIndexFailedError, match="NamespaceNotFound.*26") as error:
        await ensure()
    assert error.value.__cause__ is failure
    assert "secret" not in str(error.value)


@pytest.mark.parametrize("mode", [MongoDBSearchMode.FULL_TEXT, MongoDBSearchMode.VECTOR_ANN])
async def test_rag_first_search_only_creates_required_index(
    mode: MongoDBSearchMode, caplog: pytest.LogCaptureFixture
) -> None:
    collection = BuildingCollection()
    vector = mode is MongoDBSearchMode.VECTOR_ANN
    provider = MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=mode,
            auto_create_indexes=True,
            vector_dimensions=3 if vector else None,
            vector_index_name="vector" if vector else None,
            search_index_name=None if vector else "text",
        ),
        embedding_generator=Embeddings() if vector else None,
        collection=collection,  # type: ignore[arg-type]
    )
    assert await provider.search("query") == []
    assert await provider.search("query") == []
    name = "vector" if vector else "text"
    assert [index["name"] for index in collection.search_indexes] == [name]
    assert caplog.text.count(f"Index '{name}' is still building") == 1
    assert collection.search_index_reads == 3  # Setup and one validation per query.
    with pytest.raises(MongoDBIndexNotReadyError):
        await provider.validate_indexes()
    collection.database.create_collection.assert_awaited_once()


async def test_startup_provisions_memory_and_hybrid_rag_and_validates_without_writes() -> None:
    collection = Collection()
    recall = memory(collection, auto_create_indexes=True)
    context = rag(collection)
    with pytest.raises(MongoDBIndexMissingError):
        await MongoDBIndexSetup.validate_all(memory=recall, rag=context)
    collection.database.create_collection.assert_not_awaited()
    await MongoDBIndexSetup.ensure_all(memory=recall, rag=context)
    assert [index["name"] for index in collection.search_indexes] == [
        recall.index_name,
        "knowledge_vector",
        "knowledge_search",
    ]
    with pytest.raises(MongoDBIndexNotReadyError):
        await MongoDBIndexSetup.validate_all(memory=recall, rag=context)
    await MongoDBIndexSetup.validate_all(memory=recall, rag=context.provider, require_ready=False)
    assert len(collection.created) == 3
    assert not collection.updated


def regular_providers(
    collection: Collection,
) -> tuple[MongoDBHistoryProvider, MongoDBSessionStore, MongoDBCheckpointStorage]:
    history = MongoDBHistoryProvider(
        cast(Any, collection),
        options=MongoDBHistoryProviderOptions(tenant_id="tenant", session_id="session"),
    )
    sessions = MongoDBSessionStore(
        cast(Any, collection), options=MongoDBSessionStoreOptions(tenant_id="tenant")
    )
    checkpoints = MongoDBCheckpointStorage(
        cast(Any, collection),
        options=MongoDBCheckpointStorageOptions(
            tenant_id="tenant", workflow_name="workflow", session_id="session"
        ),
    )
    return history, sessions, checkpoints


async def test_startup_validates_all_five_providers_without_mutation() -> None:
    collection = ReadyCollection()
    history, sessions, checkpoints = regular_providers(collection)
    recall = memory(collection)
    context = rag(collection)
    await MongoDBIndexSetup.ensure_all(
        history=history,
        sessions=sessions,
        checkpoints=checkpoints,
        memory=recall,
        rag=context,
        wait_for_search_indexes=True,
    )
    creations = collection.database.create_collection.await_count
    await MongoDBIndexSetup.validate_all(
        history=history,
        sessions=sessions,
        checkpoints=checkpoints,
        memory=recall,
        rag=context,
    )
    assert collection.database.create_collection.await_count == creations
    await collection.drop_index("checkpoint_scope_identity")
    with pytest.raises(MongoDBIndexMissingError, match="checkpoint_scope_identity"):
        await MongoDBIndexSetup.validate_all(
            history=history,
            sessions=sessions,
            checkpoints=checkpoints,
            memory=recall,
            rag=context,
        )


async def test_memory_can_store_during_build_and_warns_only_on_empty_search(
    caplog: pytest.LogCaptureFixture,
) -> None:
    class MemoryCollection(BuildingCollection):
        def __init__(self) -> None:
            super().__init__()
            self.insert_many = AsyncMock()
            self.insert_many.return_value.inserted_ids = ["memory"]
            self.documents: list[dict[str, Any]] = []

        async def aggregate(self, pipeline: list[dict[str, Any]]) -> Cursor:
            return Cursor(self.documents)

    collection = MemoryCollection()
    provider = memory(collection, auto_create_indexes=True)
    assert await provider.store([]) == 0
    assert not collection.created
    assert await provider.store([Message("user", ["blue"])]) == 1
    assert collection.search_indexes[0]["status"] == "BUILDING"
    assert collection.search_index_reads == 1
    collection.documents = [{"role": "user", "content": "blue"}]
    assert [message.text for message in await provider.search("blue")] == ["blue"]
    assert collection.search_index_reads == 1
    assert "still building" not in caplog.text

    collection.documents = []
    assert await provider.search("one") == []
    assert await provider.search("two") == []
    assert caplog.text.count(f"Index '{provider.index_name}' is still building") == 1
    assert len(collection.created) == 1
    collection.search_indexes[0]["status"] = "FAILED"
    with pytest.raises(MongoDBIndexFailedError):
        await provider.search("three")


async def test_hybrid_submits_both_builds_and_requires_readiness_before_querying() -> None:
    collection = BuildingCollection()
    provider = rag(collection, auto_create_indexes=True)
    with pytest.raises(MongoDBIndexNotReadyError, match="knowledge_vector"):
        await provider.search("query")
    assert len(collection.created) == 2
    collection.search_indexes[0].update(status="READY", queryable=True)
    with pytest.raises(MongoDBIndexNotReadyError, match="knowledge_search"):
        await provider.search("query")
    assert len(collection.created) == 2


@pytest.mark.parametrize("use_memory", [True, False])
@pytest.mark.parametrize(
    ("failure", "expected"),
    [
        (NetworkTimeout("network timeout"), MongoDBTimeoutError),
        (ConnectionFailure("disconnected"), MongoDBTransientRetrievalError),
        (OperationFailure("shutdown", code=91), MongoDBTransientRetrievalError),
    ],
)
async def test_runtime_inspection_failure_preserves_direct_error_and_hooks_fail_open(
    use_memory: bool, failure: PyMongoError, expected: type[Exception]
) -> None:
    class OfflineCollection(Collection):
        async def aggregate(self, pipeline: list[dict[str, Any]]) -> Cursor:
            return Cursor([])

        async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
            raise failure

    collection = OfflineCollection()
    provider = memory(collection) if use_memory else rag(collection)
    with pytest.raises(expected) as error:
        await provider.search("query")
    assert error.value.__cause__ is failure
    context = SessionContext(input_messages=[Message("user", ["query"])])
    await provider.before_run(agent=object(), session=object(), context=context, state={})
    assert context.context_messages == {}


class DelayedCollection(BuildingCollection):
    visible = False

    async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
        if not self.visible:
            return Cursor([])
        return await super().list_search_indexes(name=name)


def auto_rag(collection: Collection, mode: MongoDBSearchMode) -> MongoDBRAGProvider:
    vector = mode is not MongoDBSearchMode.FULL_TEXT
    return MongoDBRAGProvider(
        MongoDBRAGProviderOptions(
            mode=mode,
            auto_create_indexes=True,
            filter=EqualFilter("tenant", "tenant-a"),
            vector_dimensions=3 if vector else None,
            vector_index_name="vector" if vector else None,
            search_index_name="text" if mode is not MongoDBSearchMode.VECTOR_ANN else None,
        ),
        embedding_generator=Embeddings() if vector else None,
        collection=cast(Any, collection),
    )


@pytest.mark.parametrize("mode", [MongoDBSearchMode.VECTOR_ANN, MongoDBSearchMode.FULL_TEXT])
async def test_auto_setup_validates_first_call_filters_during_delayed_visibility(
    mode: MongoDBSearchMode, caplog: pytest.LogCaptureFixture
) -> None:
    collection = DelayedCollection()
    provider = auto_rag(collection, mode)
    options = MongoDBRAGSearchOptions(filter=EqualFilter("category", "books"))
    assert await provider.search("first", options=options) == []
    assert await provider.search("again", options=options) == []
    assert caplog.text.count("is still building") == 1
    with pytest.raises(MongoDBIndexMissingError):
        await provider.validate_indexes(require_ready=False)
    with pytest.raises(MongoDBIndexMismatchError, match="region"):
        await provider.search(
            "other", options=MongoDBRAGSearchOptions(filter=EqualFilter("region", "us"))
        )
    collection.visible = True
    collection.search_indexes[0].update(status="READY", queryable=True)
    assert await provider.search("visible", options=options) == []
    assert len(collection.created) == 1
    assert not collection.updated
    collection.search_indexes.clear()
    with pytest.raises(MongoDBIndexMissingError):
        await provider.search("dropped", options=options)


async def test_auto_setup_visibility_window_expires_without_polling() -> None:
    collection = DelayedCollection()
    provider = auto_rag(collection, MongoDBSearchMode.VECTOR_ANN)
    with patch("agent_framework_mongodb.rag.provider.time") as clock:
        clock.monotonic.return_value = 100.0
        assert await provider.search("first") == []
        clock.monotonic.return_value = 111.0
        with pytest.raises(MongoDBIndexMissingError):
            await provider.search("still missing")
    assert len(collection.created) == 1


async def test_hybrid_retry_validates_and_reuses_pending_vector_index() -> None:
    class InterruptedCollection(DelayedCollection):
        fail_once = True

        async def create_search_index(self, model: Any) -> str:
            if model.document["name"] == "text" and self.fail_once:
                self.fail_once = False
                raise NetworkTimeout("text setup interrupted")
            return await super().create_search_index(model)

    collection = InterruptedCollection()
    provider = auto_rag(collection, MongoDBSearchMode.HYBRID_RRF)
    options = MongoDBRAGSearchOptions(filter=EqualFilter("category", "books"))
    with pytest.raises(MongoDBTimeoutError):
        await provider.search("first", options=options)
    with pytest.raises(MongoDBIndexMismatchError, match="region"):
        await provider.search(
            "other", options=MongoDBRAGSearchOptions(filter=EqualFilter("region", "us"))
        )
    assert [model.document["name"] for model in collection.created] == ["vector"]
    with pytest.raises(MongoDBIndexNotReadyError, match="vector"):
        await provider.search("retry", options=options)
    assert [model.document["name"] for model in collection.created] == ["vector", "text"]


async def test_hybrid_submits_both_effective_definitions_before_indexes_are_visible() -> None:
    collection = DelayedCollection()
    provider = auto_rag(collection, MongoDBSearchMode.HYBRID_RRF)
    options = MongoDBRAGSearchOptions(filter=EqualFilter("category", "books"))
    with pytest.raises(MongoDBIndexNotReadyError, match="vector"):
        await provider.search("first", options=options)
    vector, search = collection.search_indexes
    fields = vector["latestDefinition"]["fields"]
    assert {field["path"] for field in fields if field["type"] == "filter"} == {
        "tenant",
        "category",
    }
    mappings = search["latestDefinition"]["mappings"]["fields"]
    assert {"tenant", "category"} <= mappings.keys()
    collection.visible = True
    vector.update(status="READY", queryable=True)
    with pytest.raises(MongoDBIndexNotReadyError, match="text"):
        await provider.search("second", options=options)


@pytest.mark.parametrize(
    ("failure", "diagnostic"),
    [
        (
            DuplicateKeyError(
                "E11000 duplicate key",
                code=11000,
                details={
                    "errmsg": 'E11000 duplicate key error dup key: {user: "secret-user"}',
                    "keyValue": {"user": "secret-user"},
                },
            ),
            "DuplicateKey (code 11000)",
        ),
        (
            OperationFailure(
                "secret command",
                code=99999,
                details={"codeName": "secret-name", "errmsg": "secret filter"},
            ),
            "MongoDB code 99999",
        ),
        (ConnectionFailure("mongodb://secret-host"), "No MongoDB error code available"),
    ],
)
async def test_regular_index_creation_exposes_only_safe_diagnostics(
    failure: PyMongoError, diagnostic: str, caplog: pytest.LogCaptureFixture
) -> None:
    class RejectedCollection(Collection):
        async def create_index(self, keys: Any, **kwargs: Any) -> str:
            raise failure

    provider = MongoDBHistoryProvider(
        cast(Any, RejectedCollection()),
        options=MongoDBHistoryProviderOptions(tenant_id="secret-tenant", session_id="session"),
    )
    with pytest.raises(MongoDBIndexFailedError) as error:
        await provider.ensure_indexes()
    assert error.value.__cause__ is failure
    assert "history_scoped_message_unique" in str(error.value)
    assert diagnostic in str(error.value)
    assert "secret" not in repr(error.value)
    assert "secret" not in caplog.text


@pytest.mark.parametrize("use_memory", [True, False])
@pytest.mark.parametrize(
    "stage", ["create_collection", "list_search_indexes", "create_search_index"]
)
@pytest.mark.parametrize(
    ("failure", "expected"),
    [
        (NetworkTimeout("timeout"), MongoDBTimeoutError),
        (ConnectionFailure("offline"), MongoDBTransientRetrievalError),
        (OperationFailure("shutdown", code=91), MongoDBTransientRetrievalError),
    ],
)
async def test_automatic_setup_retrieval_fails_open_and_retries(
    use_memory: bool, stage: str, failure: PyMongoError, expected: type[Exception]
) -> None:
    collection = ReadyCollection()
    provider = (
        memory(collection, auto_create_indexes=True)
        if use_memory
        else MongoDBRAGContextProvider(auto_rag(collection, MongoDBSearchMode.FULL_TEXT))
    )
    target = collection.database if stage == "create_collection" else collection
    with patch.object(target, stage, AsyncMock(side_effect=failure)):
        with pytest.raises(expected) as error:
            await provider.search("query")
        assert error.value.__cause__ is failure
        context = SessionContext(input_messages=[Message("user", ["query"])])
        await provider.before_run(agent=object(), session=object(), context=context, state={})
        assert context.context_messages == {}
    assert await provider.search("retry") == []
    assert len(collection.created) == 1


@pytest.mark.parametrize(
    "stage", ["create_collection", "list_search_indexes", "create_search_index"]
)
@pytest.mark.parametrize(
    ("failure", "expected"),
    [
        (NetworkTimeout("timeout"), MongoDBTimeoutError),
        (ConnectionFailure("offline"), MongoDBTransientPersistenceError),
        (OperationFailure("shutdown", code=91), MongoDBTransientPersistenceError),
    ],
)
async def test_automatic_setup_write_respects_persistence_fail_fast(
    stage: str, failure: PyMongoError, expected: type[Exception]
) -> None:
    collection = ReadyCollection()
    provider = memory(collection, auto_create_indexes=True)
    messages = [Message("user", ["query"])]
    context = SessionContext(session_id="session", input_messages=messages)
    cast(Any, context)._response = AgentResponse(messages=[Message("assistant", ["answer"])])
    target = collection.database if stage == "create_collection" else collection
    with patch.object(target, stage, AsyncMock(side_effect=failure)):
        with pytest.raises(expected) as error:
            await provider.store(messages)
        assert error.value.__cause__ is failure
        await provider.after_run(agent=object(), session=object(), context=context, state={})
        provider.persistence_fail_fast = True
        with pytest.raises(expected) as strict:
            await provider.after_run(agent=object(), session=object(), context=context, state={})
        assert strict.value.__cause__ is failure
    assert await provider.search("retry") == []
    assert len(collection.created) == 1


@pytest.mark.parametrize(
    ("code", "expected"),
    [
        (13, MongoDBAuthorizationError),
        (18, MongoDBAuthorizationError),
        (59, MongoDBCapabilityError),
    ],
)
async def test_index_reads_preserve_authorization_and_capability_errors(
    code: int, expected: type[Exception]
) -> None:
    failure = OperationFailure("secret command", code=code, details={"errmsg": "secret filter"})

    class RejectedReads(Collection):
        async def list_search_indexes(self, *, name: str | None = None) -> Cursor:
            raise failure

        async def list_indexes(self) -> Cursor:
            raise failure

        async def aggregate(self, pipeline: list[dict[str, Any]]) -> Cursor:
            return Cursor([])

    collection = RejectedReads()
    history, sessions, checkpoints = regular_providers(collection)
    recall = memory(collection)
    direct = rag(collection).provider
    for read in (
        lambda: direct.search("query"),
        lambda: recall.search("query"),
        direct.validate_search_index,
        direct.list_search_indexes,
        direct.list_vector_search_indexes,
        history.validate_indexes,
        sessions.validate_indexes,
        checkpoints.validate_indexes,
        recall.validate_regular_indexes,
    ):
        with pytest.raises(expected) as error:
            await read()
        assert error.value.__cause__ is failure
        assert "secret" not in str(error.value)
    collection.database.create_collection.assert_not_awaited()
