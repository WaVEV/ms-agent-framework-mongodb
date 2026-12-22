# Microsoft Agent Framework and how this repository integrates with it

This document explains what Microsoft Agent Framework (MAF) is, which of its extension points this repository
plugs into, why the repository ships separate .NET and Python packages, and how (and whether) it relates to
`Microsoft.Extensions.VectorData` (MEVD). It is based on the repository at the time of writing (`main`,
`7ca92cd`); the file paths cited are the evidence.

## 1. What Microsoft Agent Framework is, and why it exists

MAF is Microsoft's open-source framework for building AI agents and multi-agent workflows, in both .NET and
Python. It is the successor to the agent work done in Semantic Kernel and AutoGen, and it builds on the
`Microsoft.Extensions.AI` (MEAI) abstractions (chat clients, embedding generators) rather than inventing its own
model layer.

It provides, roughly:

| Concept | What it is |
| --- | --- |
| **Agent** | A model plus instructions and tools, invoked with messages. .NET: `AIAgent`. Python: the `agent_framework` agent types. |
| **Session** | The state of one conversation (`AgentSession`): message history plus per-provider state bags. |
| **Context providers** | Hooks that run *before* a model call (inject extra context: memories, retrieved documents) and *after* it (persist results). .NET: `AIContextProvider` / `MessageAIContextProvider`. Python: `ContextProvider` (`before_run` / `after_run`). |
| **History providers** | A specialisation of the above that owns the message transcript. .NET: `ChatHistoryProvider`. Python: `HistoryProvider` (`get_messages` / `save_messages`). |
| **Workflows** | Graph-style orchestration of agents and functions, with checkpoints so a run can be resumed. |
| **Checkpoint storage** | .NET: `JsonCheckpointStore` (abstract, public). Python: `CheckpointStorage`. |
| **Tools / function calling** | Model-invokable functions; a context provider can expose one (for example on-demand retrieval). |

**Why the extension points matter for MongoDB:** MAF deliberately does not own storage. In-memory defaults exist,
but anything durable (conversation history, long-term memory, knowledge retrieval, session snapshots, workflow
resume state) is meant to be supplied by a provider package. That is the gap this repository fills for MongoDB.
`docs/spec/architecture/system.md` states the boundary: this repo owns the adapters between MAF and MongoDB; it
does **not** own the model endpoint, application auth, a production ingestion pipeline, or the MAF runtime.

## 2. The integration points

Each feature is a distinct, non-substitutable capability (README: "none substitutes for another").

| Capability | MAF contract implemented | .NET type | Python type |
| --- | --- | --- | --- |
| Semantic **Memory** (scoped vector recall + write-back) | `AIContextProvider` / `ContextProvider` | `MongoDBMemoryProvider` | `MongoDBMemoryContextProvider` |
| Exact **Chat History** (ordered transcript) | `ChatHistoryProvider` / `HistoryProvider` | `MongoDBChatHistoryProvider` | `MongoDBHistoryProvider` |
| **RAG** (read-only retrieval: vector ANN/ENN, full-text, hybrid `$rankFusion`) | context provider; .NET may compose the sealed `TextSearchProvider` | `MongoDBRAGProvider`, `MongoDBRAGContextProvider` | `MongoDBRAGContextProvider` |
| **Session Store** (whole `AgentSession` snapshots) | Python: `SessionStore`. .NET: *no public contract exists upstream* | `MongoDBAgentSessionStore` | `MongoDBSessionStore` |
| **Workflow Checkpoint Store** | .NET `JsonCheckpointStore`; Python `CheckpointStorage` | `MongoDBCheckpointStore` | `MongoDBCheckpointStorage` |
| **Index management** (explicit provisioning of vector/search indexes) | none (MongoDB-specific facades) | `MongoDBMemoryIndexManager`, `MongoDBRAGIndexManager` | `index_provisioning` module |

Design rules worth knowing (ADRs 0003, 0005, 0006, 0007, 0010):

- **Public contracts only.** Adapters may not reach into non-public MAF surfaces. This is why .NET Session Store is
  "compatibility-blocked": MAF has no public session-hosting persistence interface yet, so the class cannot
  implement a real framework interface and the .NET package cannot claim 1.0.
- **Version floors.** .NET depends on Agent Framework `1.28.0` or later, with no upper bound and no runtime version
  check (D3/D4, L-021/L-022). Python pins `agent-framework-core>=1.13,<2`.
- **Index provisioning is explicit.** Runtime providers validate indexes but never create them; creation is a
  separate, separately-privileged step.
- **RAG is read-only** and never accepts model-generated BSON, filters, field names or pipelines.
- **Fail-open only at the agent-adapter boundary** (retrieval/memory failures should not take down an agent run),
  while direct APIs throw typed exceptions.
- **Callers supply the embedding generator** (MEAI `IEmbeddingGenerator` in .NET; an embedding callable/client in
  Python). The repo does not own model access.

## 3. Why there is a .NET / Python split

MAF itself ships in both languages with *different* public contracts (different base classes, lifecycle method
names, serialization types, and one capability, Session Store, that exists in one language and not the other). A
single codebase cannot implement both, so the repository holds **two independent, idiomatic implementations**:

```
dotnet/   MongoDB.AgentFramework        (NuGet; net8.0 / net9.0 / net10.0; MongoDB.Driver)
python/   agent_framework_mongodb       (PyPI name agent-framework-mongodb; Python >=3.10; pymongo)
```

ADR 0001 chose one external repository (rather than the MAF monorepo or two repos) so MongoDB-specific releases,
security response and parity testing live together; ADR 0004 makes the two packages publish **independently**;
ADR 0009 sets the parity rule: **behavioural parity, not physical parity**.

What the two halves share:

- **Specs and ADRs** under `docs/` (single source of requirements).
- **Language-neutral behavioural fixtures** in `tests/fixtures/` (`memory/scope-filters.json`,
  `rag/contracts.json`). Both test suites read them: `python/tests/contracts/test_*_contract.py` and
  `dotnet/tests/MongoDB.AgentFramework.Tests/{Memory,RAG}/*ContractTests.cs`.
- **Credential-scan tooling** (`scripts/scan_credentials.py`, `.github/scripts/secret-scan.sh`) and the release
  governance model.

What they do not share: no code, no build, no runtime dependency, and no promise of identical BSON.

### Does .NET call Python, or Python call .NET?

**No.** I checked for any bridging (pythonnet, subprocess launches, `clr` imports, process starts, shared native
libraries) in `dotnet/src` and `python/src` and found none; the only hit for "python" in .NET source or vice
versa was an unrelated comment. Neither package depends on the other, and each talks directly to MongoDB through
its own driver (`MongoDB.Driver` / `pymongo`). The CI workflows are separate per language
(`dotnet-*.yml`, `python-*.yml`).

The only cross-language relationship is **through the database and the shared fixtures**:

- **RAG** may be shared: ADR 0009 allows a .NET and a Python app to read the same collection via explicit field
  mappings, since RAG is read-only over pre-ingested data.
- **Memory and Chat History are *not* promised to interoperate.** The physical document shapes can differ, and
  interop is explicitly "not promised until serialization fixtures prove it". Do not point a Python app and a .NET
  app at the same memory or history collection and expect them to read each other's data.

The `.NET` and `Python` sample ingestion helpers are likewise independent re-implementations.

## 4. MEVD (`Microsoft.Extensions.VectorData`)

MEVD is the .NET vector-store abstraction (`VectorStore`, `VectorStoreCollection<TKey,TRecord>`, with
attribute-annotated record types and a filtered vector search), the successor to Semantic Kernel's memory
connectors. Python has no MEVD equivalent in this stack.

**Current state: this repository does not use MEVD.** There is no `Microsoft.Extensions.VectorData` package
reference in any `.csproj` and no reference in any `.cs` file. .NET Memory and RAG use `MongoDB.Driver`
directly (`IMongoCollection<BsonDocument>`, aggregation pipelines, driver search-index APIs). Python uses `pymongo`
directly.

The documents are slightly out of step with that:

| Where | What it says |
| --- | --- |
| `docs/development/foundation/dotnet-contract-research.md` | *Decision as built:* no stable, non-Semantic-Kernel MongoDB connector for MEVD exists, so Memory uses the driver directly instead of taking a preview Semantic Kernel dependency. |
| `docs/spec/packages.md` | *Aspiration:* .NET Memory "SHOULD continue using" MEVD and the MongoDB Vector Store connector where proven, and RAG MUST NOT use it because `$search`, `$rankFusion`, score metadata and post-retrieval enrichment exceed a generic vector-store contract. |
| `.github/dependabot.yml` | Already groups `Microsoft.Extensions.VectorData*` packages, anticipating a dependency. |

So the spec's "continue using" wording is inaccurate: nothing is being continued. The code follows the research
document. The reasoning for RAG not using MEVD is sound and should stay. A generic vector-store interface cannot
express native hybrid rank fusion, full-text search, or scoped filters placed inside `$vectorSearch.filter`, and
the spec requires that VectorData limitations not leak into the public API as MongoDB limitations.

Relationship to MAF's own pieces:

- MEAI (`Microsoft.Extensions.AI.Abstractions`) **is** used: the embedding generator type in .NET is MEAI's.
- If MAF's other providers (for example its in-box vector-backed memory/text-search wiring) are built on MEVD, a
  user who wants MongoDB behind *those* would need the MongoDB MEVD connector (an official one exists in the
  Semantic Kernel connector line, which this repo chose not to depend on). This repo instead offers MongoDB-native
  providers that sit at the MAF layer, not the MEVD layer.

## 5. Open questions and suggested follow-ups

1. **Fix the MEVD wording in `docs/spec/packages.md`** to reflect that the driver is used directly, or decide
   deliberately to add an MEVD-backed Memory path once a stable non-SK MongoDB connector exists. This is the one
   place spec and code disagree on a design-level point.
2. **Cross-language Memory/History interop** is unproven by design. If wanted, add serialization fixtures first
   (ADR 0009's stated precondition).
3. **Compatibility ranges differ** between the two packages (.NET `>=1.28.0`, minimum-only since L-021; Python
   `>=1.13,<2` and observed working with core 1.26).
4. **Repo URL metadata** still points at `mongo/ms-agent-framework-mongodb`, not `mongodb-developer/...`.
5. **Verify the MAF background** in section 1 against current upstream docs before publishing this externally;
   it is written from general knowledge, whereas everything in sections 2 to 4 is checked against this repo.
