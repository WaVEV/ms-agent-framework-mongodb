# .NET Chat History implementation

This guide describes implementation-map slice 5. The normative requirements are
[Chat History](../../spec/features/chat-history.md), [interfaces](../../spec/interfaces.md),
and [system architecture](../../spec/architecture/system.md). ADRs
[0002](../../decisions/0002-separate-memory-history-rag-and-persistence.md),
[0008](../../decisions/0008-store-versioned-exact-history-with-atomic-ordering.md), and
[0009](../../decisions/0009-enforce-behavioral-not-physical-parity.md) record rationale
without overriding those specifications.

## Public surface and ownership

`MongoDBChatHistoryProvider` in
`dotnet/src/MongoDB.AgentFramework/History/MongoDBChatHistoryProvider.cs` derives
from `Microsoft.Agents.AI.ChatHistoryProvider`. Its direct APIs are
`GetMessagesAsync`, `SaveMessagesAsync`, `ClearMessagesAsync`,
`EnsureIndexesAsync`, and `ValidateIndexesAsync`. The options record fixes the
tenant (optional), application, agent, and session scope at construction.
Application, agent, and session are required; a session ID alone is not an
authorization boundary.

Injected clients, databases, and collections remain caller-owned. The
connection-string constructor creates one owned `MongoClient`, disposed exactly
once by `DisposeAsync`. Construction neither contacts MongoDB nor creates indexes.
All APIs pass `CancellationToken` to the driver. Optional operation deadlines
raise `MongoDBTimeoutException`; caller cancellation remains cancellation.
Driver failures preserve their cause in stable retrieval or persistence errors.

## Framework lifecycle and data flow

The provider overrides only `ProvideChatHistoryAsync` and
`StoreChatHistoryAsync`. The public base provider continues to filter stored
request/response messages, merge loaded history with current input, and stamp loaded
messages as `AgentRequestMessageSourceType.ChatHistory`. Unless
`StoreInputRequestMessageFilter` is set, the provider stores only request messages
whose source type is `External`, so context-provider output (RAG chunks, recalled
memories), replayed history and custom-stamped messages are not stored (R-027, R-047,
L-032). This is an intentional deviation from `docs/spec/features/chat-history.md`,
which says context messages are appended; the specs are reference-only for .NET.
Direct storage (`SaveMessagesAsync`) is not filtered. Direct storage and lifecycle
storage use the same exact serialization and authorization path, and a message
that cannot be serialized fails with `MongoDBMappingException`.

Every message document contains `_kind: "message"`, `schema_version: 3`,
`framework_version: 1`, the complete canonical scope, an atomic sequence,
stable storage identity, optional framework message identity, role, UTC timestamps,
and a `message` payload that is the serializer's exact UTF-8 JSON as BSON Binary (L-035). The canonical scope stores a versioned
`scope_discriminator`, every scope dimension, explicit BSON nulls for absent
`tenant_id` and `user_id`, and `session_id`. Therefore a tenantless provider cannot
match a tenant-scoped document or a legacy document that omitted dimensions.
`System.Text.Json` uses
`AgentAbstractionsJsonUtilities.DefaultOptions`, the public Agent Framework JSON
configuration for `ChatMessage` polymorphism and additional properties. BSON is
only the envelope representation, and the payload is opaque bytes, so numbers and text read back exactly (what the
serializer writes is what is stored; a lone UTF-16 surrogate is written as U+FFFD by `System.Text.Json` itself) and
cannot be queried; no text flattening or Memory document is used. The bytes are the serializer's, so they can differ
between `System.Text.Json` versions and targets for the same value (`net472` spells `0.1` as `0.10000000000000001`, and
older versions escape some newer Unicode characters): a fleet that mixes them and re-saves an explicit-`MessageId`
message across the two sees a duplicate-identity conflict. Escaped text also takes more room than the old BSON strings
(an emoji is 12 bytes, not 4), so escape-heavy messages reach the 16 MB document limit sooner (R-049).
Unknown envelope or framework versions raise `MongoDBMappingException` with
migration guidance. Schema version 2 was a breaking authorization-boundary change and
version 3 changed the payload to exact bytes; version 2 documents are rejected when read, not replayed in place, and
version 1 documents have no scope discriminator, so a scoped provider never matches them. Stop every older writer before
upgrading: both versions can write to the same session, after which neither can read it, and the old build reports a
misleading version message. Rolling back means clearing the sessions the new build wrote.
Writes are not blocked: a session whose latest window holds a version 2 document fails to load until it is cleared
(`ClearMessagesAsync` removes the old messages, counter and reservations), and older version 2 documents outside the
window are silently skipped.

### Client-side versus service-managed history

