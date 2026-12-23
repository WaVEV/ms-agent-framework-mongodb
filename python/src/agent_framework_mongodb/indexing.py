"""Immutable public results for explicit MongoDB index management."""

from __future__ import annotations

from collections.abc import Mapping
from dataclasses import dataclass, field
from enum import Enum
from types import MappingProxyType
from typing import TypeAlias, cast


# Keep the public enum's existing string representation.
class MongoDBIndexState(str, Enum):  # noqa: UP042
    """Observable lifecycle state of a MongoDB Search index."""

    MISSING = "missing"
    BUILDING = "building"
    READY = "ready"
    READY_NOT_QUERYABLE = "ready_not_queryable"
    FAILED = "failed"
    TIMEOUT = "timeout"


@dataclass(frozen=True, slots=True)
class MongoDBVectorIndexDefinition:
    """Vector Search definition for client vectors or an automated embedding field."""

    name: str
    path: str
    dimensions: int | None
    similarity: str
    filter_paths: tuple[str, ...] = ()
    index_type: str = "vectorSearch"
    automated_embedding_model: str | None = None

    def document(self) -> dict[str, object]:
        """Return the structured driver definition."""
        field: dict[str, object] = {"path": self.path, "similarity": self.similarity}
        if self.automated_embedding_model is None:
            field.update(type="vector", numDimensions=self.dimensions)
        else:
            field.update(type="autoEmbed", modality="text", model=self.automated_embedding_model)
            # Omit numDimensions to use MongoDB's default. Preserve explicit dimensions
            # when serializing an inspected index.
            if self.dimensions is not None:
                field["numDimensions"] = self.dimensions
        return {"fields": [field, *[{"type": "filter", "path": p} for p in self.filter_paths]]}


@dataclass(frozen=True, slots=True)
class MongoDBSearchIndexDefinition:
    """Application-owned MongoDB Search definition."""

    name: str
    text_paths: tuple[str, ...]
    analyzer: str
    filter_fields: tuple[tuple[str, str], ...] = ()
    search_analyzer: str | None = None
    dynamic: bool = True
    index_type: str = "search"


@dataclass(frozen=True, slots=True)
class MongoDBRegularIndexDefinition:
    """Application-owned regular MongoDB index definition."""

    name: str
    keys: tuple[tuple[str, int], ...]
    expire_after_seconds: int | None = None
    collation: tuple[tuple[str, object], ...] | None = None
    index_type: str = "regular"
    unique: bool = False
    sparse: bool = False
    partial_filter_expression: Mapping[str, object] | None = field(
        default=None, repr=False, hash=False
    )

    def __post_init__(self) -> None:
        if self.partial_filter_expression is not None:
            object.__setattr__(
                self, "partial_filter_expression", _freeze_filter(self.partial_filter_expression)
            )


def _freeze_filter(value: object) -> object:
    """Snapshot nested filter documents and arrays without exposing mutable driver data."""
    if isinstance(value, Mapping):
        document = cast(Mapping[str, object], value)
        return MappingProxyType({key: _freeze_filter(item) for key, item in document.items()})
    if isinstance(value, (list, tuple)):
        return tuple(
            _freeze_filter(item) for item in cast(tuple[object, ...] | list[object], value)
        )
    return value


MongoDBIndexDefinition: TypeAlias = (
    MongoDBVectorIndexDefinition | MongoDBSearchIndexDefinition | MongoDBRegularIndexDefinition
)


@dataclass(frozen=True, slots=True)
class MongoDBIndexResult:
    """Immutable, redacted result of inspecting an index."""

    definition: MongoDBIndexDefinition
    state: MongoDBIndexState
    status: str | None
    queryable: bool
