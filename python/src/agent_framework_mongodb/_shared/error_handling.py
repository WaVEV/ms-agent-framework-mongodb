"""Inward-only PyMongo exception classification without message inspection."""

from __future__ import annotations

from typing import Final, Literal

from pymongo.errors import (
    ConfigurationError,
    ConnectionFailure,
    ExecutionTimeout,
    InvalidName,
    NetworkTimeout,
    OperationFailure,
    PyMongoError,
    ServerSelectionTimeoutError,
    WTimeoutError,
)

from ..errors import (
    MongoDBAuthorizationError,
    MongoDBCapabilityError,
    MongoDBConfigurationError,
    MongoDBIndexError,
    MongoDBIndexFailedError,
    MongoDBIndexMismatchError,
    MongoDBIndexMissingError,
    MongoDBIndexNotReadyError,
    MongoDBIntegrationError,
    MongoDBPersistenceError,
    MongoDBRetrievalError,
    MongoDBTimeoutError,
    MongoDBTransientPersistenceError,
    MongoDBTransientRetrievalError,
)

OperationKind = Literal["retrieval", "persistence"]

_UNAUTHORIZED: Final = 13
_AUTHENTICATION_FAILED: Final = 18
_AUTHORIZATION_CODES = frozenset({_UNAUTHORIZED, _AUTHENTICATION_FAILED})
_COMMAND_NOT_FOUND: Final = 59
_CAPABILITY_CODES = frozenset({_COMMAND_NOT_FOUND, 303, 40324})
_CONFIGURATION_CODES = frozenset({2, 9, 14, 72})

# Server diagnostics, when supplied by OperationFailure.code.
# https://www.mongodb.com/docs/v8.0/reference/error-codes/
_NAMESPACE_NOT_FOUND: Final = 26
_INDEX_NOT_FOUND: Final = 27
NAMESPACE_EXISTS: Final = 48
_INDEX_OPTIONS_CONFLICT: Final = 85
_INDEX_KEY_SPECS_CONFLICT: Final = 86
_INDEX_BUILD_ALREADY_IN_PROGRESS: Final = 285
_DUPLICATE_KEY: Final = 11000

# Server messages can contain commands and key values. Only publish known labels.
_INDEX_DIAGNOSTICS = {
    _UNAUTHORIZED: "Unauthorized",
    _AUTHENTICATION_FAILED: "AuthenticationFailed",
    _NAMESPACE_NOT_FOUND: "NamespaceNotFound",
    _INDEX_NOT_FOUND: "IndexNotFound",
    NAMESPACE_EXISTS: "NamespaceExists",
    _COMMAND_NOT_FOUND: "CommandNotFound",
    _INDEX_OPTIONS_CONFLICT: "IndexOptionsConflict",
    _INDEX_KEY_SPECS_CONFLICT: "IndexKeySpecsConflict",
    _INDEX_BUILD_ALREADY_IN_PROGRESS: "IndexBuildAlreadyInProgress",
    _DUPLICATE_KEY: "DuplicateKey",
}

_INDEX_ERRORS_BY_CODE: dict[int, type[MongoDBIndexError]] = {
    _INDEX_NOT_FOUND: MongoDBIndexMissingError,
    _INDEX_OPTIONS_CONFLICT: MongoDBIndexMismatchError,
    _INDEX_KEY_SPECS_CONFLICT: MongoDBIndexMismatchError,
    _INDEX_BUILD_ALREADY_IN_PROGRESS: MongoDBIndexNotReadyError,
}

_TRANSIENT_CODES = frozenset(
    {
        6,
        7,
        89,
        91,
        189,
        262,
        9001,
        10107,
        11600,
        11601,
        11602,
        13435,
        13436,
    }
)


def _is_timeout(error: PyMongoError, code: int | None) -> bool:
    return (
        isinstance(
            error,
            (ExecutionTimeout, NetworkTimeout, ServerSelectionTimeoutError, WTimeoutError),
        )
        or code == 50
    )


