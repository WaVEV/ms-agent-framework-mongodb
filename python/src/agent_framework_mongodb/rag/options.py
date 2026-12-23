"""Public RAG option contracts."""

from __future__ import annotations

from collections.abc import Sequence
from dataclasses import dataclass
from enum import Enum
from math import isfinite
from re import fullmatch
from typing import cast

from .._shared.ann import MAX_ANN_CANDIDATES, default_ann_candidates
from .._shared.embeddings import validate_dimensions
from .._shared.field_paths import validate_field_path
from ..errors import MongoDBConfigurationError
from .filters import AndFilter, EqualFilter, FilterScalar, MongoDBFilter

RERANK_SCORE_ALIAS = "_ragRerankScore"
_DEFAULT_RERANK_CANDIDATES = 20
_DEFAULT_FUSION_LIMIT = 50

_BUILTIN_SEARCH_ANALYZERS = frozenset(
    {
        "lucene.arabic",
        "lucene.armenian",
        "lucene.basque",
        "lucene.bengali",
        "lucene.brazilian",
        "lucene.bulgarian",
        "lucene.catalan",
        "lucene.chinese",
        "lucene.cjk",
        "lucene.czech",
        "lucene.danish",
        "lucene.dutch",
        "lucene.english",
        "lucene.finnish",
        "lucene.french",
        "lucene.galician",
        "lucene.german",
        "lucene.greek",
        "lucene.hindi",
        "lucene.hungarian",
        "lucene.indonesian",
        "lucene.irish",
        "lucene.italian",
        "lucene.japanese",
        "lucene.keyword",
        "lucene.korean",
        "lucene.kuromoji",
        "lucene.latvian",
        "lucene.lithuanian",
        "lucene.morfologik",
        "lucene.nori",
        "lucene.norwegian",
        "lucene.persian",
        "lucene.polish",
        "lucene.portuguese",
        "lucene.romanian",
        "lucene.russian",
        "lucene.simple",
        "lucene.smartcn",
        "lucene.sorani",
        "lucene.spanish",
        "lucene.standard",
        "lucene.swedish",
        "lucene.thai",
        "lucene.turkish",
        "lucene.ukrainian",
        "lucene.whitespace",
    }
)


def hybrid_branch_limit(retrieval_limit: int, num_candidates: int | None) -> int:
    """Keep fusion depth independent of increases in ANN exploration."""
    limit = max(_DEFAULT_FUSION_LIMIT, retrieval_limit)
    return limit if num_candidates is None else min(limit, num_candidates)


# Keep the public enum's existing string representation.
class MongoDBSearchMode(str, Enum):  # noqa: UP042
    """Supported MongoDB retrieval modes."""

    VECTOR_ANN = "vector_ann"
    VECTOR_ENN = "vector_enn"
    FULL_TEXT = "full_text"
    HYBRID_RRF = "hybrid_rrf"


def _mode(value: object) -> MongoDBSearchMode:
    try:
        return value if isinstance(value, MongoDBSearchMode) else MongoDBSearchMode(value)
    except (TypeError, ValueError) as exc:
        raise MongoDBConfigurationError(
            "mode must be vector_ann, vector_enn, full_text, or hybrid_rrf."
        ) from exc


def _bounded_int(value: object, name: str, *, maximum: int) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or value < 1 or value > maximum:
        raise MongoDBConfigurationError(f"{name} must be an integer from 1 through {maximum}.")
    return value


def _name(value: object, name: str, *, required: bool) -> str | None:
    if value is None:
        if required:
            raise MongoDBConfigurationError(f"{name} is required for the selected search mode.")
        return None
    if not isinstance(value, str) or not fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,127}", value):
        raise MongoDBConfigurationError(
            f"{name} must be 1-128 letters, digits, dots, underscores, or hyphens."
        )
    return value


def _analyzer(value: object) -> str:
    if not isinstance(value, str) or value not in _BUILTIN_SEARCH_ANALYZERS:
        raise MongoDBConfigurationError(
            "search_analyzer must be a documented MongoDB built-in analyzer such as "
            "'lucene.standard' or 'lucene.english'; custom analyzer definitions are not "
            "supported by this option."
        )
    return value


def _paths(
    values: object,
    name: str,
    *,
    allow_empty: bool,
) -> tuple[str, ...]:
    if not isinstance(values, (list, tuple)):
        raise MongoDBConfigurationError(f"{name} must be an explicit list or tuple.")
    if not values and not allow_empty:
        raise MongoDBConfigurationError(f"{name} must contain at least one field path.")
    result: list[str] = []
    seen: set[str] = set()
    for value in cast(list[object] | tuple[object, ...], values):
        if not isinstance(value, str):
            raise MongoDBConfigurationError(f"{name} values must be field path strings.")
        path = validate_field_path(value, option_name=name)
        if path not in seen:
            seen.add(path)
            result.append(path)
    return tuple(result)


