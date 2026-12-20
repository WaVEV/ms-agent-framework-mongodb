"""Shared explicit MongoDB Vector Search index lifecycle mechanics."""

from __future__ import annotations

import asyncio
import time
from collections.abc import Awaitable, Mapping
from contextlib import suppress
from dataclasses import dataclass
from typing import Any, Protocol, TypeVar, cast

from pymongo.errors import PyMongoError
from pymongo.operations import SearchIndexModel

from ..errors import (
    MongoDBConfigurationError,
    MongoDBIndexFailedError,
    MongoDBIndexMismatchError,
    MongoDBIndexMissingError,
    MongoDBIndexNotReadyError,
    MongoDBTimeoutError,
)
from ..indexing import (
    MongoDBIndexResult,
    MongoDBIndexState,
    MongoDBRegularIndexDefinition,
    MongoDBSearchIndexDefinition,
    MongoDBVectorIndexDefinition,
)
from .error_handling import (
    translate_index_error,
    translate_regular_index_creation_error,
)
from .observability import instrument
from .provisioning import CollectionNamespace, ensure_collection


class _Cursor(Protocol):
    async def to_list(self, *, length: int | None) -> list[dict[str, Any]]: ...


class _SearchIndexCollection(CollectionNamespace, Protocol):
    async def list_search_indexes(self, *, name: str | None = None) -> _Cursor: ...

    async def create_search_index(self, model: SearchIndexModel) -> str: ...

    async def update_search_index(self, name: str, definition: Mapping[str, Any]) -> None: ...

    async def drop_search_index(self, name: str) -> None: ...


class _RegularIndexCollection(CollectionNamespace, Protocol):
    async def list_indexes(self) -> _Cursor: ...

    async def create_index(self, keys: list[tuple[str, int]], **kwargs: Any) -> str: ...

    async def drop_index(self, name: str) -> None: ...


_T = TypeVar("_T")


class _IndexPollingTimeout(Exception):
    pass


async def _await_before_deadline(awaitable: Awaitable[_T], deadline: float) -> _T:
    """Await one polling request without asyncio.wait_for cancellation races."""
    remaining = deadline - time.monotonic()
    if remaining <= 0:
        raise _IndexPollingTimeout
    task = asyncio.ensure_future(awaitable)
    try:
        done, _ = await asyncio.wait({task}, timeout=remaining)
    except asyncio.CancelledError as parent_cancellation:
        task.cancel()
        try:
            await task
        except BaseException:
            pass
        raise parent_cancellation
    if task not in done:
        task.cancel()
        with suppress(asyncio.CancelledError, asyncio.TimeoutError):
            await task
        raise _IndexPollingTimeout
    try:
        return task.result()
    except TimeoutError as exc:
        raise _IndexPollingTimeout from exc


def _polling_timeout(
    *, label: str, name: str, previous_state: MongoDBIndexState
) -> MongoDBIndexNotReadyError:
    return MongoDBIndexNotReadyError(
        f"{label} index '{name}' was not queryable before timeout; last state: TIMEOUT "
        f"(previous: {previous_state.name}); remediation: inspect the definition and "
        "explicitly update or recreate it."
    )


@dataclass(frozen=True, slots=True)
class VectorIndexDefinition:
    """Expected Vector Search index properties."""

    name: str
    path: str
    dimensions: int | None
    similarity: str
    filter_paths: tuple[str, ...] = ()
    automated_embedding_model: str | None = None

    def document(self) -> dict[str, Any]:
        field: dict[str, object] = {"path": self.path, "similarity": self.similarity}
        if self.automated_embedding_model is None:
            field.update(type="vector", numDimensions=self.dimensions)
        else:
            field.update(type="autoEmbed", modality="text", model=self.automated_embedding_model)
        return {
            "fields": [field, *[{"type": "filter", "path": path} for path in self.filter_paths]]
        }


