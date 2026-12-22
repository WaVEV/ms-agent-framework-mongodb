# Changelog

All notable changes to the `MongoDB.AgentFramework` NuGet package are
documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this package
uses [Semantic Versioning](https://semver.org/) independently from the
Python `agent-framework-mongodb` distribution (see
[compatibility and migration](../docs/spec/compatibility-migration.md)).

Releases are published by Evergreen when a `dotnet-v<version>` tag is pushed;
see [evergreen/README.md](evergreen/README.md).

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
- `MongoDBAgentSessionStore` -- a facade over
  `AIAgent.SerializeSessionAsync`/`DeserializeSessionAsync`; MAF 1.28 provides a
  public `AgentSessionStore` and adopting it is tracked as R-045. See
  [Session Store](../dotnet/README.md#session-store).
- `MongoDBCheckpointStore` -- a real `JsonCheckpointStore` implementation for
  resumable Agent Framework workflow checkpoint state and lineage.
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
- `net11.0` and `net472` (.NET Framework 4.7.2 and later) targets.
- Finalized NuGet package metadata: authors, license (MIT), project/
  repository URLs, tags, release notes, README embedding, symbol packages
  (`.snupkg`), and SourceLink (built into the .NET SDK).
- Deterministic package builds.
- A pre-1.0 Roslyn PublicAPI analyzer baseline
  (`PublicAPI.Shipped.txt`/`PublicAPI.Unshipped.txt`).
- Evergreen packaging and release (`dotnet/evergreen/`), modelled on
  `mongo-mevd-provider`: Windows and Ubuntu test variants, an
  Authenticode-signed (Garasign) package on every commit, and on a
  `dotnet-v*` tag smoke tests against the packed package, NuGet push and
  SSDLC reports. A minimal GitHub Actions pull-request build
  (`dotnet-build.yml`), plus `dotnet-integration.yml` (weekly real-Atlas
  integration tests), `dotnet-security.yml` and
  `dotnet-agent-framework-compatibility.yml`.

### Changed

- Target frameworks are now `net11.0`, `net10.0`, `net8.0` and `net472`; the
  `net9.0` target is dropped (.NET 9 is out of support). Apps on .NET 9 use
  the `net8.0` build.
- The assembly is now strong-named with the MongoDB C# driver's checked-in key
  (`MongoDB.Driver.snk`), giving it public key token `94992a530f44e321` — the
  same identity as `MongoDB.Driver`. The key must never change once published:
  that changes the assembly identity and breaks compiled consumers.
- Dependencies are now minimums with no upper bound: Microsoft Agent Framework
  (`Microsoft.Agents.AI.Abstractions`, `Microsoft.Agents.AI.Workflows`) 1.28.0,
  `Microsoft.Extensions.AI.Abstractions` 10.11.0,
  `Microsoft.Extensions.Logging.Abstractions` 10.0.13, `MongoDB.Driver`
  3.14.1 and `System.Text.Json` 10.0.16 (declared for `net8.0`, which is new,
  and `net472`; on `net10.0` and later it is part of the runtime, so the floor
  cannot protect those apps: they need the 10.0.16 or 11.0.1 runtime for
  GHSA-jhxf-6qff-p2jg). Previously Agent Framework was capped below 1.17.0.
- `MongoDBRAGContextProvider` supplies retrieved chunks as one `User` message
  with a text part and a citation per chunk, instead of one `Tool` message per
  chunk. `MongoDBChatHistoryProvider` stores only `External` request messages by
  default, so injected context (RAG, Memory) is neither stored nor replayed; set
  `StoreInputRequestMessageFilter` to store more.
- `MongoDBChatHistoryProvider` stores each message as the serializer's exact JSON bytes (BSON Binary, schema version 3)
  instead of a parsed BSON document, so numbers and text read back exactly (large `ulong` and `decimal` values used to
  throw, and `1.50`, `-0.0` and `double.Epsilon` came back respelled). Schema version 2 documents are rejected when read:
  clear the session with `ClearMessagesAsync`. Stop old writers before upgrading; a build that reads schema 2 cannot read
  what this one wrote.

### Removed

- The runtime Agent Framework assembly-version check in
  `MongoDBAgentSessionStore` and `MongoDBCheckpointStore` constructors; they no
  longer throw `MongoDBConfigurationException` for Agent Framework 1.17 or later.

### Known limitations

- Session Store does not yet derive from MAF's public `AgentSessionStore`
  (available since MAF 1.22.0 and shipped at the 1.28.0 floor); it remains a
  facade over the public serialization surface, and adopting `AgentSessionStore`
  is tracked as R-045.
- Five sample scenarios from `docs/spec/samples.md`
  (`OnDemandRetrievalTool`, `WorkflowRetrieval`, `MemoryAndRAG`,
  `StructuredMetadataRetrieval`, standalone `MongoDBDocumentLoader`) are not
  yet implemented; see the
  [.NET samples inventory](../docs/development/release/dotnet-samples-inventory.md).

[0.1.0-preview.1]: https://github.com/mongodb/mongo-maf-provider/releases/tag/dotnet-v0.1.0-preview.1