def _is_transient(error: PyMongoError, code: int | None) -> bool:
    return (
        isinstance(error, ConnectionFailure)
        or code in _TRANSIENT_CODES
        or error.has_error_label("RetryableReadError")
        or error.has_error_label("RetryableWriteError")
    )


def _index_diagnostic(code: int | None) -> str:
    if type(code) is not int:
        return "No MongoDB error code available"
    label = _INDEX_DIAGNOSTICS.get(code)
    return f"{label} (code {code})" if label else f"MongoDB code {code}"


def translate_regular_index_creation_error(
    error: PyMongoError, name: str
) -> MongoDBIntegrationError:
    if isinstance(error, OperationFailure) and error.code in (
        _INDEX_OPTIONS_CONFLICT,
        _INDEX_KEY_SPECS_CONFLICT,
    ):
        return MongoDBIndexMismatchError.for_regular_index(
            f"Regular index '{name}' conflicts with an existing index "
            f"({_index_diagnostic(error.code)})"
        )
    return translate_index_error(error, f"create regular index '{name}'")


def translate_index_error(
    error: PyMongoError, operation: str, *, inspecting: bool = False
) -> MongoDBIntegrationError:
    """Expose only structured diagnostics. Callers chain the original driver exception."""
    code = error.code if isinstance(error, OperationFailure) else None
    reason = _index_diagnostic(code)
    error_type = _INDEX_ERRORS_BY_CODE.get(code) if code is not None else None
    if inspecting and error_type is None:
        if code in _AUTHORIZATION_CODES:
            return MongoDBAuthorizationError(
                f"MongoDB index inspection denied ({operation}): {reason}."
            )
        if code in _CAPABILITY_CODES:
            return MongoDBCapabilityError(
                f"MongoDB index inspection unavailable ({operation}): {reason}."
            )
        if code == _NAMESPACE_NOT_FOUND:
            error_type = MongoDBIndexMissingError
        elif _is_timeout(error, code):
            return MongoDBTimeoutError(f"MongoDB index inspection timed out ({operation}).")
        elif _is_transient(error, code):
            return MongoDBTransientRetrievalError(
                f"MongoDB index inspection failed transiently ({operation})."
            )
    error_type = error_type or MongoDBIndexFailedError
    return error_type(f"MongoDB index operation failed ({operation}): {reason}.")


def translate_pymongo_error(
    error: PyMongoError,
    operation: OperationKind,
    *,
    feature: str,
) -> MongoDBIntegrationError:
    """Translate all PyMongo failures by structured type/code/label only."""
    code = error.code if isinstance(error, OperationFailure) else None
    label = _feature_label(feature)
    if isinstance(error, (ConfigurationError, InvalidName)):
        return MongoDBConfigurationError(f"MongoDB rejected the configured {label} operation.")
    if code in _AUTHORIZATION_CODES:
        return MongoDBAuthorizationError("MongoDB authentication or authorization failed.")
    if code is not None and code in _INDEX_ERRORS_BY_CODE:
        return translate_index_error(error, f"{label} {operation}")
    if code in _CAPABILITY_CODES:
        return MongoDBCapabilityError(f"The required MongoDB {label} capability is unavailable.")
    if code in _CONFIGURATION_CODES:
        return MongoDBConfigurationError(f"MongoDB rejected the configured {label} operation.")
    if _is_timeout(error, code):
        return MongoDBTimeoutError(f"MongoDB {label} operation timed out.")
    transient = _is_transient(error, code)
    if operation == "retrieval":
        if transient:
            return MongoDBTransientRetrievalError(f"MongoDB {label} retrieval failed transiently.")
        return MongoDBRetrievalError(f"MongoDB {label} retrieval failed.")
    if transient:
        return MongoDBTransientPersistenceError(f"MongoDB {label} persistence failed transiently.")
    return MongoDBPersistenceError(f"MongoDB {label} persistence failed.")


def _feature_label(feature: str) -> str:
    return {
        "memory": "Memory",
        "history": "History",
        "rag": "RAG",
        "indexing": "index setup",
        "session_store": "Session Store",
        "checkpoint_store": "Workflow Checkpoint",
    }[feature]