class VectorIndexManager:
    """Inspect, validate, and explicitly provision one Vector Search index."""

    def __init__(
        self,
        collection: _SearchIndexCollection,
        expected: VectorIndexDefinition,
    ) -> None:
        self._collection = collection
        self.expected = expected

    @property
    def definition(self) -> MongoDBVectorIndexDefinition:
        """Return the immutable public expected definition."""
        return MongoDBVectorIndexDefinition(
            name=self.expected.name,
            path=self.expected.path,
            dimensions=self.expected.dimensions,
            similarity=self.expected.similarity,
            filter_paths=self.expected.filter_paths,
            automated_embedding_model=self.expected.automated_embedding_model,
        )

    @instrument("indexing", "list")
    async def list(self) -> tuple[MongoDBIndexResult, ...]:
        """List Vector Search indexes without mutation."""
        try:
            cursor = await self._collection.list_search_indexes()
            documents = await cursor.to_list(length=None)
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, "list Search indexes", inspecting=True) from exc
        return tuple(
            _vector_result(document, self.definition)
            for document in documents
            if _search_index_type(document) == "vectorSearch"
        )

    async def inspect_result(self) -> MongoDBIndexResult:
        """Inspect the configured index, representing absence as MISSING."""
        inspected = await self.inspect()
        return _vector_result(inspected, self.definition)

    async def validate_result(self, *, require_ready: bool = True) -> MongoDBIndexResult:
        """Validate and return the redacted immutable state."""
        return self.validate_inspected_result(await self.inspect(), require_ready=require_ready)

    @instrument("indexing", "ensure_index")
    async def create(self) -> MongoDBIndexResult:
        """Explicitly submit index creation without reporting command acceptance as ready."""
        await ensure_collection(self._collection)
        try:
            await self._collection.create_search_index(
                SearchIndexModel(
                    definition=self.expected.document(),
                    name=self.expected.name,
                    type="vectorSearch",
                )
            )
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, f"create index '{self.expected.name}'") from exc
        return MongoDBIndexResult(self.definition, MongoDBIndexState.BUILDING, "ACCEPTED", False)

    @instrument("indexing", "ensure_index")
    async def update(self) -> MongoDBIndexResult:
        """Explicitly submit an update to the expected definition."""
        try:
            await self._collection.update_search_index(self.expected.name, self.expected.document())
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, f"update index '{self.expected.name}'") from exc
        return MongoDBIndexResult(self.definition, MongoDBIndexState.BUILDING, "ACCEPTED", False)

    @instrument("indexing", "delete")
    async def drop(self) -> None:
        """Explicitly drop the configured index."""
        try:
            await self._collection.drop_search_index(self.expected.name)
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, f"drop index '{self.expected.name}'") from exc

    @instrument("indexing", "validate_index")
    async def inspect(self) -> Mapping[str, Any] | None:
        try:
            cursor = await self._collection.list_search_indexes(name=self.expected.name)
            documents = await cursor.to_list(length=1)
        except asyncio.CancelledError:
            raise
        except TimeoutError as exc:
            raise MongoDBTimeoutError(
                f"Vector Search index '{self.expected.name}' inspection timed out."
            ) from exc
        except PyMongoError as exc:
            raise translate_index_error(
                exc, f"inspect index '{self.expected.name}'", inspecting=True
            ) from exc
        return documents[0] if documents else None

    def validate_inspected_result(
        self, inspected: Mapping[str, Any] | None, *, require_ready: bool
    ) -> MongoDBIndexResult:
        if inspected is None:
            raise MongoDBIndexMissingError(
                f"Vector Search index '{self.expected.name}' does not exist; create it explicitly."
            )
        self._validate_inspected(inspected, require_ready=require_ready)
        return _vector_result(inspected, self.definition)

    def _validate_inspected(
        self,
        inspected: Mapping[str, Any],
        *,
        require_ready: bool,
    ) -> None:
        status = self._raise_if_failed(inspected)
        self._validate_definition(inspected)
        if require_ready and (status != "READY" or inspected.get("queryable") is not True):
            raise MongoDBIndexNotReadyError(
                f"Vector Search index '{self.expected.name}' is not READY and queryable."
            )

    def _raise_if_failed(self, inspected: Mapping[str, Any]) -> object:
        raw_status = inspected.get("status")
        status = raw_status.upper() if isinstance(raw_status, str) else raw_status
        if status == "FAILED":
            raise MongoDBIndexFailedError(
                f"Vector Search index '{self.expected.name}' is FAILED; remediation: "
                "inspect the deployment index error, then explicitly update, drop, or recreate "
                "the index definition."
            )
        return status

    async def ensure(
        self,
        *,
        wait_until_ready: bool,
        timeout: float,
        poll_interval: float,
        update_existing: bool = True,
    ) -> Mapping[str, Any] | None:
        await ensure_collection(self._collection)
        inspected = await self.inspect()
        definition = self.expected.document()
        mutated = False
        try:
            if inspected is None:
                await self._collection.create_search_index(
                    SearchIndexModel(
                        definition=definition,
                        name=self.expected.name,
                        type="vectorSearch",
                    )
                )
                mutated = True
            else:
                self._raise_if_failed(inspected)
                try:
                    self._validate_definition(inspected)
                except MongoDBIndexMismatchError as exc:
                    other_type = (
                        "autoEmbed" if self.expected.automated_embedding_model is None else "vector"
                    )
                    raw_definition = inspected.get("latestDefinition", inspected.get("definition"))
                    fields = _vector_index_fields(raw_definition)
                    if any(field.get("type") == other_type for field in fields):
                        raise MongoDBIndexMismatchError(
                            f"Vector Search index '{self.expected.name}' uses another embedding "
                            "mode. Use a different index name for this mode."
                        ) from exc
                    if not update_existing:
                        raise
                    await self._collection.update_search_index(self.expected.name, definition)
                    mutated = True
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, f"ensure index '{self.expected.name}'") from exc
        if mutated and not wait_until_ready:
            return _accepted_document(
                name=self.expected.name,
                index_type="vectorSearch",
                definition=definition,
            )
        if not wait_until_ready:
            assert inspected is not None
            self._validate_inspected(inspected, require_ready=False)
            return inspected
        return await self.wait_until_ready(timeout=timeout, poll_interval=poll_interval)

    async def ensure_result(
        self,
        *,
        wait_until_ready: bool,
        timeout: float,
        poll_interval: float,
    ) -> MongoDBIndexResult:
        inspected = await self.ensure(
            wait_until_ready=wait_until_ready,
            timeout=timeout,
            poll_interval=poll_interval,
        )
        return _vector_result(inspected, self.definition)

    async def wait_until_ready(
        self,
        *,
        timeout: float,
        poll_interval: float,
    ) -> Mapping[str, Any]:
        if timeout <= 0 or poll_interval <= 0:
            raise MongoDBConfigurationError("timeout and poll_interval must be positive.")
        deadline = time.monotonic() + timeout
        last_state = MongoDBIndexState.MISSING
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise _polling_timeout(
                    label="Vector Search",
                    name=self.expected.name,
                    previous_state=last_state,
                )
            try:
                inspected = await _await_before_deadline(self.inspect(), deadline)
            except (_IndexPollingTimeout, MongoDBTimeoutError) as exc:
                raise _polling_timeout(
                    label="Vector Search",
                    name=self.expected.name,
                    previous_state=last_state,
                ) from exc
            if inspected is None:
                last_state = MongoDBIndexState.MISSING
            else:
                last_state = _state(inspected)[0]
                try:
                    self._validate_inspected(inspected, require_ready=True)
                    return inspected
                except (MongoDBIndexMismatchError, MongoDBIndexNotReadyError):
                    pass
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise _polling_timeout(
                    label="Vector Search",
                    name=self.expected.name,
                    previous_state=last_state,
                )
            await asyncio.sleep(min(poll_interval, remaining))

    async def wait_result(self, *, timeout: float, poll_interval: float) -> MongoDBIndexResult:
        inspected = await self.wait_until_ready(timeout=timeout, poll_interval=poll_interval)
        return _vector_result(inspected, self.definition)

    def _validate_definition(self, inspected: Mapping[str, Any]) -> None:
        if inspected.get("name") != self.expected.name:
            raise MongoDBIndexMismatchError(
                f"Vector Search index '{self.expected.name}' has the wrong index name."
            )
        if _search_index_type(inspected) != "vectorSearch":
            raise MongoDBIndexMismatchError(
                f"Vector Search index '{self.expected.name}' has the wrong index type."
            )
        raw_definition = inspected.get("latestDefinition", inspected.get("definition"))
        fields = _vector_index_fields(raw_definition)
        if not fields:
            if not isinstance(raw_definition, Mapping):
                raise MongoDBIndexMismatchError(
                    f"Vector Search index '{self.expected.name}' has no inspectable definition."
                )
            raise MongoDBIndexMismatchError(
                f"Vector Search index '{self.expected.name}' has no fields definition."
            )
        model = self.expected.automated_embedding_model
        if model is None:
            vector = next((field for field in fields if field.get("type") == "vector"), None)
        else:
            vector = next(
                (
                    field
                    for field in fields
                    if field.get("type") == "autoEmbed" and field.get("path") == self.expected.path
                ),
                None,
            )
        if vector is None or vector.get("path") != self.expected.path:
            raise MongoDBIndexMismatchError(
                f"Vector Search index '{self.expected.name}' has the wrong vector path."
            )
        if model is not None and (vector.get("model") != model or vector.get("modality") != "text"):
            raise MongoDBIndexMismatchError(
                f"Vector Search index '{self.expected.name}' has the wrong automated embedding "
                "model or modality."
            )
        if model is None and vector.get("numDimensions") != self.expected.dimensions:
            raise MongoDBIndexMismatchError(
                f"Vector Search index '{self.expected.name}' has the wrong dimensions."
            )
        similarity = _vector_similarity(inspected, vector)
        if similarity != self.expected.similarity:
            raise MongoDBIndexMismatchError(
                f"Vector Search index '{self.expected.name}' has the wrong similarity."
            )
        actual_filters = {
            str(field.get("path")) for field in fields if field.get("type") == "filter"
        }
        missing = set(self.expected.filter_paths) - actual_filters
        if missing:
            raise MongoDBIndexMismatchError(
                f"Vector Search index '{self.expected.name}' is missing required filter paths: "
                f"{', '.join(sorted(missing))}."
            )


