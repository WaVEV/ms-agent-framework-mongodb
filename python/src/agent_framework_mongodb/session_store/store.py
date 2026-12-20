"""MongoDB-backed Agent Framework session snapshots."""

from __future__ import annotations

import asyncio
import hashlib
import json
import logging
from collections.abc import Mapping
from dataclasses import dataclass
from datetime import UTC, datetime, timedelta
from types import TracebackType
from typing import Any, ClassVar, cast

from agent_framework import AgentSession, SessionStore
from pymongo import ASCENDING, AsyncMongoClient
from pymongo.asynchronous.collection import AsyncCollection
from pymongo.errors import (
    DuplicateKeyError,
    PyMongoError,
)

from .._shared.client import MongoClientHandle
from .._shared.error_handling import (
    OperationKind,
    translate_index_error,
    translate_pymongo_error,
)
from .._shared.observability import instrument
from .._shared.provisioning import IndexSetup, ensure_regular_indexes
from ..errors import (
    MongoDBConcurrencyError,
    MongoDBConfigurationError,
    MongoDBIndexMismatchError,
    MongoDBIndexMissingError,
    MongoDBMappingError,
)

MongoDocument = dict[str, Any]
_LOGGER = logging.getLogger(__name__)


def _scope_value(value: object, name: str) -> str | None:
    if value is None:
        return None
    if not isinstance(value, str):
        raise MongoDBConfigurationError(f"{name} must be a string.")
    normalized = value.strip()
    if not normalized:
        raise MongoDBConfigurationError(f"{name} must not be empty.")
    return normalized


@dataclass(frozen=True, slots=True)
class MongoDBSessionStoreOptions:
    """Immutable authorization scope for session persistence."""

    tenant_id: str | None = None
    application_id: str | None = None
    agent_id: str | None = None
    ttl: timedelta | None = None
    auto_create_indexes: bool = False

    def __post_init__(self) -> None:
        for name in ("tenant_id", "application_id", "agent_id"):
            object.__setattr__(self, name, _scope_value(getattr(self, name), name))
        if not any((self.tenant_id, self.application_id, self.agent_id)):
            raise MongoDBConfigurationError(
                "At least one tenant_id, application_id, or agent_id "
                "authorization scope is required."
            )
        if self.ttl is not None and (type(self.ttl) is not timedelta or self.ttl <= timedelta(0)):
            raise MongoDBConfigurationError("ttl must be a positive duration.")


@dataclass(frozen=True, slots=True)
class MongoDBVersionedSession:
    """A restored session and its optimistic concurrency metadata."""

    session: AgentSession
    version: int
    expires_at: datetime | None


