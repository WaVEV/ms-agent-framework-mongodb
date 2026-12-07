# Changelog

All notable changes to the `MongoDB.AgentFramework` NuGet package are
documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this package
uses [Semantic Versioning](https://semver.org/) independently from the
Python `agent-framework-mongodb` distribution (see
[compatibility and migration](../docs/spec/compatibility-migration.md)).

No version listed below has been published to NuGet.org, and no `dotnet-v*`
git tag has been created. Publishing is gated on
[ADR 0013](../docs/decisions/0013-establish-project-and-publishing-governance.md)
(project and publishing governance), which remains `proposed`. See the
[.NET packaging and release engineering guide](../docs/development/release/dotnet-packaging-release.md)
for full detail.

## [Unreleased]

### Changed

- Widened the verified Microsoft Agent Framework range from `[1.13.0, 1.17.0)` to `[1.13.0, 1.29.0)` for both
  `Microsoft.Agents.AI.Abstractions` and `Microsoft.Agents.AI.Workflows`, after reflection-verifying that the
  `JsonCheckpointStore`, `ChatHistoryProvider`, `AIContextProvider`, and `AgentSession`/`AgentSessionStateBag`
  contracts this package depends on are unchanged through the newest published `1.28.0`. `MongoDBCheckpointStore`
  and `MongoDBAgentSessionStore` no longer fail closed on MAF 1.17-1.28. The `Microsoft.Extensions.AI.Abstractions`
  and `Microsoft.Extensions.Logging.Abstractions` floors rose to `10.11.0`/`10.0.13` to satisfy the 1.28.0
  transitive requirements (still within their existing `< 11.0.0` ceilings). See
  docs/development/release/dotnet-agent-framework-compatibility-matrix.md.

### Added

- Documented the expected `InvalidOperationException` ("Only ConversationId or ChatHistoryProvider may be used")
  raised by MAF's `ChatClientAgent` when a service-managed-history chat client (the OpenAI/Azure OpenAI Responses
  client with stored output, OpenAI Conversations, Foundry agents) is combined with `MongoDBChatHistoryProvider`,
  with the three resolutions (disable stored output, drop the provider, or set
  `ChatClientAgentOptions.ThrowOnChatHistoryProviderConflict = false`). See the
  [.NET Chat History developer guide](../docs/development/history/dotnet-history.md).

- Native reranking for `MongoDBRAGProvider`: `MongoDBRAGProviderOptions.EnableReranking`,
  `RerankModel` (default `rerank-2.5`), and `RerankCandidateCount` append MongoDB's native `$rerank` stage
  (Atlas Native Reranking, GA on MongoDB Atlas with MongoDB 9.0+; requires Native Reranking enabled in Project
  Settings) after VectorAnn, FullText, and HybridRrf retrieval. `MongoDBRAGResult.RerankScore` surfaces the
  rerank score, and `ScoreDetails` carries `{ retrievalScore, rerankScore, rerankModel }`.
  `ValidateRerankCapabilityAsync` fails fast with a clear capability error on unsupported deployments (server
  older than 9.0, self-managed/Atlas Local, or the feature disabled), as does a recognized server rejection of
  `$rerank` at retrieval time. VectorEnn is excluded (exact search cannot over-fetch a rerank candidate pool).
  See the `RAGReranking` sample for a side-by-side quality comparison.
- Opt-in automatic index provisioning for development: `AutoCreateIndexes` on
  `MongoDBMemoryProviderOptions`, `MongoDBRAGProviderOptions`, `MongoDBChatHistoryProviderOptions`,
  `MongoDBAgentSessionStoreOptions`, and `MongoDBCheckpointStoreOptions` creates the provider's collection (when
  missing) and the indexes its configuration requires on first use. All explicit index Ensure/Create paths
  (`MongoDBMemoryIndexManager`, `MongoDBRAGIndexManager`, `MongoDBMemoryProvider.EnsureVectorSearchIndexAsync`,
  and the History/Session/Checkpoint `EnsureIndexesAsync`) now create the backing collection first, so first-run
  setup no longer fails on a brand-new database.