@dataclass(frozen=True, slots=True)
class SearchIndexDefinition:
    """Expected application-owned MongoDB Search index properties."""

    name: str
    text_paths: tuple[str, ...]
    analyzer: str
    filter_fields: tuple[tuple[str, str], ...] = ()

    def document(self) -> dict[str, Any]:
        fields: dict[str, object] = {}
        for path in self.text_paths:
            _set_search_mapping(
                fields,
                path,
                {
                    "type": "string",
                    "analyzer": self.analyzer,
                    "searchAnalyzer": self.analyzer,
                },
            )
        for path, field_type in self.filter_fields:
            _set_search_mapping(fields, path, {"type": field_type})
        return {"mappings": {"dynamic": True, "fields": fields}}


class SearchIndexManager:
    """Inspect, validate, and explicitly provision one MongoDB Search index."""

    def __init__(
        self,
        collection: _SearchIndexCollection,
        expected: SearchIndexDefinition,
    ) -> None:
        self._collection = collection
        self.expected = expected

    @property
    def definition(self) -> MongoDBSearchIndexDefinition:
        """Return the immutable public expected definition."""
        return MongoDBSearchIndexDefinition(
            name=self.expected.name,
            text_paths=self.expected.text_paths,
            analyzer=self.expected.analyzer,
            filter_fields=self.expected.filter_fields,
            search_analyzer=self.expected.analyzer,
        )

    @instrument("indexing", "list")
    async def list(self) -> tuple[MongoDBIndexResult, ...]:
        """List MongoDB Search indexes without mutation."""
        try:
            cursor = await self._collection.list_search_indexes()
            documents = await cursor.to_list(length=None)
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, "list Search indexes", inspecting=True) from exc
        return tuple(
            _search_result(document, self.definition)
            for document in documents
            if _search_index_type(document) == "search"
        )

    async def inspect_result(self) -> MongoDBIndexResult:
        inspected = await self.inspect()
        return _search_result(inspected, self.definition)

    async def validate_result(self, *, require_ready: bool = True) -> MongoDBIndexResult:
        return self.validate_inspected_result(await self.inspect(), require_ready=require_ready)

    @instrument("indexing", "ensure_index")
    async def create(self) -> MongoDBIndexResult:
        await ensure_collection(self._collection)
        try:
            await self._collection.create_search_index(
                SearchIndexModel(definition=self.expected.document(), name=self.expected.name)
            )
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, f"create index '{self.expected.name}'") from exc
        return MongoDBIndexResult(self.definition, MongoDBIndexState.BUILDING, "ACCEPTED", False)

    @instrument("indexing", "ensure_index")
    async def update(self) -> MongoDBIndexResult:
        try:
            await self._collection.update_search_index(self.expected.name, self.expected.document())
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, f"update index '{self.expected.name}'") from exc
        return MongoDBIndexResult(self.definition, MongoDBIndexState.BUILDING, "ACCEPTED", False)

    @instrument("indexing", "delete")
    async def drop(self) -> None:
        try:
            await self._collection.drop_search_index(self.expected.name)
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, f"drop index '{self.expected.name}'") from exc

    @instrument("indexing", "validate_index")
    async def inspect(self) -> Mapping[str, Any] | None:
        try:
            cursor = await self._collection.list_search_indexes(name=self.expected.name)
            documents = await cursor.to_list(length=1)
        except asyncio.CancelledError:
            raise
        except TimeoutError as exc:
            raise MongoDBTimeoutError(
                f"MongoDB Search index '{self.expected.name}' inspection timed out."
            ) from exc
        except PyMongoError as exc:
            raise translate_index_error(
                exc, f"inspect index '{self.expected.name}'", inspecting=True
            ) from exc
        return documents[0] if documents else None

    def validate_inspected_result(
        self, inspected: Mapping[str, Any] | None, *, require_ready: bool
    ) -> MongoDBIndexResult:
        if inspected is None:
            raise MongoDBIndexMissingError(
                f"MongoDB Search index '{self.expected.name}' does not exist; create it explicitly."
            )
        self._validate_inspected(inspected, require_ready=require_ready)
        return _search_result(inspected, self.definition)

    def _validate_inspected(
        self,
        inspected: Mapping[str, Any],
        *,
        require_ready: bool,
    ) -> None:
        status = self._raise_if_failed(inspected)
        self._validate_definition(inspected)
        if require_ready and (status != "READY" or inspected.get("queryable") is not True):
            raise MongoDBIndexNotReadyError(
                f"MongoDB Search index '{self.expected.name}' is not READY and queryable."
            )

    def _raise_if_failed(self, inspected: Mapping[str, Any]) -> object:
        raw_status = inspected.get("status")
        status = raw_status.upper() if isinstance(raw_status, str) else raw_status
        if status == "FAILED":
            raise MongoDBIndexFailedError(
                f"MongoDB Search index '{self.expected.name}' is FAILED; remediation: "
                "inspect the deployment index error, then explicitly update, drop, or recreate "
                "the index definition."
            )
        return status

    async def ensure(
        self,
        *,
        wait_until_ready: bool,
        timeout: float,
        poll_interval: float,
        update_existing: bool = True,
    ) -> Mapping[str, Any] | None:
        await ensure_collection(self._collection)
        inspected = await self.inspect()
        definition = self.expected.document()
        mutated = False
        try:
            if inspected is None:
                await self._collection.create_search_index(
                    SearchIndexModel(definition=definition, name=self.expected.name)
                )
                mutated = True
            else:
                self._raise_if_failed(inspected)
                try:
                    self._validate_definition(inspected)
                except MongoDBIndexMismatchError:
                    if not update_existing:
                        raise
                    await self._collection.update_search_index(self.expected.name, definition)
                    mutated = True
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, f"ensure index '{self.expected.name}'") from exc
        if mutated and not wait_until_ready:
            return _accepted_document(
                name=self.expected.name,
                index_type="search",
                definition=definition,
            )
        if not wait_until_ready:
            assert inspected is not None
            self._validate_inspected(inspected, require_ready=False)
            return inspected
        return await self.wait_until_ready(timeout=timeout, poll_interval=poll_interval)

    async def ensure_result(
        self,
        *,
        wait_until_ready: bool,
        timeout: float,
        poll_interval: float,
    ) -> MongoDBIndexResult:
        inspected = await self.ensure(
            wait_until_ready=wait_until_ready,
            timeout=timeout,
            poll_interval=poll_interval,
        )
        return _search_result(inspected, self.definition)

    async def wait_until_ready(
        self,
        *,
        timeout: float,
        poll_interval: float,
    ) -> Mapping[str, Any]:
        if timeout <= 0 or poll_interval <= 0:
            raise MongoDBConfigurationError("timeout and poll_interval must be positive.")
        deadline = time.monotonic() + timeout
        last_state = MongoDBIndexState.MISSING
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise _polling_timeout(
                    label="MongoDB Search",
                    name=self.expected.name,
                    previous_state=last_state,
                )
            try:
                inspected = await _await_before_deadline(self.inspect(), deadline)
            except (_IndexPollingTimeout, MongoDBTimeoutError) as exc:
                raise _polling_timeout(
                    label="MongoDB Search",
                    name=self.expected.name,
                    previous_state=last_state,
                ) from exc
            if inspected is None:
                last_state = MongoDBIndexState.MISSING
            else:
                last_state = _state(inspected)[0]
                try:
                    self._validate_inspected(inspected, require_ready=True)
                    return inspected
                except (MongoDBIndexMismatchError, MongoDBIndexNotReadyError):
                    pass
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise _polling_timeout(
                    label="MongoDB Search",
                    name=self.expected.name,
                    previous_state=last_state,
                )
            await asyncio.sleep(min(poll_interval, remaining))

    async def wait_result(self, *, timeout: float, poll_interval: float) -> MongoDBIndexResult:
        inspected = await self.wait_until_ready(timeout=timeout, poll_interval=poll_interval)
        return _search_result(inspected, self.definition)

    def _validate_definition(self, inspected: Mapping[str, Any]) -> None:
        if inspected.get("name") != self.expected.name:
            raise MongoDBIndexMismatchError(
                f"MongoDB Search index '{self.expected.name}' has the wrong index name."
            )
        if _search_index_type(inspected) != "search":
            raise MongoDBIndexMismatchError(
                f"MongoDB Search index '{self.expected.name}' has the wrong index type."
            )
        raw_definition = inspected.get("latestDefinition", inspected.get("definition"))
        if not isinstance(raw_definition, Mapping):
            raise MongoDBIndexMismatchError(
                f"MongoDB Search index '{self.expected.name}' has no inspectable definition."
            )
        mappings = cast(Mapping[str, object], raw_definition).get("mappings")
        if not isinstance(mappings, Mapping):
            raise MongoDBIndexMismatchError(
                f"MongoDB Search index '{self.expected.name}' has no mappings definition."
            )
        typed_mappings = cast(Mapping[str, object], mappings)
        if typed_mappings.get("dynamic", True) is not True:
            raise MongoDBIndexMismatchError(
                f"MongoDB Search index '{self.expected.name}' has the wrong dynamic mapping mode."
            )
        fields = typed_mappings.get("fields")
        if not isinstance(fields, Mapping):
            raise MongoDBIndexMismatchError(
                f"MongoDB Search index '{self.expected.name}' has no fields definition."
            )
        typed_fields = cast(Mapping[str, object], fields)
        for path in self.expected.text_paths:
            mappings_for_path = _search_mappings_for_path(typed_fields, path)
            string_mappings = tuple(
                mapping for mapping in mappings_for_path if mapping.get("type") == "string"
            )
            if not string_mappings:
                raise MongoDBIndexMismatchError(
                    f"MongoDB Search index '{self.expected.name}' is missing text path '{path}'."
                )
            matching_analyzer = tuple(
                mapping
                for mapping in string_mappings
                if mapping.get("analyzer") == self.expected.analyzer
            )
            if not matching_analyzer:
                raise MongoDBIndexMismatchError(
                    f"MongoDB Search index '{self.expected.name}' has the wrong analyzer "
                    f"for text path '{path}'."
                )
            if not any(
                mapping.get("searchAnalyzer", mapping.get("analyzer")) == self.expected.analyzer
                for mapping in matching_analyzer
            ):
                raise MongoDBIndexMismatchError(
                    f"MongoDB Search index '{self.expected.name}' has the wrong search analyzer "
                    f"for text path '{path}'."
                )
        for path, expected_type in self.expected.filter_fields:
            mappings_for_path = _search_mappings_for_path(typed_fields, path)
            if not any(mapping.get("type") == expected_type for mapping in mappings_for_path):
                raise MongoDBIndexMismatchError(
                    f"MongoDB Search index '{self.expected.name}' is missing required "
                    f"filter path '{path}' with type '{expected_type}'."
                )