class MongoDBSessionStore(SessionStore):
    """Persist complete authorized Agent Framework session snapshots."""

    SCHEMA_VERSION: ClassVar[int] = 1
    FRAMEWORK_SERIALIZATION_VERSION: ClassVar[str] = (
        "agent-framework-core/1:AgentSession.to_dict/v1"
    )
    DEFAULT_DATABASE_NAME: ClassVar[str] = "agent_framework"
    DEFAULT_COLLECTION_NAME: ClassVar[str] = "agent_sessions"

    def __init__(
        self,
        collection: AsyncCollection[MongoDocument] | None = None,
        *,
        options: MongoDBSessionStoreOptions,
        connection_string: str = "mongodb://localhost:27017",
        database_name: str = DEFAULT_DATABASE_NAME,
        collection_name: str = DEFAULT_COLLECTION_NAME,
        mongo_client: AsyncMongoClient[MongoDocument] | None = None,
    ) -> None:
        if collection is not None and mongo_client is not None:
            raise MongoDBConfigurationError("Provide either collection or mongo_client, not both.")
        self.options = options
        self._index_setup = IndexSetup(options.auto_create_indexes)
        self.database_name = cast(str, _scope_value(database_name, "database_name"))
        self.collection_name = cast(str, _scope_value(collection_name, "collection_name"))
        self._client_handle: MongoClientHandle | None
        if collection is not None:
            self._client_handle = None
            self.collection = collection
        else:
            self._client_handle = (
                MongoClientHandle.from_client(mongo_client)
                if mongo_client is not None
                else MongoClientHandle.from_uri(connection_string)
            )
            client = cast(AsyncMongoClient[MongoDocument], self._client_handle.client)
            self.collection = client[self.database_name][self.collection_name]

    @property
    def owns_client(self) -> bool:
        """Return whether this store created its MongoDB client."""
        return self._client_handle is not None and self._client_handle.owns_client

    def _scope(self, session_id: str) -> MongoDocument:
        self.validate_session_id(session_id)
        dimensions = {
            "tenant_id": self.options.tenant_id,
            "application_id": self.options.application_id,
            "agent_id": self.options.agent_id,
        }
        discriminator = _canonical_hash({"version": 1, "dimensions": dimensions})
        return {
            "_id": _canonical_hash(
                {
                    "kind": "agent_session",
                    "scope_discriminator": discriminator,
                    "session_id": session_id,
                }
            ),
            "_kind": "agent_session",
            "scope_discriminator": discriminator,
            **dimensions,
            "session_id": session_id,
        }

    async def get(self, session_id: str) -> AgentSession | None:
        """Load an independent complete session snapshot from the authorized scope."""
        versioned = await self.get_versioned(session_id)
        return versioned.session if versioned is not None else None

    @instrument("session_store", "load")
    async def get_versioned(self, session_id: str) -> MongoDBVersionedSession | None:
        """Load a snapshot with the version needed for compare-and-swap."""
        await self._index_setup.run(self.ensure_indexes, operation="retrieval")
        try:
            document = await self.collection.find_one(self._scope(session_id))
        except PyMongoError as exc:
            raise _translate_mongo_error(exc, "retrieval") from exc
        if document is None:
            return None
        restored = _restore(document)
        return restored

    async def set(self, session_id: str, session: AgentSession) -> None:
        """Idempotently replace a complete session snapshot in the authorized scope."""
        await self._index_setup.run(self.ensure_indexes, operation="persistence")
        for _ in range(10):
            existing = await self.get_versioned(session_id)
            try:
                if existing is None:
                    await self.create(session_id, session)
                else:
                    await self.compare_and_set(
                        session_id,
                        session,
                        expected_version=existing.version,
                    )
                return
            except MongoDBConcurrencyError:
                continue
        raise MongoDBConcurrencyError(
            "MongoDB Session Store unconditional replacement could not resolve concurrent writes."
        )

    @instrument("session_store", "persist")
    async def create(
        self,
        session_id: str,
        session: AgentSession,
        *,
        expires_at: datetime | None = None,
    ) -> int:
        """Create version 1, or return version 1 for an identical retry."""
        scope = self._scope(session_id)
        payload = _serialize(session)
        payload_hash = _canonical_hash(payload)
        now = datetime.now(UTC)
        effective_expiry = self._expiration(expires_at, now)
        document: MongoDocument = {
            **scope,
            "schema_version": self.SCHEMA_VERSION,
            "framework_version": self.FRAMEWORK_SERIALIZATION_VERSION,
            "version": 1,
            "created_at": now,
            "updated_at": now,
            "session": payload,
            "payload_hash": payload_hash,
        }
        if effective_expiry is not None:
            document["expires_at"] = effective_expiry
        await self._index_setup.run(self.ensure_indexes, operation="persistence")
        try:
            await self.collection.insert_one(document)
        except DuplicateKeyError:
            existing = await self._read_after_conflict(scope)
            if existing is not None:
                _validate_versions(existing)
                if _document_version(existing) == 1 and _same_snapshot(
                    existing,
                    payload_hash,
                    effective_expiry,
                    expiration_was_explicit=expires_at is not None,
                ):
                    return _document_version(existing)
            raise MongoDBConcurrencyError(
                f"Session {session_id!r} already exists in the authorized scope."
            ) from None
        except PyMongoError as exc:
            raise _translate_mongo_error(exc, "persistence") from exc
        return 1

    @instrument(
        "session_store",
        "persist",
        result_count=lambda _arguments, _result: 1,
    )
    async def compare_and_set(
        self,
        session_id: str,
        session: AgentSession,
        *,
        expected_version: int,
        expires_at: datetime | None = None,
    ) -> int:
        """Replace only the expected version and return the incremented version."""
        expected_version = _expected_version(expected_version)
        scope = self._scope(session_id)
        payload = _serialize(session)
        payload_hash = _canonical_hash(payload)
        await self._index_setup.run(self.ensure_indexes, operation="persistence")
        existing = await self._read_after_conflict(scope)
        if existing is None:
            raise MongoDBConcurrencyError(
                f"Session {session_id!r} does not exist at expected version {expected_version}."
            )
        _validate_versions(existing)
        effective_expiry = self._expiration(expires_at, datetime.now(UTC))
        existing_version = _document_version(existing)
        if existing_version != expected_version:
            if existing_version == expected_version + 1 and _same_snapshot(
                existing,
                payload_hash,
                effective_expiry,
                expiration_was_explicit=expires_at is not None,
            ):
                return existing_version
            raise MongoDBConcurrencyError(
                f"Session {session_id!r} is not at expected version {expected_version}."
            )
        now = datetime.now(UTC)
        replacement: MongoDocument = {
            **scope,
            "schema_version": self.SCHEMA_VERSION,
            "framework_version": self.FRAMEWORK_SERIALIZATION_VERSION,
            "version": expected_version + 1,
            "created_at": existing["created_at"],
            "updated_at": now,
            "session": payload,
            "payload_hash": payload_hash,
        }
        if effective_expiry is not None:
            replacement["expires_at"] = effective_expiry
        try:
            result = await self.collection.replace_one(
                {**scope, "version": expected_version},
                replacement,
                upsert=False,
            )
        except PyMongoError as exc:
            raise _translate_mongo_error(exc, "persistence") from exc
        if result.matched_count == 1:
            return expected_version + 1
        winner = await self._read_after_conflict(scope)
        if winner is not None:
            _validate_versions(winner)
            winner_version = _document_version(winner)
            if winner_version == expected_version + 1 and _same_snapshot(
                winner,
                payload_hash,
                effective_expiry,
                expiration_was_explicit=expires_at is not None,
            ):
                return winner_version
        raise MongoDBConcurrencyError(
            f"Session {session_id!r} changed from expected version {expected_version}."
        )

    async def delete(self, session_id: str) -> None:
        """Idempotently delete one session from the complete authorized scope."""
        scope = self._scope(session_id)
        await self._delete_one(scope)

    async def compare_and_delete(self, session_id: str, *, expected_version: int) -> bool:
        """Delete only the expected version; report whether a document was removed."""
        expected_version = _expected_version(expected_version)
        scope = self._scope(session_id)
        result = await self._delete_one({**scope, "version": expected_version})
        if result:
            return True
        existing = await self._read_after_conflict(scope)
        if existing is None:
            return False
        raise MongoDBConcurrencyError(
            f"Session {session_id!r} is not at expected version {expected_version}."
        )

    @instrument("session_store", "delete")
    async def _delete_one(self, query: MongoDocument) -> bool:
        await self._index_setup.run(self.ensure_indexes, operation="persistence")
        try:
            result = await self.collection.delete_one(query)
        except PyMongoError as exc:
            raise _translate_mongo_error(exc, "persistence") from exc
        return result.deleted_count == 1

    async def _read_after_conflict(self, scope: MongoDocument) -> MongoDocument | None:
        try:
            return await self.collection.find_one(scope)
        except PyMongoError as exc:
            raise _translate_mongo_error(exc, "retrieval") from exc

    def _expiration(self, expires_at: datetime | None, now: datetime) -> datetime | None:
        if expires_at is not None:
            if expires_at.tzinfo is None or expires_at.utcoffset() is None:
                raise MongoDBConfigurationError("expires_at must be timezone-aware.")
            normalized = _to_bson_utc_milliseconds(expires_at)
            if normalized <= now:
                raise MongoDBConfigurationError("expires_at must be in the future.")
            return normalized
        if self.options.ttl is None:
            return None
        return _to_bson_utc_milliseconds(now + self.options.ttl)

    @instrument("indexing", "ensure_index")
    async def ensure_indexes(self) -> tuple[str, ...]:
        """Explicitly create regular scope, version, and expiration indexes."""
        partial = {
            "_kind": "agent_session",
            "scope_discriminator": {"$type": "string"},
        }
        definitions: list[tuple[list[tuple[str, int]], dict[str, Any]]] = [
            (
                [("scope_discriminator", ASCENDING), ("session_id", ASCENDING)],
                {
                    "name": "session_store_scope_identity",
                    "unique": True,
                    "collation": {"locale": "simple"},
                    "partialFilterExpression": partial,
                },
            ),
            (
                [
                    ("scope_discriminator", ASCENDING),
                    ("session_id", ASCENDING),
                    ("version", ASCENDING),
                ],
                {
                    "name": "session_store_scope_version",
                    "collation": {"locale": "simple"},
                    "partialFilterExpression": partial,
                },
            ),
        ]
        definitions.append(
            (
                [("expires_at", ASCENDING)],
                {
                    "name": "session_store_expiration",
                    "expireAfterSeconds": 0,
                    "partialFilterExpression": partial,
                },
            )
        )
        return await ensure_regular_indexes(self.collection, definitions)

    @instrument("indexing", "validate_index")
    async def validate_indexes(self) -> None:
        """Validate required regular indexes without mutating MongoDB."""
        try:
            cursor = await self.collection.list_indexes()
            indexes = await cursor.to_list(length=None)
        except asyncio.CancelledError:
            raise
        except PyMongoError as exc:
            raise translate_index_error(exc, "validate regular indexes", inspecting=True) from exc
        by_name = {str(index.get("name")): index for index in indexes}
        partial = {
            "_kind": "agent_session",
            "scope_discriminator": {"$type": "string"},
        }
        required: dict[str, tuple[tuple[tuple[str, int], ...], bool, int | None]] = {
            "session_store_scope_identity": (
                (("scope_discriminator", 1), ("session_id", 1)),
                True,
                None,
            ),
            "session_store_scope_version": (
                (("scope_discriminator", 1), ("session_id", 1), ("version", 1)),
                False,
                None,
            ),
        }
        required["session_store_expiration"] = ((("expires_at", 1),), False, 0)
        for name, (keys, unique, expire_after) in required.items():
            index = by_name.get(name)
            if index is None:
                raise MongoDBIndexMissingError(
                    f"Regular index '{name}' does not exist; create it explicitly."
                )
            if (
                _index_keys(index) != keys
                or bool(index.get("unique", False)) is not unique
                or index.get("sparse", False)
                or index.get("partialFilterExpression") != partial
                or (expire_after is None and not _has_simple_collation(index))
                or (expire_after is not None and index.get("expireAfterSeconds") != expire_after)
            ):
                raise MongoDBIndexMismatchError.for_regular_index(
                    f"Regular index '{name}' is incompatible"
                )

    async def close(self) -> None:
        """Close only the client created by this store."""
        if self._client_handle is not None:
            await self._client_handle.close()

    async def __aenter__(self) -> MongoDBSessionStore:
        return self

    async def __aexit__(
        self,
        exc_type: type[BaseException] | None,
        exc_value: BaseException | None,
        traceback: TracebackType | None,
    ) -> None:
        await self.close()


