# .NET Vector RAG (ANN/ENN) direct search and context adapter

> **Dated (2026-12-02):** this page describes the Agent Framework 1.13.0 floor, the `[1.13.0, 1.17.0)` range
> and the runtime version gate. Floors are now minimum-only on 1.28.0 and the gate was removed (L-021 to L-023 in
> the [decision log](../../worklog.md); [`dotnet/AGENTS.md`](../../../dotnet/AGENTS.md)). Kept as background.

This document describes the .NET portion of implementation-map
[slice 8](../../spec/implementation-map.md), governed by the
[RAG specification](../../spec/features/rag.md), the
[interface contract](../../spec/interfaces.md), and ADR rationale
[0002](../../decisions/0002-separate-memory-history-rag-and-persistence.md),
[0007](../../decisions/0007-use-typed-filters-and-native-search-pipelines.md), and
[0011](../../decisions/0011-release-features-through-staged-quality-gates.md). It builds directly on the public
contracts and typed filter AST from [slice 6](dotnet-rag.md). The ADRs remain proposed and do not override the
specification.

This slice adds live `VectorAnn`/`VectorEnn` retrieval through `MongoDBRAGProvider.SearchAsync` and a before-invoke
`MongoDBRAGContextProvider` adapter. It intentionally does **not** implement `FullText` or `HybridRrf` modes, Vector
Search index provisioning, on-demand retrieval tools, or a `TextSearchProvider` composition adapter. Those remain
later implementation-map slices (10, 12, 13). `FullText` is now implemented in
[slice 10](dotnet-rag-full-text-search.md), which builds directly on this slice's `SearchAsync`/context-adapter seams
and reuses this document's result-mapping, cancellation, and citation sections unchanged.

## Public surface

- `MongoDBRAGProvider` (`dotnet/src/MongoDB.AgentFramework/RAG/MongoDBRAGProvider.cs`) — a sealed,
  `IAsyncDisposable` provider with four constructor overloads mirroring `MongoDBMemoryProvider` exactly: injected
  `IMongoDatabase`, injected `IMongoCollection<BsonDocument>`, injected `IMongoClient`, and a connection-string
  constructor. Injected clients/databases/collections/embedding generators remain caller-owned; only a client
  created by the connection-string constructor is disposed by `DisposeAsync` (`OwnsClient` reports this). Unlike
  Memory, `MongoDBRAGProviderOptions` is a required constructor parameter — RAG has no scope/state concept, and
  `SearchMode` has no sensible default.
- `SearchAsync(string query, CancellationToken cancellationToken = default)` — the sole direct retrieval seam. It
  embeds `query` with the caller-provided `IEmbeddingGenerator<string, Embedding<float>>`, builds and executes a
  `$vectorSearch`-first aggregation pipeline, and returns an immutable `IReadOnlyList<MongoDBRAGResult>`.
- `MongoDBRAGContextProvider` (`dotnet/src/MongoDB.AgentFramework/RAG/MongoDBRAGContextProvider.cs`) — a before-invoke
  `AIContextProvider` that composes a `MongoDBRAGProvider` (composition, not inheritance; the adapter never owns or
  disposes the composed provider) and maps results into one attributed `ChatRole.User` message.
- `MongoDBRAGContextProviderOptions` (`Instructions`, `MaxRecentMessages`) — immutable-copy options for the adapter,
  following the same `Validate()`/internal `Copy()` pattern as every other options type in this package.

## `TextSearchProvider` compatibility blocker

Per `docs/spec/features/rag.md`, `MongoDBRAGContextProvider` should compose the framework's `TextSearchProvider` seam
when it is available and proven compatible. The `Microsoft.Agents.AI.Abstractions` version this project's dependency
range actually resolves to is **1.13.0** (confirmed via `project.assets.json`, not a newer type catalog that may be
documented elsewhere), and this version does not expose a `TextSearchProvider` type at all. Per the specification's
documented fallback ("a dedicated adapter must preserve the same information through its own result/context path"),
`MongoDBRAGContextProvider` is built directly on the public `AIContextProvider` seam instead, with the blocker
recorded in the class's XML `<remarks>`. Revisit this composition once a resolved package version exposes
`TextSearchProvider`.