def _set_search_mapping(
    fields: dict[str, object],
    path: str,
    mapping: dict[str, object],
) -> None:
    segments = path.split(".")
    current = fields
    for segment in segments[:-1]:
        existing = current.get(segment)
        document_mapping: dict[str, object] | None
        if existing is None:
            document_mapping = {"type": "document", "fields": {}}
            current[segment] = document_mapping
        else:
            mappings = _construction_mappings(existing, path)
            document_mapping = next(
                (candidate for candidate in mappings if candidate.get("type") == "document"),
                None,
            )
            if document_mapping is None:
                document_mapping = {"type": "document", "fields": {}}
                mappings.append(document_mapping)
                current[segment] = _canonical_mapping_value(mappings)
        nested = document_mapping.get("fields")
        if not isinstance(nested, dict):
            raise MongoDBConfigurationError(
                f"Search index path '{path}' conflicts with a non-document mapping."
            )
        current = cast(dict[str, object], nested)
    existing_leaf = current.get(segments[-1])
    if existing_leaf is None:
        current[segments[-1]] = mapping
    else:
        mappings = _construction_mappings(existing_leaf, path)
        if mapping not in mappings:
            mappings.append(mapping)
        current[segments[-1]] = _canonical_mapping_value(mappings)


def _construction_mappings(value: object, path: str) -> list[dict[str, object]]:
    raw_mappings: list[object] = cast(list[object], value) if isinstance(value, list) else [value]
    if not all(isinstance(item, dict) for item in raw_mappings):
        raise MongoDBConfigurationError(
            f"Search index path '{path}' has an invalid scalar/document mapping conflict."
        )
    return [cast(dict[str, object], item) for item in raw_mappings]


