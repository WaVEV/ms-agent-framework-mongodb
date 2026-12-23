"""Collection and index setup shared by the five providers."""

from __future__ import annotations

import asyncio
import logging
from collections.abc import Awaitable, Callable
from typing import Any, Protocol

from pymongo.asynchronous.collection import AsyncCollection
from pymongo.asynchronous.database import AsyncDatabase
from pymongo.errors import OperationFailure, PyMongoError

from ..errors import (
    MongoDBConfigurationError,
    MongoDBIndexFailedError,
    MongoDBTimeoutError,
    MongoDBTransientPersistenceError,
    MongoDBTransientRetrievalError,
)
from ..indexing import MongoDBIndexResult, MongoDBIndexState
from .error_handling import (
    NAMESPACE_EXISTS,
    OperationKind,
    translate_index_error,
    translate_pymongo_error,
    translate_regular_index_creation_error,
)

_LOGGER = logging.getLogger(__name__)


class IndexSetup:
    """Serialize first use, retrying after a failure or cancellation."""

    def __init__(self, enabled: bool) -> None:
        if type(enabled) is not bool:
            raise MongoDBConfigurationError("auto_create_indexes must be a boolean.")
        self.enabled = enabled
        self._pending = enabled
        self._build_warned = False
        self._lock = asyncio.Lock()

    async def run(
        self, setup: Callable[[], Awaitable[object]], *, operation: OperationKind
    ) -> None:
        if not self._pending:
            return
        async with self._lock:
            if not self._pending:
                return
            try:
                await setup()
            except (MongoDBIndexFailedError, MongoDBTransientRetrievalError) as exc:
                # An inspection can be part of a write. Apply the caller's retry
                # policy only to temporary driver failures during automatic setup.
                cause = exc.__cause__
                if not isinstance(cause, PyMongoError):
                    raise
                failure = translate_pymongo_error(cause, operation, feature="indexing")
                if isinstance(
                    failure,
                    (
                        MongoDBTimeoutError,
                        MongoDBTransientRetrievalError,
                        MongoDBTransientPersistenceError,
                    ),
                ):
                    raise failure from cause
                raise
            self._pending = False

    def warn_if_building(self, index: MongoDBIndexResult) -> None:
        """Explain an empty search once per instance while its index is being built."""
        if self._build_warned or index.state is not MongoDBIndexState.BUILDING:
            return
        self._build_warned = True
        _LOGGER.warning(
            "Index '%s' is still building. Search results may be incomplete until it is ready.",
            index.definition.name,
        )


class CollectionNamespace(Protocol):
    @property
    def database(self) -> AsyncDatabase[dict[str, Any]]: ...

    @property
    def name(self) -> str: ...


async def ensure_collection(collection: CollectionNamespace) -> None:
    """Create the actual bound collection, including for injected clients."""
    try:
        await collection.database.create_collection(collection.name, check_exists=False)
    except PyMongoError as exc:
        if isinstance(exc, OperationFailure) and exc.code == NAMESPACE_EXISTS:
            return
        raise translate_index_error(exc, "create collection") from exc


async def ensure_regular_indexes(
    collection: AsyncCollection[dict[str, Any]],
    definitions: list[tuple[list[tuple[str, int]], dict[str, Any]]],
) -> tuple[str, ...]:
    """Create regular indexes in definition order, identifying the failing index."""
    await ensure_collection(collection)
    names: list[str] = []
    for keys, options in definitions:
        try:
            names.append(await collection.create_index(keys, **options))
        except PyMongoError as exc:
            raise translate_regular_index_creation_error(exc, options["name"]) from exc
    return tuple(names)