def _canonical_hash(value: object) -> str:
    encoded = json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False)
    return hashlib.sha256(encoded.encode("utf-8")).hexdigest()


def _index_keys(index: Mapping[str, Any]) -> tuple[tuple[str, int], ...]:
    raw = index.get("key")
    if not isinstance(raw, Mapping):
        return ()
    keys = cast(Mapping[str, int], raw)
    return tuple((name, value) for name, value in keys.items())


def _has_simple_collation(index: Mapping[str, Any]) -> bool:
    raw = index.get("collation")
    if raw is None:
        return True
    if not isinstance(raw, Mapping):
        return False
    collation = cast(Mapping[str, Any], raw)
    return collation.get("locale") == "simple"


def _serialize(session: AgentSession) -> MongoDocument:
    if type(session) is not AgentSession:
        raise TypeError(
            "MongoDBSessionStore supports AgentSession instances only; "
            "custom subclasses require a custom SessionStore."
        )
    return session.to_dict()


def _restore(document: MongoDocument) -> MongoDBVersionedSession:
    _validate_versions(document)
    version = _document_version(document)
    payload = document.get("session")
    if not isinstance(payload, dict):
        raise MongoDBMappingError(
            "Stored AgentSession payload is invalid; migrate or delete the authorized snapshot."
        )
    expires_at = _stored_expiration(document)
    try:
        session = AgentSession.from_dict(cast(MongoDocument, payload))
    except (KeyError, TypeError, ValueError) as exc:
        raise MongoDBMappingError(
            "Stored AgentSession payload cannot be restored; "
            "migrate or delete the authorized snapshot."
        ) from exc
    return MongoDBVersionedSession(
        session=session,
        version=version,
        expires_at=expires_at,
    )