def _canonical_mapping_value(mappings: list[dict[str, object]]) -> object:
    order = {
        "string": 0,
        "token": 1,
        "boolean": 2,
        "date": 3,
        "number": 4,
        "document": 5,
        "embeddedDocuments": 6,
    }
    mappings.sort(key=lambda item: order.get(str(item.get("type")), len(order)))
    return mappings[0] if len(mappings) == 1 else mappings


def _search_mappings_for_path(
    fields: Mapping[str, object],
    path: str,
) -> tuple[Mapping[str, object], ...]:
    current = fields
    segments = path.split(".")
    for index, segment in enumerate(segments):
        value = current.get(segment)
        mappings = _search_mapping_sequence(value)
        if index == len(segments) - 1:
            return mappings
        parent_mapping = next(
            (mapping for mapping in mappings if isinstance(mapping.get("fields"), Mapping)),
            None,
        )
        if parent_mapping is None:
            return ()
        nested = parent_mapping.get("fields")
        if not isinstance(nested, Mapping):
            return ()
        current = cast(Mapping[str, object], nested)
    return ()


def _search_mapping_sequence(value: object) -> tuple[Mapping[str, object], ...]:
    if isinstance(value, Mapping):
        return (cast(Mapping[str, object], value),)
    if isinstance(value, list):
        return tuple(
            cast(Mapping[str, object], item)
            for item in cast(list[object], value)
            if isinstance(item, Mapping)
        )
    return ()


