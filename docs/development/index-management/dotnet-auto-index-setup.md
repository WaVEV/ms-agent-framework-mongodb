# .NET automatic index setup and first-run provisioning

This document describes the .NET portion of the first-run/index-provisioning hardening, governed by the
[index-management specification](../../spec/features/index-management.md) and ADRs
[0006](../../decisions/0006-make-index-provisioning-explicit.md) and
[0016](../../decisions/0016-keep-index-facades-in-runtime-packages.md). It builds on the existing per-feature index
facades (`MongoDBMemoryIndexManager`, `MongoDBRAGIndexManager`) and the providers' own
`EnsureIndexesAsync`/`EnsureVectorSearchIndexAsync` seams.

## Problems addressed

- **Setup failed on a new database.** Search index creation (`createSearchIndexes`) throws when the backing
  collection does not exist yet -- the normal state of a brand-new app. `MongoDBMemoryProvider.EnsureVectorSearchIndexAsync`
  and `MongoDBRAGIndexManager` surfaced this as `MongoDBPersistenceException: ... does not exist`.
- **Missing index failed silently.** Memory and RAG vector/search queries returned 0 results with no error when the
  index was missing, so an agent looked configured but never recalled anything.

## Collection provisioning

`Internal/IndexManagement/MongoDBCollectionProvisioner.EnsureCollectionExistsAsync` is the single place every
provisioning path routes through before creating indexes. It issues `CreateCollection` unconditionally and tolerates
the server's `NamespaceExists` (code 48) as a successful no-op, so it is idempotent and race-safe without a
list-first round trip. Every index Ensure/Create path now calls it first:

- `MongoDBMemoryProvider.EnsureVectorSearchIndexAsync` and `MongoDBMemoryIndexManager.Create*/Ensure*`
- `MongoDBRAGIndexManager.Create*/Ensure*` (each per-index ensure self-provisions; a second create is a tolerated
  no-op)
- The regular-index providers (`MongoDBChatHistoryProvider`, `MongoDBAgentSessionStore`,
  `MongoDBCheckpointStore`) -- their `CreateManyAsync` would auto-create the collection anyway, but they ensure it
  explicitly so first-use behavior is identical across providers.

## Opt-in `AutoCreateIndexes`

Each provider's options class gains `AutoCreateIndexes` (default `false`). When set, the provider ensures its
collection and the indexes its configuration requires on first use, at most once per provider instance (an
`Interlocked`/`<c>Volatile</c>` flag; a failure is not latched so a transient error does not permanently disable the
retry):

- `MongoDBMemoryProviderOptions` -- the Memory collection and Vector Search index, ensured from both `SearchAsync`
  and `StoreAsync`.
- `MongoDBRAGProviderOptions` -- the RAG collection and only the index kinds the configured `SearchMode` reads
  (Vector Search for `VectorAnn`/`HybridRrf`, Search for `FullText`/`HybridRrf`), with definitions derived from the
  configured index/field names, embedding dimensions, and mandatory-filter fields -- matching what
  `ValidateHybridSearchCapabilityAsync` validates.
- `MongoDBChatHistoryProviderOptions` / `MongoDBAgentSessionStoreOptions` / `MongoDBCheckpointStoreOptions` -- the
  regular/TTL indexes, ensured from each provider's operation entry points.

This is deliberately an explicit opt-in: the specification's normative rule that `ensure_*` "MUST NOT be called by
agent lifecycle hooks or direct search" now carries an `AutoCreateIndexes` carve-out for development, and production
deployments keep provisioning explicit and separately privileged.

## Missing index is no longer silent

When `AutoCreateIndexes` is off, the Memory and RAG search paths no longer accept an empty result set against a
missing index: after a search returns zero documents, `ThrowIfIndexMissingAsync` confirms whether the index the mode
reads actually exists (`MongoDBSearchIndexes.FindAsync`) and raises a typed `MongoDBIndexMissingException` naming the
index and the remediation (or, with `AutoCreateIndexes` on, logs a warning once). The check runs only on the
empty-result path, so non-empty searches never pay for the extra inspection, and a legitimately empty result against
an existing index still returns empty without error. The History/Session/Checkpoint regular-index providers are
unchanged here: a missing regular index degrades to a collection scan rather than empty results, and remains covered
by `ValidateIndexesAsync`.

## One-call startup helper

`MongoDBIndexSetup` is a static facade with two optional-parameter methods, so an application passes only the
providers it uses:

- `EnsureAllAsync(history, sessions, checkpoints, memory, rag, waitForSearchIndexes)` provisions every configured
  provider's indexes in sequence (RAG uses `EnsureHybridAsync` when both definitions are present), returning the
  ensured index names.
- `ValidateAllAsync(..., requireReady)` validates every configured provider's indexes at once, throwing on the first
  missing or mismatched index -- an optional startup/health-check gate.

The `MemoryQuickstart` now ensures its Vector Search index before the first write, demonstrating that setup works on
an empty database with one call.