def _document_version(document: MongoDocument) -> int:
    version = document.get("version")
    if type(version) is not int or version < 1:
        raise MongoDBMappingError(
            "Stored Session Store version is invalid; migrate the authorized snapshot."
        )
    return version


def _expected_version(value: object) -> int:
    if type(value) is not int or value < 1:
        raise MongoDBConfigurationError("expected_version must be a positive integer.")
    return value


def _same_snapshot(
    document: MongoDocument,
    payload_hash: str,
    expires_at: datetime | None,
    *,
    expiration_was_explicit: bool,
) -> bool:
    if document.get("payload_hash") != payload_hash:
        return False
    return not expiration_was_explicit or _stored_expiration(document) == expires_at


def _stored_expiration(document: MongoDocument) -> datetime | None:
    value = document.get("expires_at")
    if value is None:
        return None
    if not isinstance(value, datetime):
        raise MongoDBMappingError(
            "Stored Session Store expires_at is invalid; migrate the authorized snapshot."
        )
    if value.tzinfo is None or value.utcoffset() is None:
        value = value.replace(tzinfo=UTC)
    return _to_bson_utc_milliseconds(value)


def _to_bson_utc_milliseconds(value: datetime) -> datetime:
    normalized = value.astimezone(UTC)
    return normalized.replace(microsecond=(normalized.microsecond // 1000) * 1000)


def _validate_versions(document: MongoDocument) -> None:
    schema_version = document.get("schema_version")
    if schema_version != MongoDBSessionStore.SCHEMA_VERSION:
        raise MongoDBMappingError(
            f"Unsupported Session Store schema version {schema_version!r}; "
            "migrate the authorized snapshot to schema version 1 before loading it."
        )
    framework_version = document.get("framework_version")
    if framework_version != MongoDBSessionStore.FRAMEWORK_SERIALIZATION_VERSION:
        raise MongoDBMappingError(
            f"Unsupported AgentSession framework serialization version {framework_version!r}; "
            "migrate the authorized snapshot with a supported Agent Framework version."
        )


def _translate_mongo_error(error: PyMongoError, operation: OperationKind) -> Exception:
    return translate_pymongo_error(
        error,
        operation,
        feature="session_store",
    )
