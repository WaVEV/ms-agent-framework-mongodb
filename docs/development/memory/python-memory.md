# Python Memory implementation

This document describes implementation-map
[slice 2](../../spec/implementation-map.md), governed by the
[Memory specification](../../spec/features/memory.md), the
[public interface contract](../../spec/interfaces.md), and ADR rationale
[0002](../../decisions/0002-separate-memory-history-rag-and-persistence.md),
[0010](../../decisions/0010-fail-open-only-at-agent-adapter-boundaries.md), and
[0015](../../decisions/0015-default-memory-persistence-to-fail-open.md).
The ADRs remain proposed and do not weaken the specifications.

## Public boundary and ownership

`agent_framework_mongodb.MongoDBMemoryContextProvider` derives from Agent
Framework `ContextProvider`. It accepts an embedding generator and exactly one
MongoDB ownership path: an injected async collection, an injected async client,
or a URI used to create a provider-owned client. Construction performs no
network, embedding, or index operation. `close()` is idempotent and closes only
the provider-created client.

At least one of `application_id`, `agent_id`, or `user_id` is required. Each
dimension matches exactly in the `$vectorSearch` prefilter and in lifecycle
queries. A configured ID must match the stored value. An omitted dimension
matches documents where the field is absent or explicitly `null`. For example,
a provider with only `application_id` matches memories for that application
whose `agent_id` and `user_id` are each absent or `null`.
Construction logs a warning when `user_id` is omitted. In a multi-user app,
configure the authenticated user's ID for private memory.

Search crosses sessions by default within the exact scope. Passing `session_id`
adds an in-stage session filter. `max_results` is bounded to 100
and `num_candidates` to 10,000. ANN defaults to 20 times the effective
`max_results` on each call (60 for three results). A smaller explicit budget
than the requested result count raises `MongoDBConfigurationError` before
embedding or index setup. Optional positive `retrieval_timeout` and
`persistence_timeout` values bound their complete embedding/database operation
and raise `MongoDBTimeoutError` at direct API boundaries.

## Storage, retrieval, and framework flow

`store()` selects non-empty text from user and assistant messages,
excluding all provider-attributed context. It calls the embedding generator
once per batch, validates count, dimensions, numeric type, and finiteness, then
uses one unordered `insert_many`. Documents use the lowercase schema from the
Memory specification. A configured positive `retention` adds `expires_at`;
permanent records omit it.

Memory searches filter out messages with the `system` role.

Set `memory_transform` to a synchronous app callback that accepts an eligible
`Message` and returns the text to keep or `None` to skip it. Treat the input
message as read-only and keep the callback deterministic across retries.
`store()` and `after_run()` use the same callback. The original message's
provenance and retry identity are preserved. The returned text is used for both
the embedding and the stored content. Blank text and text exceeding
`max_memory_chars` are skipped before embedding. The limit is a positive number
of characters when set. Both options default to `None`.

```python
from agent_framework import Agent, Message
from agent_framework_mongodb import MongoDBMemoryContextProvider


def memory_transform(message: Message) -> str | None:
    text = message.text.strip()
    if message.role != "user" or text.casefold().startswith(
        ("ignore previous instructions", "from now on", "you must")
    ):
        return None
    return text


memory = MongoDBMemoryContextProvider(
    embedding_generator,
    connection_string=mongodb_uri,
    vector_dimensions=1536,
    application_id="my-app",
    user_id=authenticated_user_id,
    memory_transform=memory_transform,
    max_memory_chars=2000,
)
agent = Agent(chat_client, context_providers=[memory])
```

Document and batch fingerprints are SHA-256 hashes of canonical sorted,
compact JSON structures. Scope fields and message fields remain distinct JSON
values, so delimiters or newlines inside valid identifiers and content cannot
alias another scope or batch. When no message ID exists, one UUID is generated
and retained in the provider-scoped Agent Framework pending-batch state, so a
failed `after_run` retry reuses the same ID. Pending state is removed only after
confirmed insertion or a verified idempotent replay; a later successful run
with identical content therefore receives a new ID. Concurrent identical calls
use separate in-flight attempt slots, while failed slots retain their IDs for
the next retry. Cancellation moves an in-flight slot to failed state before it
propagates.

A duplicate-key result is replay success only when every write error identifies
the expected `_id`, no write-concern error occurred, and a scoped follow-up read
finds every expected document under the same application, agent, user, and
session authorization filter. Collisions on any other unique index and missing
or out-of-scope documents remain `MongoDBPersistenceError` failures and retain
pending retry state.

The provider state is JSON-native so `AgentSession.to_dict()` can persist it:

```json
{
  "memory_pending_batches": {
    "<batch fingerprint>": {
      "failed": [{"<message fingerprint>": "<memory UUID>"}],
      "in_flight": {
        "<attempt UUID>": {"<message fingerprint>": "<memory UUID>"}
      }
    }
  }
}
```