def _weight(value: object, name: str) -> float:
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise MongoDBConfigurationError(f"{name} must be a finite non-negative number.")
    result = float(value)
    if not isfinite(result) or result < 0:
        raise MongoDBConfigurationError(f"{name} must be a finite non-negative number.")
    return result


def _filter(value: object) -> MongoDBFilter | None:
    if value is not None and not isinstance(value, MongoDBFilter):
        raise TypeError(
            "filter must be a typed MongoDBFilter; raw dictionaries/BSON are forbidden."
        )
    return value


def _boolean(value: object, name: str) -> bool:
    if not isinstance(value, bool):
        raise MongoDBConfigurationError(f"{name} must be a boolean.")
    return value


@dataclass(frozen=True, slots=True)
class MongoDBRAGParentOptions:
    """Bounded same-database parent-document hydration contract."""

    collection_name: str | None = None
    parent_id_field: str = "parent_id"
    parent_document_id_field: str = "_id"
    parent_text_field: str = "content"
    child_record_field: str = "record_type"
    child_record_value: FilterScalar = "child"
    max_parents: int = 10
    max_parent_text_length: int = 50_000
    max_lookup_fan_out: int = 20
    max_context_tokens: int = 8_000

    def __post_init__(self) -> None:
        if self.collection_name is not None:
            if "." in self.collection_name:
                raise MongoDBConfigurationError(
                    "parent collection_name must be a same-database collection name."
                )
            object.__setattr__(
                self,
                "collection_name",
                _name(self.collection_name, "parent collection_name", required=True),
            )
        for name in (
            "parent_id_field",
            "parent_document_id_field",
            "parent_text_field",
            "child_record_field",
        ):
            object.__setattr__(
                self,
                name,
                validate_field_path(getattr(self, name), option_name=name),
            )
        child_record_filter = EqualFilter(self.child_record_field, self.child_record_value)
        if child_record_filter.value is None:
            raise MongoDBConfigurationError("child_record_value must be a non-null BSON scalar.")
        object.__setattr__(self, "child_record_value", child_record_filter.value)
        object.__setattr__(
            self,
            "max_parents",
            _bounded_int(self.max_parents, "max_parents", maximum=100),
        )
        object.__setattr__(
            self,
            "max_parent_text_length",
            _bounded_int(
                self.max_parent_text_length,
                "max_parent_text_length",
                maximum=1_000_000,
            ),
        )
        object.__setattr__(
            self,
            "max_lookup_fan_out",
            _bounded_int(self.max_lookup_fan_out, "max_lookup_fan_out", maximum=100),
        )
        object.__setattr__(
            self,
            "max_context_tokens",
            _bounded_int(self.max_context_tokens, "max_context_tokens", maximum=100_000),
        )


@dataclass(frozen=True, slots=True)
class MongoDBRAGSearchOptions:
    """Per-call bounds and typed relevance filter for direct search."""

    top_k: int | None = None
    num_candidates: int | None = None
    filter: MongoDBFilter | None = None
    include_score_details: bool | None = None

    def __post_init__(self) -> None:
        if self.top_k is not None:
            _bounded_int(self.top_k, "top_k", maximum=100)
        if self.num_candidates is not None:
            _bounded_int(self.num_candidates, "num_candidates", maximum=MAX_ANN_CANDIDATES)
        object.__setattr__(self, "filter", _filter(self.filter))
        if self.include_score_details is not None:
            _boolean(self.include_score_details, "include_score_details")