def _state(document: Mapping[str, Any] | None) -> tuple[MongoDBIndexState, str | None, bool]:
    if document is None:
        return MongoDBIndexState.MISSING, None, False
    raw_status = document.get("status")
    status = str(raw_status).upper() if raw_status is not None else None
    queryable = document.get("queryable") is True
    if status == "FAILED":
        state = MongoDBIndexState.FAILED
    elif status == "READY" and queryable:
        state = MongoDBIndexState.READY
    elif status == "READY":
        state = MongoDBIndexState.READY_NOT_QUERYABLE
    else:
        state = MongoDBIndexState.BUILDING
    return state, status, queryable


def _accepted_document(
    *, name: str, index_type: str, definition: Mapping[str, Any]
) -> Mapping[str, Any]:
    return {
        "name": name,
        "type": index_type,
        "status": "ACCEPTED",
        "queryable": False,
        "latestDefinition": definition,
    }


def _vector_result(
    document: Mapping[str, Any] | None,
    definition: MongoDBVectorIndexDefinition,
) -> MongoDBIndexResult:
    state, status, queryable = _state(document)
    observed = _observed_vector_definition(document, definition)
    return MongoDBIndexResult(observed, state, status, queryable)


def _search_result(
    document: Mapping[str, Any] | None,
    definition: MongoDBSearchIndexDefinition,
) -> MongoDBIndexResult:
    state, status, queryable = _state(document)
    observed = _observed_search_definition(document, definition)
    return MongoDBIndexResult(observed, state, status, queryable)


def _observed_vector_definition(
    document: Mapping[str, Any] | None,
    fallback: MongoDBVectorIndexDefinition,
) -> MongoDBVectorIndexDefinition:
    if document is None:
        return fallback
    raw_definition = document.get("latestDefinition", document.get("definition"))
    fields = _vector_index_fields(raw_definition)
    vectors = tuple(item for item in fields if item.get("type") in ("vector", "autoEmbed"))
    name = str(document.get("name", fallback.name))
    vector: Mapping[str, object] = vectors[0] if vectors else {}
    if name == fallback.name and fallback.automated_embedding_model is not None:
        vector = next(
            (
                item
                for item in vectors
                if item.get("type") == "autoEmbed" and item.get("path") == fallback.path
            ),
            vector,
        )
    automated = vector.get("type") == "autoEmbed"
    model = vector.get("model")
    dimensions = vector.get("numDimensions")
    return MongoDBVectorIndexDefinition(
        name=name,
        path=str(vector.get("path", "")),
        dimensions=dimensions if isinstance(dimensions, int) else None,
        similarity=str(_vector_similarity(document, vector) or ""),
        automated_embedding_model=model if isinstance(model, str) and automated else None,
        filter_paths=tuple(
            sorted(str(item.get("path")) for item in fields if item.get("type") == "filter")
        ),
    )