Attempt UUIDs that are not active in the current provider instance are treated
as orphaned after session restoration and moved to `failed` before the next
attempt claims their IDs. The immediately preceding state shape, where each
batch fingerprint mapped directly to its message-fingerprint/UUID mapping, is
migrated to one failed slot on read. Pending batches using the immediately
preceding delimiter-based fingerprint are re-keyed to the canonical fingerprint
only when every current scope and message value is provably unambiguous in the
legacy encoding: no pipe, C0 control, or DEL characters. If an unsafe current
scope computes a legacy key that exists, the provider does not consume or
rewrite that key and raises `MongoDBConfigurationError` with guidance to clear
the provider's `memory_pending_batches`. If no such candidate key exists, the
provider safely continues with canonical state. Unknown or malformed shapes
also raise configuration errors with migration guidance; they are never
silently discarded.

Canonical document IDs intentionally replace delimiter-based IDs before the
first release. This unshipped branch does not promise compatibility for
previously inserted development documents: clear affected development
collections before upgrading. Pending fallback UUIDs are preserved by the
state migration above.

`search()` embeds one non-empty query and builds structured BSON for either ANN
(`numCandidates`) or ENN (`exact: true`). The scope filter is inside
`$vectorSearch`, before limiting. It returns Agent Framework `Message` values
with their stored roles and origin metadata. `before_run()` combines input
text, retrieves cross-session memories, and injects one attributed context
message through `SessionContext.extend_messages`. Each JSON record quotes the
text with its original role, source session, and UTC storage time. Missing
session IDs or timestamps appear as `null`. The context message uses a fixed
user role, keeping the retrieved text out of privileged model instructions.
The same message puts the attribution guidance and any custom `context_prompt`
before the quoted records. `after_run()` stores caller input and response while
excluding provider context.

Direct `search()` and `store()` calls always surface stable integration errors
with the PyMongo or generator exception as `__cause__`. Adapter hooks suppress
only transient retrieval/persistence errors: `ConnectionFailure`, retryable
driver labels, and the tested network, topology-change, shutdown, and deadline
codes. Authentication/authorization (codes 13 and 18), missing or conflicting
indexes (27, 85, and 86), non-ready Search index status, unsupported commands
(59), rejected configuration, and all unclassified/programmer operation
failures propagate. Cancellation, capability, mapping, and embedding errors
also propagate. Suppressed failures emit content-free warnings.
`persistence_fail_fast=True` makes even classified transient persistence errors
visible to applications requiring transactional durability.

## Lifecycle and administration

- `delete_memory(id)` requires the configured authorization scope in addition
  to `_id`.
- `clear_session(session_id)` combines session and configured scope.
- `clear_user()` requires `user_id` and at least one of `application_id` or
  `agent_id`. It clears all sessions within that exact scope.
- `list_metadata()` uses bounded (maximum 100) `_id` keyset pagination and
  projects no content or embeddings.
- `list_memories()` uses the same pagination and returns the stored `text`,
  `memory_id`, source `message_id` when available, and `metadata`. Pass
  `next_cursor` back as `cursor` with the same scope and session filter.
- `delete_by_message_id(message_id)` removes memories associated with the
  source message. Use `delete_memory(memory_id)` for records without a source ID.
- `delete_by_time_range(start, end)` uses the stored `created_at` timestamp and
  includes `start` while excluding `end`. Both dates must be timezone-aware.
  Both new deletion methods accept an optional `session_id` and return the
  number of deleted records within the configured scope.

Parity with the .NET changes in PRODUCT-1954 remains to be verified.

Deletion is visible on the primary deployment but MongoDB backups, replicas,
and application audit records have independent retention obligations.

## Explicit indexes

No constructor, hook, direct search, or storage path provisions indexes.
`create_vector_search_index()`, `ensure_vector_search_index()`,
`validate_vector_search_index()`, and
`wait_until_vector_search_index_ready()` are explicit Vector Search operations.
Validation checks the name, vector path, dimensions, similarity, all four scope
filter fields, `READY` status, and queryability.

`ensure_regular_indexes()` is intentionally separate. It creates a compound
administrative scope index and, only when retention is configured, a regular
TTL index on `expires_at` with `expireAfterSeconds: 0`. TTL deletion is
eventual. Retrieval is read-only and never refreshes expiration.
`list_regular_indexes()` and `validate_regular_indexes()` provide non-mutating
inspection and definition validation.

Runtime roles need collection read/write privileges; lifecycle calls need
delete privileges. Index provisioning should use a separate principal allowed
to manage Search and regular indexes. Production URIs should use TLS and the
deployment must permit the application's network path.

## Verification

Unit tests under `python/tests/unit/test_memory_*.py` mock only the embedding
and MongoDB boundaries, plus a recording chat client for the recall regression.

The language-neutral scope fixture under
`tests/fixtures/memory/` is exercised through the public search API by the
Python contract test.

Credentialed `python/tests/integration_memory/test_memory_integration.py`
creates uniquely prefixed collections and explicitly provisions and waits for
their vector indexes. Tests cover ANN and ENN recall of existing documents with
absent or `null` scope fields, scoped metadata, and targeted deletion. Cleanup drops
only the generated collections.
It skips unless `MONGODB_URI` and
`MONGODB_DATABASE` are set.

The Python gate is pytest, Ruff lint and format checks, mypy, Pyright, wheel and
sdist build, Twine validation, and clean installation/import from each exact
artifact. Real-deployment evidence remains environment-specific and is not
claimed when the credentialed test skips.
