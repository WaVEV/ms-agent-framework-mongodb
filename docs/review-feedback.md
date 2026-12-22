# Code review feedback

Running record of review feedback on the .NET code in this repository. Items are added as each area is reviewed.

- **Baseline:** `main` at `7ca92cd` (review started 2026-11-30).
- **Companion doc:** [overview-agent-framework-and-integration.md](overview-agent-framework-and-integration.md).

## Conventions

Each item has an ID (`R-001`, `R-002`, ...), never reused or renumbered, so items can be cited elsewhere.

**Severity:** `blocker` (incorrect behaviour, data loss, security) · `major` (design or API problem worth changing
before release) · `minor` (local quality issue) · `nit` (style, naming, wording) · `question` (needs an answer, not
necessarily a change)

Item template:

```markdown
### R-NNN: Short title

**Severity:** minor

Optional: a line or two, only if the title isn't enough.
```

## Summary

| ID | Title | Severity |
| --- | --- | --- |
| [R-001](#r-001-support-net-11) | Support .NET 11 | major |
| [R-002](#r-002-remove-nuget-package-boundaries---not-idiomatic-to-net) | Remove NuGet package boundaries - not idiomatic to .NET | major |
| [R-003](#r-003-target-net-framework-and-net-standard-20) | Target .NET Framework and .NET Standard 2.0 | major |
| [R-004](#r-004-strong-name-the-assembly) | Strong-name the assembly | major |
| [R-005](#r-005-test-on-every-shipped-tfm) | Test on every shipped TFM | minor |
| [R-006](#r-006-use-directorybuildprops-and-central-package-management) | Use Directory.Build.props and central package management | minor |
| [R-007](#r-007-add-globaljson) | Add global.json | minor |
| [R-008](#r-008-use-the-net-readme-as-the-package-readme) | Use the .NET README as the package readme | minor |
| [R-009](#r-009-fix-package-metadata) | Fix package metadata | minor |
| [R-010](#r-010-release-tooling-is-far-beyond-normal) | Release tooling is far beyond normal | question |
| [R-011](#r-011-should-the-package-be-split) | Should the package be split? | question |
| [R-012](#r-012-remove-the-redundant-maf-reference-from-tests) | Remove the redundant MAF reference from tests | nit |
| [R-013](#r-013-remove-sdk-defaults-and-long-csproj-comments) | Remove SDK defaults and long csproj comments | nit |
| [R-014](#r-014-move-to-xunit-v3) | Move to xUnit v3 | nit |
| [R-015](#r-015-chat-history-ignores-agentsession) | Chat History ignores AgentSession | major |
| [R-016](#r-016-failure-handling-differs-across-providers) | Failure handling differs across providers | question |
| [R-017](#r-017-memory-provider-has-an-index-creation-method) | Memory provider has an index-creation method | minor |
| [R-018](#r-018-session-getasync-returns-expired-sessions) | Session GetAsync returns expired sessions | minor |
| [R-019](#r-019-checkpoint-store-requires-transactions) | Checkpoint store requires transactions | question |
| [R-020](#r-020-enforce-configureawaitfalse-with-ca2007) | Enforce ConfigureAwait(false) with CA2007 | minor |
| [R-021](#r-021-implement-idisposable-not-only-iasyncdisposable) | Implement IDisposable, not only IAsyncDisposable | minor |
| [R-022](#r-022-simplify-the-index-polling-loop) | Simplify the index polling loop | minor |
| [R-023](#r-023-share-the-withdeadlineasync-helper) | Share the WithDeadlineAsync helper | nit |
| [R-024](#r-024-trackasync-ignores-its-cancellationtoken) | TrackAsync ignores its CancellationToken | nit |
| [R-025](#r-025-one-mongoclient-per-provider-instance) | One MongoClient per provider instance | major |
| [R-026](#r-026-rag-injects-results-as-tool-role-messages) | RAG injects results as Tool-role messages | blocker |
| [R-027](#r-027-chat-history-stores-injected-context) | Chat History stores injected context | major |
| [R-028](#r-028-chat-history-idempotency-only-works-in-one-process) | Chat History idempotency only works in one process | major |
| [R-029](#r-029-chat-history-stores-messages-lossily) | Chat History stores messages lossily | major |
| [R-030](#r-030-memory-recall-replays-original-roles) | Memory recall replays original roles | major |
| [R-031](#r-031-memory-ids-are-random) | Memory ids are random | minor |
| [R-032](#r-032-chat-history-save-has-too-many-round-trips) | Chat History save has too many round trips | major |
| [R-033](#r-033-checkpoint-listing-downloads-full-payloads) | Checkpoint listing downloads full payloads | major |
| [R-034](#r-034-memory-and-rag-queries-join-all-messages) | Memory and RAG queries join all messages | major |
| [R-035](#r-035-use-textsearchprovider-for-rag) | Use TextSearchProvider for RAG | major |
| [R-036](#r-036-rag-filters-cannot-change-per-request) | RAG filters cannot change per request | major |
| [R-037](#r-037-unify-scope-and-take-identity-from-the-session) | Unify scope and take identity from the session | major |
| [R-038](#r-038-memory-stores-raw-messages-not-facts) | Memory stores raw messages, not facts | question |
| [R-039](#r-039-add-di-support) | Add DI support | major |
| [R-040](#r-040-too-many-constructors) | Too many constructors | major |
| [R-041](#r-041-no-customization-seams) | No customization seams | minor |
| [R-042](#r-042-session-store-needs-an-aiagent-on-every-call) | Session store needs an AIAgent on every call | minor |
| [R-043](#r-043-runtime-version-check-targets-the-wrong-assembly) | Runtime version check targets the wrong assembly | minor |
| [R-044](#r-044-no-sample-or-test-runs-a-real-agent) | No sample or test runs a real agent | major |
| [R-045](#r-045-derive-the-session-store-from-agentsessionstore) | Derive the session store from AgentSessionStore | major |
| [R-046](#r-046-package-cannot-be-used-with-current-maf) | Package cannot be used with current MAF | blocker |
| [R-047](#r-047-chat-history-crashes-when-the-rag-provider-is-on-the-same-agent) | Chat History crashes when the RAG provider is on the same agent | blocker |
| [R-048](#r-048-concurrent-first-writers-to-a-new-chat-history-session-fail) | Concurrent first writers to a new Chat History session fail | major |
| [R-049](#r-049-oversized-chat-history-message-throws-a-raw-formatexception) | Oversized Chat History message throws a raw FormatException | minor |
| [R-050](#r-050-hand-written-test-doubles-hide-server-behavior) | Hand-written test doubles hide server behavior | major |
| [R-056](#r-056-wall-clock-deadline-tests-are-flaky) | Wall-clock deadline tests are flaky | minor |

## Cross-cutting

### R-001: Support .NET 11

**Severity:** major

### R-002: Remove NuGet package boundaries - not idiomatic to .NET

**Severity:** major

NuGet allows only one version of each package in a restore graph and lets the version nearest the app win, so an
upper bound can't actually keep a newer version out. It only produces NU1608 warnings, or NU1107 errors the app can't
fix until the library ships a new version.

### R-003: Target .NET Framework and .NET Standard 2.0

**Severity:** major

MAF and `MongoDB.Driver` both ship `net472` builds, and `docs/spec/packages.md:40` says to match MAF's TFMs.

### R-016: Failure handling differs across providers

**Severity:** question

Memory fails open by default, Chat History always throws, and RAG fails open only for retrieval, embedding and
timeout errors.

### R-020: Enforce ConfigureAwait(false) with CA2007

**Severity:** minor

All 200 awaits use it today, but nothing stops the next one from leaving it out.

### R-021: Implement IDisposable, not only IAsyncDisposable

**Severity:** minor

Disposal is really synchronous (`OwnedResource` wraps `IMongoClient.Dispose()`), and a DI container disposed
synchronously throws for types that only implement `IAsyncDisposable`.

### R-022: Simplify the index polling loop

**Severity:** minor

`BoundedExponentialPolling` races `Task.WhenAny` against `Task.Delay(Infinite)` instead of using `Task.WaitAsync`, and
never disposes its `CancellationTokenSource`s.

### R-023: Share the WithDeadlineAsync helper

**Severity:** nit

It is copied into five classes.

### R-024: TrackAsync ignores its CancellationToken

**Severity:** nit

### R-025: One MongoClient per provider instance

**Severity:** major

Each connection-string constructor creates its own client and connection pool. With R-015, that means one per
conversation.

### R-034: Memory and RAG queries join all messages

**Severity:** major

Relevance drops as conversations grow, and long ones can exceed the embedding model's token limit. No query-builder hook.

### R-037: Unify scope and take identity from the session

**Severity:** major

Four scope vocabularies across features, Memory has no tenant, and identity is fixed in options (Checkpoint `WorkflowId`,
R-015), so no type can be a shared singleton.

### R-039: Add DI support

**Severity:** major

No `AddMongoDB...` extensions and no `IOptions` binding.

### R-040: Too many constructors

**Severity:** major

Up to 8 per type (four connection sources times two logger variants), all permanent public API.

### R-041: No customization seams

**Severity:** minor

Everything is sealed, the document mapping is fixed, and the session codec is internal.

### R-046: Package cannot be used with current MAF

**Severity:** blocker

MAF is at 1.28.0, but the package caps at `<1.17.0` (R-002), and the session and checkpoint stores throw at construction
for any newer version (R-043).

## Memory

### R-030: Memory recall replays original roles

**Severity:** major

Recalled `assistant` and `system` messages are injected as-is, with no score threshold and no dedup against the current
context.

### R-031: Memory ids are random

**Severity:** minor

`CreateMemoryId` computes a content hash but stores a GUID, so retries create duplicate memories.

### R-038: Memory stores raw messages, not facts

**Severity:** question

No extraction, consolidation or replacement of stale facts. The spec chooses this but gives no reason.

## Chat history

### R-015: Chat History ignores AgentSession

**Severity:** major

The session id comes from the provider's options, so you need one provider instance per conversation. MAF's model is
one provider per agent, keyed by the session.

### R-027: Chat History stores injected context

**Severity:** major

`StoreChatHistoryAsync` saves every request message, including RAG and Memory context, so it becomes permanent transcript
and is replayed on every later turn.

### R-028: Chat History idempotency only works in one process

**Severity:** major

Messages without a `MessageId` get random GUIDs held only in the `StateBag`. A crash mid-batch duplicates and reorders
the transcript.

### R-029: Chat History stores messages lossily

**Severity:** major
Messages go through `BsonDocument.Parse`, which the session store's own comment calls lossy for numbers.

### R-032: Chat History save has too many round trips

**Severity:** major

About 2N+4 sequential round trips per save. Reservation documents left by a crash have no TTL.

### R-047: Chat History crashes when the RAG provider is on the same agent

**Severity:** blocker

`StoreChatHistoryAsync` serializes the RAG message's attached `MongoDBRAGResult` (a `BsonDocument`) with
System.Text.Json, which throws `InvalidCastException`. Found by the end-to-end tests on `dotnet-fundamentals`.

### R-048: Concurrent first writers to a new Chat History session fail

**Severity:** major

The sequence counter is created by an upsert whose filter includes `_kind` and the scope fields, so a concurrent duplicate-key
upsert isn't retried by the server and isn't caught. Two writers to a new session often fail with `MongoDBPersistenceException`
wrapping E11000 (4 of 25 rounds had both succeed on Atlas Local). The test double serializes `findAndModify`, so it can't show it.

### R-049: Oversized Chat History message throws a raw FormatException

**Severity:** minor

A message over 16 MB fails with `System.FormatException` ("larger than MaxDocumentSize"), not a `MongoDB*` exception, after the
sequence counter and a reservation document were already written. A message just under the limit works.
Since R-029 the stored size is the escaped JSON text, so escape-heavy content hits the limit sooner: emoji and other non-BMP
characters take 12 bytes instead of 4, and `"`, `\` and control characters 2 instead of 1 (1.5M emoji now fail; they saved before).
A pre-insert size check that throws a `MongoDB*` exception would fix both.

## RAG (vector, full-text, hybrid)

### R-026: RAG injects results as Tool-role messages

**Severity:** blocker

`MongoDBRAGContextProvider.cs:141` emits `ChatRole.Tool` messages with no preceding tool call. OpenAI-style APIs reject these
or client adapters drop them, so the context never reaches the model. MAF's `TextSearchProvider` uses one `User` message.

### R-035: Use TextSearchProvider for RAG

**Severity:** major

It ships in `Microsoft.Agents.AI`, already a transitive dependency, and provides the on-demand tool mode the spec
requires.

### R-036: RAG filters cannot change per request

**Severity:** major

Only the construction-time `MandatoryFilter` exists, so multi-tenant apps need a provider per tenant or user.

## Session and checkpoint persistence

### R-018: Session GetAsync returns expired sessions

**Severity:** minor

TTL deletion is delayed, so expired documents can still be found.

### R-019: Checkpoint store requires transactions

**Severity:** question

It won't work against a standalone server, which is common for local development.

### R-033: Checkpoint listing downloads full payloads

**Severity:** major

No projection, so `RetrieveIndexAsync` fetches every checkpoint payload to read a few metadata fields.

### R-042: Session store needs an AIAgent on every call

**Severity:** minor

### R-043: Runtime version check targets the wrong assembly

**Severity:** minor

It checks Abstractions, fails at construction, and ADRs 0012 and 0018 describe a session-hosting contract that doesn't
exist.

### R-045: Derive the session store from AgentSessionStore

**Severity:** major

MAF has shipped a public (experimental) `AgentSessionStore` in `Microsoft.Agents.AI.Abstractions` since 1.22.0, so the
"no public session contract" premise behind R-043, the ADRs and the 1.0 blocker no longer holds.

### R-056: Wall-clock deadline tests are flaky

**Severity:** minor

Four tests that race a real clock against a short deadline have failed in CI or locally (2026-12-08):
`MongoDBMemoryIndexAndOwnershipTests.ReadinessDeadlineThrowsStableTimeout` (locally, and on Linux for #51),
`MongoDBRAGIndexManagerTests.WaitUntilVectorSearchIndexReadyThrowsStableTimeoutOnDeadline` (Linux, #50; the deadline expired before the first
poll, so the inner exception was a `TimeoutException` and not the expected `MongoDBIndexException`) and
`MongoDBCheckpointStoreBehaviorTests.RetrieveIndexAsyncAppliesOneOverallRetrievalTimeoutAcrossTheWholeMultiPageOperation` (Evergreen,
Windows `net472` only: two 40 ms delays against a 60 ms timeout, no exception; the coarse Windows timer, about 15 ms, probably ate the 20 ms of
slack), and `MongoDBRAGIndexManagerTests.EnsureHybridSharesOneOverallDeadlineAcrossBothIndexesInsteadOfDoublingIt` (Evergreen, Windows, two
target frameworks: the Vector Search index's own wait outran its 600 ms budget on a stalled host, so the error named the wrong index).

**Mitigated, not fixed:** the four tests now use wide margins (a 300 ms deadline for the readiness tests, 200 ms delays against a 300 ms
timeout for the checkpoint test, and a 3 s budget with a 750 ms poll for the hybrid test), which costs about five seconds of test time. **Proper fix, still to do across the codebase:** give the polling
and timeout code (`BoundedExponentialPolling`, the stores' and providers' retrieval and persistence timeouts, the readiness waits) an injectable
`TimeProvider` and drive the tests with a fake one, so no test depends on wall-clock milliseconds. The other tests with 20 ms deadlines
(`MongoDBMemoryProviderTelemetryTests`, `MongoDBRAGProviderTelemetryTests`, `MongoDBRAGProviderSearchTests`, `MongoDBRAGContextProviderTests`,
`MongoDBCheckpointStoreTelemetryTests` and the other timeout tests in `MongoDBCheckpointStoreBehaviorTests`) wait on an infinite delay, so they
cannot fail this way, but they still take real time and should move to the fake clock with the rest.

## Index management

### R-017: Memory provider has an index-creation method

**Severity:** minor

`MongoDBMemoryProvider.EnsureVectorSearchIndexAsync` creates indexes from a runtime type. ADRs 0006 and 0016 say
runtime providers only validate indexes.

## Ingestion and samples

_Not yet reviewed._

## Tests

### R-005: Test on every shipped TFM

**Severity:** minor

Tests and samples target `net10.0` only, so the `net8.0` and `net9.0` builds only get a package smoke test.

### R-012: Remove the redundant MAF reference from tests

**Severity:** nit

PackageReferences flow through ProjectReference, so the stated reason for it is wrong.

### R-014: Move to xUnit v3

**Severity:** nit

### R-044: No sample or test runs a real agent

**Severity:** major

Nothing drives a `ChatClientAgent` with these providers, which is why R-026 and R-027 went unnoticed.

### R-050: Hand-written test doubles hide server behavior

**Severity:** major

Most coverage runs against `DispatchProxy` doubles that imitate MongoDB, and they miss real behavior (concurrent upserts, the
document size limit, BSON encoding, real duplicate-key errors), so bugs like R-048 and R-049 passed. Move the behavior tests to
Atlas Local, keep a thin fault-injecting wrapper over a real collection for failures, and shrink the doubles to call counts and
timing. Needs a design pass first; tracked with the test-double fidelity slice.

## Build, CI and release

### R-004: Strong-name the assembly

**Severity:** major

Needed if R-003 adds a .NET Framework target. All dependencies are strong-named.

### R-006: Use Directory.Build.props and central package management

**Severity:** minor

### R-007: Add global.json

**Severity:** minor

### R-008: Use the .NET README as the package readme

**Severity:** minor

The package uses the repo-root README, which opens with Python install instructions.

### R-009: Fix package metadata

**Severity:** minor

`Authors` is `mongo`, `Copyright` names an individual, and the URLs point at `mongo/...`.

### R-010: Release tooling is far beyond normal

**Severity:** question

43 PowerShell scripts and 6 workflows for one package.

### R-011: Should the package be split?

**Severity:** question

Users who only want Chat History still get `Microsoft.Agents.AI.Workflows` and `Microsoft.Extensions.AI.Evaluation`.

### R-013: Remove SDK defaults and long csproj comments

**Severity:** nit

## Documentation and ADRs

_Not yet reviewed._

## Upstream issues

Problems in dependencies that we work around or document but can't fix here, to raise with the owning project. IDs
are `U-001`, `U-002`, ... (never reused). Same severities as above; a title and a line or two. None is filed yet.

| ID | Title | Project | Severity |
| --- | --- | --- | --- |
| [U-001](#u-001-in-memory-chat-history-stores-context-provider-messages) | In-memory chat history stores context-provider messages | Agent Framework | major |
| [U-002](#u-002-chatmessagetext-joins-text-parts-with-no-separator) | `ChatMessage.Text` joins text parts with no separator | Microsoft.Extensions.AI | question |
| [U-003](#u-003-nuget-restore-breaks-under-a-symlinked-path) | NuGet restore breaks under a symlinked path | NuGet / .NET SDK | question |

### U-001: In-memory chat history stores context-provider messages

**Severity:** major

`ChatHistoryProvider`'s default store filter only drops `ChatHistory`-sourced messages, so the `InMemoryChatHistoryProvider`
a `ChatClientAgent` creates by default stores `AIContextProvider` output (RAG chunks, memories) and replays it beside a
fresh injection from turn 2. Reproduced on 1.28.0; our workaround is an external-only store filter (L-032).

### U-002: `ChatMessage.Text` joins text parts with no separator

**Severity:** question

Two `TextContent` parts give `"...blue.Blue is..."`. May be intended; worth asking, since `TextSearchProvider` avoids it by
formatting one string.

### U-003: NuGet restore breaks under a symlinked path

**Severity:** question

On macOS a repo copy under `/tmp` (a symlink to `/private/tmp`) loses the test project's project-reference graph, so only
18 of 793 tests were discoverable; `/private/tmp` works. Hit by two reviewers; not yet reduced to a minimal repro.

## Appendix: .NET assembly dependencies

The package ships one assembly, `MongoDB.AgentFramework.dll`. The top group shows its classes, and every other box
is a NuGet dependency. Labels say what each class uses. The runtime call flow is in the next appendix.

```mermaid
flowchart TB
  subgraph Pkg["Classes in MongoDB.AgentFramework.dll (the only assembly this repo ships)"]
    direction LR
    Hist["MongoDBChatHistoryProvider"]
    Mem["MongoDBMemoryProvider"]
    RagCtx["MongoDBRAGContextProvider"]
    Rag["MongoDBRAGProvider"]
    Sess["MongoDBAgentSessionStore"]
    Ckpt["MongoDBCheckpointStore"]
    Idx["Index managers"]
    RagCtx -->|"wraps"| Rag
  end

  subgraph MAF["Microsoft Agent Framework"]
    Wf["Microsoft.Agents.AI.Workflows"]
    AI["Microsoft.Agents.AI"]
    Abs["Microsoft.Agents.AI.Abstractions"]
  end

  MEAI["Microsoft.Extensions.AI.Abstractions"]
  Log["Microsoft.Extensions.Logging.Abstractions"]
  Drv["MongoDB.Driver"]
  Bson["MongoDB.Bson"]

  Hist -->|"base class ChatHistoryProvider"| Abs
  Mem -->|"base class AIContextProvider"| Abs
  RagCtx -->|"base class AIContextProvider"| Abs
  Sess -->|"AIAgent session serialization, version check"| Abs
  Ckpt -->|"base class JsonCheckpointStore, version check"| Wf

  Mem -->|"IEmbeddingGenerator"| MEAI
  Rag -->|"IEmbeddingGenerator"| MEAI
  Pkg -->|"ChatMessage, AIContext"| MEAI
  Pkg -->|"ILogger"| Log
  Pkg -->|"all data access"| Drv
  Idx -->|"search index APIs"| Drv
  Pkg -->|"BsonDocument"| Bson

  Wf --> AI --> Abs --> MEAI
  Drv --> Bson
```

## Appendix: architecture by area

### Chat History

```mermaid
sequenceDiagram
  participant MAF as MAF agent run
  participant H as MongoDBChatHistoryProvider
  participant DB as MongoDB collection

  Note over H: One instance per session. Scope and SessionId come from options, not from AgentSession.
  MAF->>H: ProvideChatHistoryAsync, before the model call
  H->>DB: find messages in scope, sort by sequence descending, limit MaxMessages
  DB-->>H: newest messages
  H-->>MAF: messages in chronological order
  MAF->>H: StoreChatHistoryAsync, after the model call, with request and response messages
  H->>DB: find each message by scoped _id, and stop if all exist
  H->>DB: findOneAndUpdate on the counter document, $inc sequence to reserve a block
  H->>DB: insert reservation document
  H->>DB: insertOne for each new message
  H->>DB: delete reservation document
  Note over H,DB: Retry state is kept in the session StateBag so a retried store reuses the same ids. Errors are thrown, not swallowed.
```

### Memory

```mermaid
sequenceDiagram
  participant MAF as MAF agent run
  participant M as MongoDBMemoryProvider
  participant E as IEmbeddingGenerator
  participant DB as MongoDB collection

  MAF->>M: ProvideAIContextAsync, before the model call
  M->>M: stateFactory(session) gives the search scope
  M->>E: embed the joined message text
  M->>DB: $vectorSearch with the scope filter, limit MaxResults
  DB-->>M: memories with scores
  M-->>MAF: AIContext with recalled messages and ContextPrompt
  MAF->>M: StoreAIContextAsync, after the model call
  M->>M: keep user, assistant and system messages that are not recalled memories
  M->>E: embed them in one batch
  M->>DB: insertMany, unordered, where duplicate keys count as success
  Note over M: Recall and store both fail open by default. They log a warning and continue.
```

### RAG

```mermaid
sequenceDiagram
  participant MAF as MAF agent run
  participant C as MongoDBRAGContextProvider
  participant R as MongoDBRAGProvider
  participant E as IEmbeddingGenerator
  participant DB as MongoDB collection

  MAF->>C: ProvideAIContextAsync, before the model call
  C->>C: join recent user and assistant text into a query
  C->>R: SearchAsync(query)
  opt Hybrid mode, cached for 30s
    R->>DB: buildInfo and $listSearchIndexes to check server version and both indexes
  end
  opt Vector or hybrid mode
    R->>E: embed the query
  end
  R->>DB: aggregate with $vectorSearch, $search or $rankFusion, plus MandatoryFilter
  DB-->>R: chunks with scores
  R-->>C: MongoDBRAGResult list
  C-->>MAF: AIContext with data-only instructions and one cited tool message per result
  Note over C: Fails open for retrieval, embedding and timeout errors. Other errors are thrown.
  Note over R: Apps can also call SearchAsync directly. It always throws on failure.
```

### Session Store

```mermaid
sequenceDiagram
  participant App
  participant S as MongoDBAgentSessionStore
  participant A as AIAgent
  participant DB as MongoDB collection

  Note over S: MAF never calls this store. The constructor rejects Microsoft.Agents.AI.Abstractions outside 1.13 to 1.16.
  App->>S: CreateAsync or SetAsync with agent and session
  S->>A: SerializeSessionAsync(session)
  A-->>S: JSON
  S->>DB: insertOne for create, or findOneAndUpdate with optional version check for set
  App->>S: GetAsync with agent and session id
  S->>DB: find by scoped _id
  S->>A: DeserializeSessionAsync(JSON)
  A-->>S: AgentSession
  S-->>App: MongoDBAgentSessionRecord
```

### Workflow Checkpoint Store

```mermaid
sequenceDiagram
  participant W as MAF workflow runtime
  participant K as MongoDBCheckpointStore
  participant DB as MongoDB collection

  Note over K: The constructor rejects Microsoft.Agents.AI.Workflows outside 1.13 to 1.16.
  W->>K: CreateCheckpointAsync while the workflow runs
  K->>DB: transaction with $inc on the sequence counter and insertOne of the checkpoint
  K-->>W: CheckpointInfo
  W->>K: RetrieveIndexAsync when resuming
  K->>DB: find checkpoints in sequence order, pages of 1000
  K-->>W: CheckpointInfo list
  W->>K: RetrieveCheckpointAsync when resuming
  K->>DB: find by scoped _id
  K-->>W: checkpoint JSON
  Note over K,DB: Transactions need a replica set or sharded cluster.
```

### Index management

```mermaid
flowchart LR
  subgraph Provision["Provisioning: explicit, at deploy or startup, needs index-management privileges"]
    MIM["MongoDBMemoryIndexManager"]
    RIM["MongoDBRAGIndexManager"]
    MEns["MongoDBMemoryProvider.EnsureVectorSearchIndexAsync"]
    Ens["EnsureIndexesAsync on the History, Session and Checkpoint stores"]
  end

  subgraph Runtime["Runtime: read-only checks"]
    Val["ValidateIndexesAsync and Validate...IndexAsync methods, explicit calls only"]
    Hyb["RAG hybrid search, checked before each search, cached for 30s"]
  end

  VS["Vector search indexes"]
  TS["Atlas Search index"]
  BT["Regular indexes: unique scope keys, TTL on expires_at"]

  MIM -->|"create, ensure, update, drop, then poll $listSearchIndexes until READY"| VS
  MEns --> VS
  RIM -->|"same operations"| VS
  RIM --> TS
  Ens -->|"createIndexes"| BT
  Val -->|"$listSearchIndexes or listIndexes, then compare definitions"| VS
  Val --> TS
  Val --> BT
  Hyb --> VS
  Hyb --> TS
```