Even without composing `TextSearchProvider` itself, the adapter matches its citation/context formatting semantics
(rag.md 364-373) using the framework's standard `Microsoft.Extensions.AI.CitationAnnotation` — the same public
annotation type `Microsoft.Extensions.AI.Abstractions` 10.7.0 exposes independently of
`Microsoft.Agents.AI.Abstractions` — attached to a `TextContent`'s `Annotations`, so a citation's `Title`
(`SourceName`) and `Url` (`SourceUrl`, parsed only when it is a valid absolute URI) are visible to the model through
the same standard shape a composed adapter would produce. Per rag.md 369-372, `TextSearchResult` has no first-class
score/metadata; since this adapter is not a `TextSearchResult`-based composition, the complete `MongoDBRAGResult` is
placed directly in `CitationAnnotation.RawRepresentation` (the closest standard analogue to the specification's
`TextSearchResult.RawRepresentation` requirement) as well as in `AdditionalProperties[ResultKey]`, so score, metadata,
ID, and raw BSON all remain reachable without inventing a narrower, lossy representation.

## Connection-string constructor exception safety

The connection-string constructor validates every argument that does not require a MongoDB client (`options` —
including calling `MongoDBRAGProviderOptions.Validate()` directly, not only implicitly through the chained
collection constructor's `Copy()` — `vectorDimensions`, `embeddingGenerator`, `databaseName`, `collectionName`)
**before** creating one, so a validation failure never creates a client with nothing left to dispose it. Calling
`Validate()` directly matters because the chained collection constructor only validates `options` indirectly
through `Copy()` (which calls `Validate()` internally), and that call happens after `Connect` has already handed
off an owned, live client — an invalid-but-non-null `options` (for example, an out-of-range `TopK`) would otherwise
still reach the client factory before failing. Only after all of this validation succeeds does the private
`Connect` helper create the owned client and resolve the database/collection; if that later step throws (for
example, the driver rejecting a database/collection name), `Connect` disposes the just-created client itself before
rethrowing — no `MongoDBRAGProvider` instance is ever returned to the caller in that case, so the constructor is the
only place that can prevent the leak. An internal-only constructor overload accepting a `Func<string, IMongoClient>?
clientFactory` (mirroring `MongoClientFactory.FromConnectionString`'s existing override parameter) lets
`MongoDBRAGProviderLifecycleTests` substitute a client whose `GetDatabase` call fails, or assert the factory is
never invoked at all for an argument/options validation failure, proving both without needing a live MongoDB
deployment. `Validate()` is read-only, so calling it once in `Connect` and again inside `Copy()` is redundant but
harmless — it does not change what gets validated or how many times `options` itself is mutated (never).

## ANN/ENN pipeline

`Internal.RAGPipelineBuilder` (internal, exercised through `InternalsVisibleTo`) builds the shared pipeline for both
vector modes, using the typed `MongoDB.Driver` `PipelineStageDefinitionBuilder.VectorSearch<BsonDocument>` builder
for the `$vectorSearch` stage itself (per the specification's "typed builders for supported stages" rule), and plain
BSON for the two trailing stages the driver has no dedicated builder for:

1. `$vectorSearch` — `index` (`VectorIndexName`), `path` (`VectorFieldName`), `queryVector` (the embedded query),
   `limit` (`TopK`), `filter` (the translated `MandatoryFilter`, entirely omitted when there is no effective filter),
   and either `numCandidates` (ANN) or `exact: true` (ENN, with `numCandidates` always omitted — the two are mutually
   exclusive by construction; `RAGPipelineBuilder.BuildVectorSearchPipeline` throws
   `MongoDBConfigurationException` if both are supplied). The mandatory filter is placed **inside** this stage, not
   applied afterward, so authorization/tenancy narrows the candidate set MongoDB itself searches.
2. `$set` — captures MongoDB's native `{ $meta: "vectorSearchScore" }` under the reserved
   `Internal.FieldPath.ReservedScoreAlias` (`_ragScore`) alias.

The pipeline intentionally does **not** include a trailing `$project` stage: an earlier revision narrowed the result
to the configured field mappings there, which silently discarded any original document field the mapping
configuration did not name, breaking the guarantee that `MongoDBRAGResult.RawDocument` preserves the complete
original document. `MongoDBRAGProvider.MapResult` instead reads and validates the reserved score alias directly from
the unmodified cursor document, then removes that one internal key from a copy before constructing the public
`MongoDBRAGResult` (whose constructor deep-clones its input), so every other original field survives and the
internal alias never leaks into `RawDocument`.

### ANN candidate default

When `NumCandidates` is not explicitly configured for `VectorAnn`, `MongoDBRAGProvider` computes
`Math.Min(MaxNumCandidates, Math.Max(TopK * 10, 100))` — a conventional ANN heuristic (oversample by 10x, with a
100-candidate floor so small `TopK` values still get a reasonable candidate pool) bounded by the same
`MongoDBRAGProviderOptions.MaxNumCandidates` ceiling used for explicit configuration.

## Result mapping

`MongoDBRAGProvider.MapResult` resolves each configured field path against the (unnarrowed) document with
`Internal.FieldPath`:

- **Id** — resolved with the throwing `FieldPath.Resolve` (a missing ID is a mapping defect, not an optional field)
  and converted from its BSON type (`String`, `ObjectId`, `Int32`, `Int64`, `Double`) to a `string`; any other BSON
  type throws `MongoDBMappingException`.
- **Text** — resolved with `FieldPath.Resolve`; a non-string value throws `MongoDBMappingException`.
- **Score** — read from the reserved `Internal.FieldPath.ReservedScoreAlias` (`_ragScore`) field and validated by
  `MapScore`: a missing field, a non-numeric BSON type, or a non-finite (`NaN`/`Infinity`) numeric value all throw
  `MongoDBMappingException` rather than silently defaulting to `0.0` — a fabricated score would corrupt result
  ranking for callers without any visible signal. The alias is then removed from a copy of the document before that
  document becomes `RawDocument`, so the internal alias never leaks into the public result.
- **SourceName/SourceUrl** — resolved with the non-throwing `FieldPath.TryResolve`; a missing path or a non-string
  value both produce `null` rather than throwing, since these are optional per the specification.
- **Metadata** — each configured `MetadataFieldNames` entry resolved with `FieldPath.TryResolve`; absent entries are
  skipped rather than included as `null`.
- **RawDocument** — the complete original document (minus the reserved score alias, stripped as described above) is
  passed to the `MongoDBRAGResult` constructor, which deep-clones it (see [slice 6](dotnet-rag.md)).

## Errors and cancellation

- `RequireSupportedMode()` is checked **before** any embedding call or network round-trip, so an `HybridRrf`
  configuration fails fast with `MongoDBCapabilityException` rather than partially executing. `VectorAnn`,
  `VectorEnn`, and `FullText` (see [slice 10](dotnet-rag-full-text-search.md)) are all accepted here.
- Embedding failures and invalid vectors (dimension mismatch, non-finite values) surface as
  `MongoDBEmbeddingException` through the shared `Internal.EmbeddingValidator`, reused unchanged from Memory.
  `MongoDBEmbeddingException` inherits `MongoDBRetrievalException`, which the fail-open catch list treats uniformly.
- `MongoException` thrown by `AggregateAsync` is translated to `MongoDBRetrievalException`, preserving the driver
  exception as `InnerException`.
- `OperationCanceledException` and `MongoDBMappingException` always propagate unchanged — cancellation and mapping
  defects are never fail-open conditions.
- `SearchAsync` wraps `SearchCoreAsync` in the same `WithDeadlineAsync` helper Memory uses: when
  `MongoDBRAGProviderOptions.RetrievalTimeout` is configured, a linked, timeout-bounded token drives the operation
  and an internally-triggered cancellation (one the caller's own token did not request) is translated to
  `MongoDBTimeoutException`.
- No write operation of any kind is issued by `SearchAsync` or the pipeline it builds — retrieval is entirely
  read-only, verified directly in `MongoDBRAGProviderSearchTests`.

## `MongoDBRAGContextProvider` before-invoke adapter

`ProvideAIContextAsync` builds the search query from `context.AIContext.Messages`, filtered to only non-empty
`ChatRole.User`/`ChatRole.Assistant` messages that do **not** carry the `MongoDBRAGContextProvider.GeneratedTagKey`
(`_rag_generated`) marker, then optionally windowed to the most recent `MaxRecentMessages` via `.TakeLast` — in that
order. Filtering before windowing matters: `System`/`Tool` framing messages and this adapter's own previously
generated messages must never seed a later turn's query (a self-retrieval feedback loop, where a retrieved chunk
gets re-embedded and re-retrieved), and windowing the *unfiltered* message list first could otherwise leave the
window landing entirely on such messages, producing an empty query even when real conversation turns exist just
before them.

The results map to one `ChatRole.User` `ChatMessage` with a `TextContent` per `MongoDBRAGResult` (R-026: a
`Tool`-role message with no preceding tool call is rejected or dropped by chat APIs). MAF's `TextSearchProvider` also
injects a `User` message, but as one formatted string; this adapter keeps a part and a citation per chunk instead. The
earlier design chose `Tool` so retrieved chunks would read as data, never as instructions. A `User` message gives up
that separation, so chunk text should be treated as untrusted input, as with any retrieved content.

Each `TextContent` carries a standard `Microsoft.Extensions.AI.CitationAnnotation` (`Title` from `SourceName`, `Url`
from `SourceUrl` when it parses as an absolute URI, `RawRepresentation` set to the complete `MongoDBRAGResult`, which
keeps `Metadata` and `RawDocument` reachable). The content's `AdditionalProperties` carries `_rag_id`, `_rag_score`,
`_rag_source_name` and `_rag_source_url`. The message's own `AdditionalProperties` carries only `GeneratedTagKey`
(`_rag_generated`, `true`). `ChatMessage.Text` concatenates the parts with no separator, so read `Contents` for
individual chunks; chat clients send the parts separately. Nothing the framework serializes holds a `MongoDBRAGResult`
or BSON value (R-047), and `RawRepresentation` is ignored by serializers, so it does not survive a session
round-trip. `Instructions` is a fixed, provider-configured framing sentence that never contains chunk content, so a
prompt-injection attempt embedded in a chunk cannot alter the framing instructions themselves.

Chat history. The framework tags the message as coming from an `AIContextProvider`.
`MongoDBChatHistoryProvider` leaves such messages out of stored history by default (R-027). Agent Framework's own
`InMemoryChatHistoryProvider`, which a `ChatClientAgent` creates when none is set, stores them, so the chunk is
replayed next to a fresh injection from the second turn on. Set its
`InMemoryChatHistoryProviderOptions.StorageInputRequestMessageFilter` to keep only `External` messages
(`InMemoryHistoryInteropTests` pins this).

Query building. In a `ChatClientAgent` run the base `AIContextProvider` passes only the current turn's external
messages to `ProvideAIContextAsync`, so the query is built from the user's message and never from earlier turns or
earlier injections. The `_rag_generated` exclusion, the role filter and `MaxRecentMessages` above matter when the
adapter is called directly with a longer message list.

Fail-open behavior mirrors ADR 0010/Memory exactly: only `MongoDBRetrievalException`, `MongoDBEmbeddingException`,
and `MongoDBTimeoutException` are caught (logged as a warning, then an empty `AIContext` is returned).
`MongoDBCapabilityException`, `MongoDBConfigurationException`, and `OperationCanceledException` always propagate.
An empty/whitespace-only query short-circuits before calling `SearchAsync` at all (verified by asserting no
aggregate pipeline stage is recorded). `StateKeys` returns `[]` — RAG retrieval is stateless per call, so there is
no persisted fallback-ID concept as in Memory.

> **Test-writer note:** the base `AIContextProvider.InvokingAsync` wrapper merges the original input
> `context.AIContext.Messages` into its returned `AIContext.Messages`, not just what `ProvideAIContextAsync` itself
> returns. Assertions on the merged result must use `Assert.Contains`/`Assert.DoesNotContain` rather than
> `Assert.Single`/`Assert.Null`, matching `MongoDBMemoryBehaviorTests`.

## Verification

Tests live under `dotnet/tests/MongoDB.AgentFramework.Tests/RAG/` and were written test-first (red before green):

- `FieldPathTests` — added `TryResolve` coverage (present/nested value, missing segment, non-document intermediate).
- `RAGPipelineBuilderTests` — exact ANN/ENN `$vectorSearch` stage shape, filter omission, `exact`/`numCandidates`
  mutual exclusivity, stage ordering, and asserts the pipeline has exactly two stages with **no** trailing
  `$project` stage, so the complete document survives to `MapResult`.
- `MongoDBRAGProviderLifecycleTests` — constructor ownership (injected vs. connection-string), vector-dimension
  validation, invalid-options rejection, null-argument rejection across all four constructors, argument and
  **options** validation running before a client is created (proven with an internal `clientFactory` test seam
  that must never be invoked, including for an invalid-but-non-null `options` such as an out-of-range `TopK`), and
  disposal of the owned client when a later step (resolving the database/collection) fails.
- `MongoDBRAGProviderSearchTests` — ANN/ENN filter-in-stage placement, `numCandidates`/`limit`/`exact` wiring,
  capability gating before any embedding/network call, empty-query rejection, embedding dimension/finiteness
  validation, missing-ID/missing-text mapping errors (each fixture now includes a valid `_ragScore` so the test
  actually exercises the ID/text mapping path rather than failing earlier on score validation), missing-optional-
  field-produces-null mapping, missing/non-numeric/non-finite `_ragScore` mapping errors, complete raw-document
  preservation with the reserved score alias stripped, `MongoException` translation, cancellation propagation,
  timeout translation, and a no-write-operations guarantee.
- `MongoDBRAGContextProviderTests` — attributed message shape, standard `CitationAnnotation` (`Title`/`Url` from
  `SourceName`/`SourceUrl`, absent `Url` for a missing/invalid source URL) with the complete `MongoDBRAGResult` in
  `RawRepresentation`, empty-query short-circuit, empty-results handling, fail-open behavior for
  retrieval/embedding/timeout failures, capability-error and cancellation propagation, recent-message window
  limiting, query selection restricted to non-empty User/Assistant messages, exclusion of provider-generated
  (tagged) messages proving no self-retrieval, `MaxRecentMessages` windowing applied after filtering rather than
  before, and complete result/metadata/raw-document preservation via `AdditionalProperties`.
- `MongoDBRAGContractTests` — a language-neutral-style contract test (there is no Python RAG implementation yet to
  share a JSON fixture with) asserting that a multi-branch AND/OR `MandatoryFilter` is completely translated inside
  the `$vectorSearch` stage for both ANN and ENN.
- `MongoDBRAGIntegrationTests` — a credential-gated `integration-rag` test. Because index provisioning is out of
  scope for this slice, it targets a fixed, operator-provisioned collection/index pair
  (`MONGODB_RAG_COLLECTION`/`MONGODB_RAG_VECTOR_INDEX`, both with defaults) rather than creating its own index per
  run, and only ever inserts/deletes documents whose IDs carry a unique, test-owned prefix. It also asserts, against
  a real MongoDB deployment, that `RawDocument` preserves a field the mapping configuration never names
  (`tenant_id`) and never contains the reserved `_ragScore` alias. See
  [Deterministic ANN/ENN readiness polling (review fix)](#deterministic-annenn-readiness-polling-review-fix) below
  for how it avoids Atlas indexing-lag flakiness and a vacuous isolation assertion.

## Deterministic ANN/ENN readiness polling (review fix)

`$vectorSearch`'s approximate (ANN) index and an exact-scan (ENN) `$vectorSearch` query can become consistent with a
just-completed `InsertManyAsync` at different times, so a query issued immediately after insert can intermittently
miss a document that Atlas has not finished indexing/replicating yet — exactly the same class of flakiness already
fixed for FullText search (see
[dotnet-rag-full-text-search.md](dotnet-rag-full-text-search.md#deterministic-fulltext-sampleintegration-tests-review-fix)).
`MongoDBRAGIntegrationTests.VectorAnnAndEnnSearchIsolateTenantsOnAPreProvisionedIndex` now polls readiness for ANN
and ENN **independently** (two separate unfiltered `readinessProvider` instances, one per search mode, each with its
own bounded 30-second/1-second-interval `PollUntilSearchableAsync` deadline) before ever asserting on the
tenant-A-scoped provider's results for that mode. Each readiness poll requires **both** the included tenant's
document and the excluded tenant's document to be searchable — not just the included one — because otherwise the
subsequent `Assert.DoesNotContain(..., tenantBId)` isolation assertion could pass vacuously merely because tenant
B's document was never indexed/searchable in the first place, rather than because the `MandatoryFilter` actually
excluded it. Only once both tenants' documents are confirmed searchable for a given mode does the test poll the
tenant-A-scoped provider for tenant A's document and assert tenant B is excluded. As with FullText, polling exists
only in this test, never in the production `MongoDBRAGProvider.SearchAsync` path.

Run:

```powershell
dotnet test dotnet\MongoDB.AgentFramework.slnx --filter "FullyQualifiedName~RAG"
dotnet test dotnet\MongoDB.AgentFramework.slnx
```

The sample at `dotnet/samples/RAGQuickstart/` seeds a small two-document knowledge collection, runs
`MongoDBRAGProvider.SearchAsync` directly, and runs `MongoDBRAGContextProvider.InvokingAsync` to show the attributed
before-invoke context. It requires `MONGODB_URI`/`MONGODB_DATABASE` and a pre-provisioned Vector Search index (see
the sample's header comment) since this slice does not provision indexes.

## Deferred to later slices

- `HybridRrf` retrieval mode (slice 12).
- Vector Search index provisioning/`EnsureVectorSearchIndexAsync`-equivalent for RAG (slice 13).
- The `TextSearchProvider` composition/citation adapter, once a resolved package version exposes it.
- On-demand retrieval tool exposure and structured `MetadataQueryPlan` retrieval.
- Cross-language contract fixtures — no Python RAG implementation exists yet.