def _search_index_type(document: Mapping[str, object]) -> object:
    """Use the reported index type or infer it from the definition if omitted."""
    if "type" in document:
        return document["type"]
    raw_definition = document.get("latestDefinition", document.get("definition"))
    if not isinstance(raw_definition, Mapping):
        return None
    definition = cast(Mapping[str, object], raw_definition)
    if isinstance(definition.get("fields"), list):
        return "vectorSearch"
    if isinstance(definition.get("mappings"), Mapping):
        return "search"
    return None


def _vector_index_fields(definition: object) -> tuple[Mapping[str, object], ...]:
    if not isinstance(definition, Mapping):
        return ()
    fields = cast(Mapping[str, object], definition).get("fields")
    if not isinstance(fields, list):
        return ()
    return tuple(
        cast(Mapping[str, object], field)
        for field in cast(list[object], fields)
        if isinstance(field, Mapping)
    )


def _vector_similarity(index: Mapping[str, object], field: Mapping[str, object]) -> object:
    """Return the similarity reported by the index or implied by an autoEmbed field.

    If the requested definition omits similarity, prefer the effective setting
    for the same index version. Otherwise infer it from the requested quantization.
    """
    if "similarity" in field or field.get("type") != "autoEmbed":
        return field.get("similarity")
    active_similarity = _active_auto_embed_similarity(index, field.get("path"))
    if active_similarity is not None:
        return active_similarity
    quantization = field.get("quantization", "scalar")
    if quantization == "float":
        return "dotProduct"
    if quantization in ("binary", "binaryNoRescore"):
        return "euclidean"
    return "cosine"


def _active_auto_embed_similarity(index: Mapping[str, object], path: object) -> str | None:
    version = index.get("latestDefinitionVersion")
    statuses = index.get("statusDetail")
    if not isinstance(version, Mapping) or not isinstance(statuses, list):
        return None
    for status in cast(list[object], statuses):
        if not isinstance(status, Mapping):
            continue
        active = cast(Mapping[str, object], status).get("mainIndex")
        if not isinstance(active, Mapping):
            continue
        active_index = cast(Mapping[str, object], active)
        if active_index.get("definitionVersion") != version:
            continue
        for field in _vector_index_fields(active_index.get("definition")):
            similarity = field.get("similarity")
            if (
                field.get("type") == "autoEmbed"
                and field.get("path") == path
                and isinstance(similarity, str)
            ):
                return similarity
    return None


def _observed_search_definition(
    document: Mapping[str, Any] | None,
    fallback: MongoDBSearchIndexDefinition,
) -> MongoDBSearchIndexDefinition:
    if document is None:
        return fallback
    raw_definition = document.get("latestDefinition", document.get("definition"))
    raw_mappings = (
        cast(Mapping[str, object], raw_definition).get("mappings")
        if isinstance(raw_definition, Mapping)
        else None
    )
    mappings: Mapping[str, object] = (
        cast(Mapping[str, object], raw_mappings) if isinstance(raw_mappings, Mapping) else {}
    )
    raw_fields = mappings.get("fields")
    fields: Mapping[str, object] = (
        cast(Mapping[str, object], raw_fields) if isinstance(raw_fields, Mapping) else {}
    )
    leaves = tuple(_search_leaf_mappings(fields))
    strings = tuple((path, item) for path, item in leaves if item.get("type") == "string")
    analyzer = next(
        (value for _, item in strings if isinstance((value := item.get("analyzer")), str)),
        "",
    )
    search_analyzer_value = next(
        (value for _, item in strings if isinstance((value := item.get("searchAnalyzer")), str)),
        None,
    )
    search_analyzer = search_analyzer_value if isinstance(search_analyzer_value, str) else None
    return MongoDBSearchIndexDefinition(
        name=str(document.get("name", fallback.name)),
        text_paths=tuple(sorted(path for path, _ in strings)),
        analyzer=analyzer,
        filter_fields=tuple(
            sorted(
                (path, str(item.get("type")))
                for path, item in leaves
                if item.get("type") not in {"string", "document"}
            )
        ),
        search_analyzer=search_analyzer,
        dynamic=mappings.get("dynamic", True) is True,
    )


def _search_leaf_mappings(
    fields: Mapping[str, object], prefix: str = ""
) -> tuple[tuple[str, Mapping[str, object]], ...]:
    leaves: list[tuple[str, Mapping[str, object]]] = []
    for name, value in fields.items():
        path = f"{prefix}.{name}" if prefix else name
        for mapping in _search_mapping_sequence(value):
            nested = mapping.get("fields")
            if isinstance(nested, Mapping):
                leaves.extend(_search_leaf_mappings(cast(Mapping[str, object], nested), path))
            else:
                leaves.append((path, mapping))
    return tuple(leaves)


