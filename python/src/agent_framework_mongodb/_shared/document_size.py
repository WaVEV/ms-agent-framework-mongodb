"""BSON size validation for persistence documents."""

from collections.abc import Mapping
from typing import Any

from bson import BSON
from bson.errors import InvalidDocument

from ..errors import MongoDBPersistenceError, MongoDBSerializationError

MAX_BSON_DOCUMENT_SIZE = 16 * 1024 * 1024
# BSON type byte, null-terminated field name, and up to 8 bytes for the value.
_SEQUENCE_FIELD_SIZE = 1 + len(b"sequence\0") + 8


def validate_document_size_before_sequence(
    document: Mapping[str, Any], *, subject: str, limit: int = MAX_BSON_DOCUMENT_SIZE
) -> None:
    """Validate the BSON size, accounting for the sequence field allocated later."""
    try:
        size = len(BSON.encode(document)) + _SEQUENCE_FIELD_SIZE
    except (InvalidDocument, OverflowError) as exc:
        raise MongoDBSerializationError(f"{subject} could not be encoded as BSON.") from exc
    if size > limit:
        raise MongoDBPersistenceError(
            f"{subject} exceeds the BSON document size limit ({size} bytes; limit {limit} bytes)."
        )