@dataclass(frozen=True, slots=True)
class MongoDBRAGProviderOptions:
    """Immutable provider-owned RAG mapping, security, and mode options."""

    mode: MongoDBSearchMode = MongoDBSearchMode.VECTOR_ANN
    vector_dimensions: int | None = None
    vector_index_name: str | None = None
    search_index_name: str | None = None
    search_analyzer: str = "lucene.standard"
    id_field: str = "_id"
    text_fields: tuple[str, ...] | list[str] = ("content",)
    vector_field: str = "embedding"
    similarity: str = "cosine"
    source_name_field: str | None = "source.name"
    source_url_field: str | None = "source.url"
    metadata_fields: tuple[str, ...] | list[str] = ()
    top_k: int = 5
    num_candidates: int | None = None
    filter: MongoDBFilter | None = None
    vector_weight: float = 1.0
    text_weight: float = 1.0
    include_score_details: bool = False
    parent: MongoDBRAGParentOptions | None = None
    automated_embedding_model: str | None = None
    automated_embedding_field: str | None = None
    rerank_model: str | None = None
    rerank_candidates: int | None = None
    auto_create_indexes: bool = False

    def __post_init__(self) -> None:
        mode = _mode(self.mode)
        object.__setattr__(self, "mode", mode)
        object.__setattr__(self, "top_k", _bounded_int(self.top_k, "top_k", maximum=100))
        object.__setattr__(
            self,
            "text_fields",
            _paths(self.text_fields, "text_fields", allow_empty=False),
        )
        object.__setattr__(
            self,
            "metadata_fields",
            _paths(self.metadata_fields, "metadata_fields", allow_empty=True),
        )
        object.__setattr__(
            self, "id_field", validate_field_path(self.id_field, option_name="id_field")
        )
        object.__setattr__(
            self,
            "vector_field",
            validate_field_path(self.vector_field, option_name="vector_field"),
        )
        if self.similarity not in {"cosine", "dotProduct", "euclidean"}:
            raise MongoDBConfigurationError(
                "similarity must be 'cosine', 'dotProduct', or 'euclidean'."
            )
        for name in ("source_name_field", "source_url_field"):
            value = getattr(self, name)
            if value is not None:
                object.__setattr__(self, name, validate_field_path(value, option_name=name))
        object.__setattr__(self, "filter", _filter(self.filter))
        object.__setattr__(self, "search_analyzer", _analyzer(self.search_analyzer))
        _boolean(self.include_score_details, "include_score_details")

        vector_mode = mode in (
            MongoDBSearchMode.VECTOR_ANN,
            MongoDBSearchMode.VECTOR_ENN,
            MongoDBSearchMode.HYBRID_RRF,
        )
        search_mode = mode in (MongoDBSearchMode.FULL_TEXT, MongoDBSearchMode.HYBRID_RRF)
        object.__setattr__(
            self,
            "vector_index_name",
            _name(self.vector_index_name, "vector_index_name", required=vector_mode),
        )
        object.__setattr__(
            self,
            "search_index_name",
            _name(self.search_index_name, "search_index_name", required=search_mode),
        )
        if not vector_mode and self.vector_dimensions is not None:
            raise MongoDBConfigurationError("vector_dimensions is forbidden in full_text mode.")
        if self.automated_embedding_model is not None:
            if not vector_mode:
                raise MongoDBConfigurationError(
                    "automated_embedding_model is forbidden in full_text mode."
                )
            if self.vector_dimensions is not None:
                raise MongoDBConfigurationError(
                    "automated_embedding_model cannot be used with vector_dimensions."
                )
            if not isinstance(cast(object, self.automated_embedding_model), str):
                raise MongoDBConfigurationError("automated_embedding_model must be a string.")
            model = self.automated_embedding_model.strip()
            if not model:
                raise MongoDBConfigurationError("automated_embedding_model must not be empty.")
            object.__setattr__(self, "automated_embedding_model", model)
            if self.automated_embedding_field is not None:
                object.__setattr__(
                    self,
                    "automated_embedding_field",
                    validate_field_path(
                        self.automated_embedding_field, option_name="automated_embedding_field"
                    ),
                )
        elif self.automated_embedding_field is not None:
            raise MongoDBConfigurationError(
                "automated_embedding_field requires automated_embedding_model."
            )
        elif vector_mode:
            if self.vector_dimensions is None:
                raise MongoDBConfigurationError(
                    "vector_dimensions is required for vector and hybrid modes."
                )
            object.__setattr__(
                self, "vector_dimensions", validate_dimensions(self.vector_dimensions)
            )

        if mode in (MongoDBSearchMode.VECTOR_ANN, MongoDBSearchMode.HYBRID_RRF):
            if self.num_candidates is not None:
                _bounded_int(self.num_candidates, "num_candidates", maximum=MAX_ANN_CANDIDATES)
                if self.num_candidates < self.top_k:
                    raise MongoDBConfigurationError("num_candidates must be at least top_k.")
        elif self.num_candidates is not None:
            raise MongoDBConfigurationError(
                "num_candidates is forbidden in vector_enn and full_text modes."
            )

        if mode in (MongoDBSearchMode.VECTOR_ANN, MongoDBSearchMode.VECTOR_ENN):
            if self.search_index_name is not None:
                raise MongoDBConfigurationError(
                    "search_index_name is forbidden in vector-only modes."
                )
        if mode is MongoDBSearchMode.FULL_TEXT and self.vector_index_name is not None:
            raise MongoDBConfigurationError("vector_index_name is forbidden in full_text mode.")
        vector_weight = _weight(self.vector_weight, "vector_weight")
        text_weight = _weight(self.text_weight, "text_weight")
        object.__setattr__(self, "vector_weight", vector_weight)
        object.__setattr__(self, "text_weight", text_weight)
        if mode is MongoDBSearchMode.HYBRID_RRF and vector_weight == text_weight == 0:
            raise MongoDBConfigurationError("at least one hybrid fusion weight must be positive.")

        if self.rerank_model is not None:
            _name(self.rerank_model, "rerank_model", required=True)
            self._validate_rerank_result_paths()
            if self.rerank_candidates is not None:
                _bounded_int(self.rerank_candidates, "rerank_candidates", maximum=1000)
        elif self.rerank_candidates is not None:
            raise MongoDBConfigurationError("rerank_candidates requires rerank_model.")
        self._validate_rerank_limits(self.top_k, self.num_candidates)

    def _validate_rerank_result_paths(self) -> None:
        result_paths: tuple[tuple[str, Sequence[str | None]], ...]
        if self.parent is None:
            result_paths = (
                ("id_field", (self.id_field,)),
                ("text_fields", self.text_fields),
                ("metadata_fields", self.metadata_fields),
                ("source_name_field", (self.source_name_field,)),
                ("source_url_field", (self.source_url_field,)),
            )
        else:
            # Hydration reads the other result fields from a separate parent lookup.
            result_paths = (("parent_id_field", (self.parent.parent_id_field,)),)
        for name, paths in result_paths:
            for path in paths:
                if path is not None and path.partition(".")[0] == RERANK_SCORE_ALIAS:
                    raise MongoDBConfigurationError(
                        f"{name} must not collide with reserved alias {RERANK_SCORE_ALIAS!r}."
                    )

    def _validate_rerank_limits(self, top_k: int, num_candidates: int | None) -> None:
        rerank_candidates = self.effective_rerank_candidates(top_k, num_candidates)
        if rerank_candidates is None:
            return
        if rerank_candidates < top_k:
            raise MongoDBConfigurationError("rerank_candidates must be at least top_k.")
        if num_candidates is not None and num_candidates < rerank_candidates:
            raise MongoDBConfigurationError("num_candidates must be at least rerank_candidates.")

    def effective_rerank_candidates(self, top_k: int, num_candidates: int | None) -> int | None:
        """Resolve the rerank candidate count for normalized search limits."""
        if self.rerank_model is None or self.rerank_candidates is not None:
            return self.rerank_candidates
        candidates = max(_DEFAULT_RERANK_CANDIDATES, self.top_k, top_k)
        return candidates if num_candidates is None else min(candidates, num_candidates)

    def normalize_search_options(
        self,
        options: MongoDBRAGSearchOptions | None = None,
    ) -> MongoDBRAGSearchOptions:
        """Resolve per-call values while retaining the mandatory provider filter."""
        options = options or MongoDBRAGSearchOptions()
        top_k = self.top_k if options.top_k is None else options.top_k
        candidates = (
            self.num_candidates if options.num_candidates is None else options.num_candidates
        )
        if self.mode in (MongoDBSearchMode.VECTOR_ENN, MongoDBSearchMode.FULL_TEXT):
            if options.num_candidates is not None:
                raise MongoDBConfigurationError(
                    "num_candidates is forbidden in vector_enn and full_text modes."
                )
            candidates = None
        elif candidates is not None and candidates < top_k:
            raise MongoDBConfigurationError("num_candidates must be at least top_k.")
        self._validate_rerank_limits(top_k, candidates)
        if candidates is None and self.mode in (
            MongoDBSearchMode.VECTOR_ANN,
            MongoDBSearchMode.HYBRID_RRF,
        ):
            limit = self.effective_rerank_candidates(top_k, None) or top_k
            if self.mode is MongoDBSearchMode.HYBRID_RRF:
                limit = hybrid_branch_limit(limit, None)
            candidates = default_ann_candidates(limit)
        effective_filter = self.filter
        if options.filter is not None:
            effective_filter = (
                options.filter
                if effective_filter is None
                else AndFilter(effective_filter, options.filter)
            )
        include_details = (
            self.include_score_details
            if options.include_score_details is None
            else options.include_score_details
        )
        return MongoDBRAGSearchOptions(
            top_k=top_k,
            num_candidates=candidates,
            filter=effective_filter,
            include_score_details=include_details,
        )