class RegularIndexManager:
    """Inspect and explicitly provision regular MongoDB indexes."""

    def __init__(
        self,
        collection: _RegularIndexCollection,
        expected: tuple[MongoDBRegularIndexDefinition, ...],
    ) -> None:
        self._collection = collection
        self.expected = expected

    @instrument("indexing", "list")
    async def list(self) -> tuple[MongoDBIndexResult, ...]:
        try:
            cursor = await self._collection.list_indexes()
            documents = await cursor.to_list(length=None)
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, "list regular indexes", inspecting=True) from exc
        return tuple(self._result(document) for document in documents)

    @instrument("indexing", "validate_index")
    async def inspect(self, name: str) -> MongoDBIndexResult:
        listed = await self.list()
        result = next((item for item in listed if item.definition.name == name), None)
        if result is not None:
            return result
        expected = self._expected(name)
        return MongoDBIndexResult(expected, MongoDBIndexState.MISSING, None, False)

    async def validate(self) -> tuple[MongoDBIndexResult, ...]:
        return self._check_existing(await self.list(), require_all=True)

    def _check_existing(
        self, listed: tuple[MongoDBIndexResult, ...], *, require_all: bool
    ) -> tuple[MongoDBIndexResult, ...]:
        by_name = {item.definition.name: item for item in listed}
        validated: list[MongoDBIndexResult] = []
        for expected in self.expected:
            actual = by_name.get(expected.name)
            if actual is None:
                if not require_all:
                    continue
                raise MongoDBIndexMissingError(
                    f"Regular index '{expected.name}' does not exist; create it explicitly."
                )
            if not self._equivalent(actual.definition, expected):
                raise MongoDBIndexMismatchError.for_regular_index(
                    f"Regular index '{expected.name}' does not match the expected definition"
                )
            validated.append(actual)
        return tuple(validated)

    @instrument("indexing", "ensure_index")
    async def create(self) -> tuple[MongoDBIndexResult, ...]:
        return await self.ensure()

    async def _create_named(self, name: str) -> None:
        definition = self._expected(name)
        kwargs: dict[str, Any] = {"name": definition.name}
        if definition.unique:
            kwargs["unique"] = True
        if definition.sparse:
            kwargs["sparse"] = True
        if definition.partial_filter_expression is not None:
            kwargs["partialFilterExpression"] = dict(definition.partial_filter_expression)
        if definition.expire_after_seconds is not None:
            kwargs["expireAfterSeconds"] = definition.expire_after_seconds
        if definition.collation is not None:
            kwargs["collation"] = dict(definition.collation)
        try:
            await self._collection.create_index(list(definition.keys), **kwargs)
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_regular_index_creation_error(exc, name) from exc

    async def ensure(self) -> tuple[MongoDBIndexResult, ...]:
        await ensure_collection(self._collection)
        existing = self._check_existing(await self.list(), require_all=False)
        if len(existing) == len(self.expected):
            return existing
        names = {item.definition.name for item in existing}
        for expected in self.expected:
            if expected.name not in names:
                await self._create_named(expected.name)
        return await self.validate()

    @instrument("indexing", "ensure_index")
    async def update(self, name: str) -> MongoDBIndexResult:
        await self.drop(name)
        await self._create_named(name)
        return await self.inspect(name)

    @instrument("indexing", "delete")
    async def drop(self, name: str) -> None:
        self._expected(name)
        try:
            await self._collection.drop_index(name)
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, f"drop regular index '{name}'") from exc

    def _expected(self, name: str) -> MongoDBRegularIndexDefinition:
        definition = next((item for item in self.expected if item.name == name), None)
        if definition is None:
            raise MongoDBConfigurationError(f"Regular index '{name}' is not provider-owned.")
        return definition

    def _result(self, document: Mapping[str, Any]) -> MongoDBIndexResult:
        name = str(document.get("name", ""))
        keys_value = document.get("key")
        keys = (
            tuple(
                (str(key), int(value))
                for key, value in cast(Mapping[object, object], keys_value).items()
                if isinstance(value, (int, float))
            )
            if isinstance(keys_value, Mapping)
            else ()
        )
        expire = document.get("expireAfterSeconds")
        collation_value = document.get("collation")
        collation = (
            tuple(
                sorted(
                    (str(key), value)
                    for key, value in cast(Mapping[object, object], collation_value).items()
                )
            )
            if isinstance(collation_value, Mapping)
            else None
        )
        definition = MongoDBRegularIndexDefinition(
            name=name,
            keys=keys,
            expire_after_seconds=int(expire) if isinstance(expire, int) else None,
            collation=collation,
            unique=document.get("unique", False),
            sparse=document.get("sparse", False),
            partial_filter_expression=document.get("partialFilterExpression"),
        )
        return MongoDBIndexResult(definition, MongoDBIndexState.READY, "READY", True)

    @staticmethod
    def _equivalent(actual: object, expected: MongoDBRegularIndexDefinition) -> bool:
        if not isinstance(actual, MongoDBRegularIndexDefinition):
            return False
        if (
            actual.name != expected.name
            or actual.keys != expected.keys
            or actual.unique != expected.unique
            or actual.sparse != expected.sparse
            or actual.partial_filter_expression != expected.partial_filter_expression
            or actual.expire_after_seconds != expected.expire_after_seconds
        ):
            return False
        return expected.collation is None or actual.collation == expected.collation