- Missing-index detection on the Memory and RAG search paths: a query that would previously return empty results
  against a missing Vector Search/Search index now raises a clear `MongoDBIndexMissingException` (or, with
  `AutoCreateIndexes` set, logs a warning once) instead of looking like a configured-but-empty store.
- `MongoDBIndexSetup.EnsureAllAsync`/`ValidateAllAsync`: an optional one-call startup helper that provisions or
  validates every configured provider's indexes at once.

## [0.1.0-preview.1]

Pre-1.0 preview. This is **not** a first stable release and does not
establish a public API compatibility baseline in the SemVer sense -- see
[PublicAPI baseline (pre-1.0)](../docs/development/release/dotnet-packaging-release.md#publicapi-baseline-pre-10).

### Added

- `MongoDBMemoryProvider` (`AIContextProvider`) and `MongoDBMemoryIndexManager`
  for scoped semantic conversation recall over MongoDB Vector Search.
- `MongoDBChatHistoryProvider` (`ChatHistoryProvider`) for lossless, ordered
  exact chat-history replay.
- `MongoDBRAGProvider` (VectorAnn/ENN, FullText, HybridRrf), typed
  `MongoDBRAGFilter`, `MongoDBRAGContextProvider`, and
  `MongoDBRAGIndexManager` for read-only authoritative knowledge retrieval.
- `MongoDBAgentSessionStore` -- a compatibility-blocked facade over
  `AIAgent.SerializeSessionAsync`/`DeserializeSessionAsync` pending a public
  upstream session-hosting persistence contract. See
  [Session Store](../dotnet/README.md#session-store).
- `MongoDBCheckpointStore` -- a real `JsonCheckpointStore` implementation for
  resumable Agent Framework workflow checkpoint state and lineage.
- Finalized NuGet package metadata: authors, license (MIT), project/
  repository URLs, tags, release notes, README embedding, symbol packages
  (`.snupkg`), and SourceLink (`Microsoft.SourceLink.GitHub`).
- Deterministic, reproducible package builds and an automated
  package-content allowlist test guaranteeing no sample/test/internal
  assembly ever leaks into the shipped package.
- A pre-1.0 Roslyn PublicAPI analyzer baseline
  (`PublicAPI.Shipped.txt`/`PublicAPI.Unshipped.txt`).
- A clean, isolated NuGet consumer smoke test constructing every public
  feature area from the packed `.nupkg`.
- SHA-pinned CI workflows: `dotnet-quality.yml` (restore/format/build/test/
  pack/package-smoke/sample builds), `dotnet-integration.yml` (credentialed
  MongoDB integration test categories, gated, never on `pull_request`),
  `dotnet-sbom-provenance.yml` (credential-free SPDX + CycloneDX SBOM,
  checksum manifest; holds no elevated permissions and is safe against
  untrusted fork pull requests), and `dotnet-release-attestation.yml`
  (custom SLSA v1.0 provenance attestation binding the attested package to an
  independently ancestry-validated commit SHA, triggered exclusively by
  `workflow_run` reacting to `dotnet-sbom-provenance.yml` so its privileged
  job graph is always sourced from the default branch; rebuilds and
  re-verifies the package fresh from that validated commit before generating
  and attesting the predicate; documented-but-disabled NuGet signing step).

### Known limitations

- Session Store cannot yet implement a real framework interface (no public
  upstream contract exists); the package cannot claim a 1.0 release while
  this remains true.
- No owner-confirmed publishing identity, security contact, support
  channel, or signing certificate exists yet (ADR 0013 `proposed`).
- Five sample scenarios from `docs/spec/samples.md`
  (`OnDemandRetrievalTool`, `WorkflowRetrieval`, `MemoryAndRAG`,
  `StructuredMetadataRetrieval`, standalone `MongoDBDocumentLoader`) are not
  yet implemented; see the
  [.NET samples inventory](../docs/development/release/dotnet-samples-inventory.md).

[Unreleased]: https://github.com/mongo/ms-agent-framework-mongodb/compare/dotnet-v0.1.0-preview.1...HEAD
[0.1.0-preview.1]: https://github.com/mongo/ms-agent-framework-mongodb/releases/tag/dotnet-v0.1.0-preview.1