`MongoDBChatHistoryProvider` is a *client-side* history store. A chat client that
keeps history on the service (the OpenAI/Azure OpenAI **Responses** client with
stored output enabled, OpenAI Conversations, Microsoft Foundry agents) returns a
`ConversationId` on the session, and MAF's `ChatClientAgent` refuses to combine
that with any configured `ChatHistoryProvider` -- two stores for one conversation --
throwing `InvalidOperationException` ("Only ConversationId or ChatHistoryProvider
may be used, but not both") after the first model call. This is expected framework
behavior, not a defect in this provider, and no code here can override it. The
resolution lives in the consumer's agent setup:

- Keep MongoDB as the history owner by disabling the client's stored output (the
  Responses stored-output-disabled chat client), so it stops returning a
  conversation id.
- Or let the service own history by removing the `ChatHistoryProvider`.
- Or, to share one agent definition across both client-managed and service-managed
  frontends (for example AG-UI, which delegates history to the server), set
  `ChatClientAgentOptions.ThrowOnChatHistoryProviderConflict = false` so the
  conflict disengages the provider for that invocation instead of throwing.

Internal sequence and reservation documents have deterministic IDs derived from
the complete canonical scope. `FindOneAndUpdateAsync` atomically allocates a
contiguous range, and a token-keyed reservation persists its original start before
the first message insert. Partial retries reuse every original ordinal even when
later batches have completed, preventing retry reordering. Stable scoped message
IDs make writes idempotent. Messages without an ID receive random fallback IDs
tracked with the reservation token in version 2 pending-attempt state advertised
through `StateKeys`. Framework lifecycle storage keeps that state in
`AgentSession.StateBag`; direct storage keeps it in the provider. Operational and
cancelled attempts retain IDs and reservations across session serialization and
provider recreation. Confirmed success or compatible duplicate convergence deletes
the reservation and retires the attempt, so a later identical turn receives a new
identity. Ambiguous version 1, malformed, or unsupported retry state fails with
migration guidance while unrelated session state remains intact. Latest-N reads apply every
scope field before a descending sequence sort and limit, then reverse the bounded
result to chronological order. Applications must not clear and write the same
session concurrently.

## Schema and indexes

Representative message:

```json
{
  "_kind": "message",
  "schema_version": 3,
  "framework_version": 1,
  "scope_discriminator": "canonical SHA-256 discriminator",
  "tenant_id": null,
  "application_id": "app",
  "agent_id": "agent",
  "user_id": null,
  "session_id": "session",
  "sequence": 42,
  "stable_message_id": "message-42",
  "message_id": "message-42",
  "created_at": "UTC BSON date",
  "expires_at": "optional UTC BSON date",
  "message": "BSON Binary: UTF-8 JSON of the ChatMessage, e.g. {\"role\":\"assistant\",\"contents\":[]}"
}
```

`EnsureIndexesAsync` explicitly creates regular indexes only: unique
`scope_discriminator`/session/stable-message identity, unique
`scope_discriminator`/session/sequence, and (when retention is configured) an
`expires_at` TTL index. Every index has the canonical message partial filter.
`ValidateIndexesAsync` checks exact key order, unique flags, partial filters, and
TTL expiry. It is read-only. Runtime privileges
are find, insert, allocator update, and scoped delete; provisioning additionally
needs index-management privileges. Retention is physical expiry while
`MaxMessages` only bounds model-visible history.

The .NET payload is not claimed physically interoperable with Python. Observable
scope, latest-N, ordering, and retry behavior share
`python/tests/contracts/fixtures/history_contract.json`. The canonical scope
discriminator is deliberately identical for the fixture dimensions; that narrow
identity contract does not imply complete payload or collection interoperability.

## Verification and operations

Offline public-seam tests under
`dotnet/tests/MongoDB.AgentFramework.Tests/History` cover exact content and
additional-property replay, tool call/result order, base lifecycle behavior,
authorization including tenantless isolation, atomic concurrency, preserved
sequence reservations, retry idempotency, latest-N, schema migration rejection,
pending-state recovery and validation, duplicate-key convergence, complete index
contracts, cancellation, errors, and ownership. The credential-gated
`integration-history` test uses an `af_history_dotnet_test_` collection and
targeted `finally` cleanup.

Run:

```powershell
dotnet test dotnet\MongoDB.AgentFramework.slnx
dotnet run --project dotnet\samples\HistoryQuickstart\HistoryQuickstart.csproj
```

The sample requires `MONGODB_URI` and `MONGODB_DATABASE`; optional History
variables are documented in `dotnet/README.md`. Logs and exceptions do not expose
payloads, embeddings, queries, scope values, collection names, or connection
strings. MongoDB TLS, network controls, encryption at rest, and least privilege
remain deployment responsibilities.
