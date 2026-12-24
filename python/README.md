# Agent Framework MongoDB for Python

MongoDB integrations for Microsoft Agent Framework.

## Install

The distribution name is `agent-framework-mongodb`; Python imports use
`agent_framework_mongodb`.

```powershell
python -m pip install agent-framework-mongodb
```

This repository has not published the distribution yet. For release-candidate
testing, run the complete non-publishing rehearsal from this directory with Python 3.14:

```powershell
python -m pip install -e ".[dev]"
python scripts\rehearse_release.py
```

It builds and validates wheel and sdist, tests clean local installs, and writes
checksums plus JUnit, JSON, and Markdown reports under `dist\rehearsal`. It has
no upload operation. See the
[release runbook](../docs/release/python-release.md) for promotion, Actions
inputs, compatibility modes, and failure recovery.

Maintainers stage releases on `build/python-packaging-release`; its required
readiness workflows never publish. After reviewed promotion, only a
`python/pyproject.toml` change on `main` starts the manifest-driven Python
release coordinator. Publication still requires every documented governance
variable and protected-environment approval.

Do not install an unverified registry project with this name. The package
requires Python 3.11 or later, Agent Framework Core 1.19.0 or later (but below
2.0), PyMongo 4.18.3 or later (but below 5.0), and OpenTelemetry API 1.45.2 or later
(but below 2.0). Only versions recorded in the
[compatibility evidence](../docs/development/release/python-packaging.md) are
release-tested.

## Choose a feature

| Feature | Preserves | Does not replace | Sample |
| --- | --- | --- | --- |
| Memory | scoped semantic conversation recall | exact replay or authoritative knowledge | [`memory_quickstart.py`](samples/memory_quickstart.py) |
| Chat History | exact ordered supported messages | semantic recall or complete session state | [`history_quickstart.py`](samples/history_quickstart.py) |
| RAG | attributed read-only knowledge results | conversation learning or ingestion | [Vector](samples/rag_vector_quickstart.py), [full text](samples/rag_full_text_quickstart.py), [hybrid](samples/rag_hybrid_quickstart.py) |
| Session Store | complete versioned `AgentSession` snapshots | transcript queries or workflow lineage | [`session_persistence.py`](samples/session_persistence.py) |
| Workflow Checkpoint Store | resumable workflow state and lineage | complete sessions or exact chat replay | [`workflow_checkpoint_resume.py`](samples/workflow_checkpoint_resume.py) |

Applications may combine providers deliberately; provider lifecycles, scopes,
collections, and authorization remain separate.

Provider-agnostic scenario fixtures cover
[parent hydration](samples/rag_parent_document.py),
[on-demand tools](samples/on_demand_retrieval_tool.py),
[workflow retrieval](samples/workflow_retrieval.py),
[Memory with RAG](samples/memory_and_rag.py),
[structured metadata](samples/structured_metadata_retrieval.py), and the
[bounded document loader](samples/document_loader.py). They need no external
model-provider identity; MongoDB-backed execution still requires the documented
deployment and least-privilege credentials.

## Environment and privileges

All samples require `MONGODB_URI` (except ingestion, which uses
`MONGODB_INGESTION_URI`), `MONGODB_DATABASE`, and the feature-specific variables
listed in [`samples/README.md`](samples/README.md). Missing configuration is
reported before network access. Never commit connection strings.

Use separate identities:

- **runtime:** only the feature's required read or scoped persistence operations;
- **provisioner:** explicit index create, update, inspect, and drop operations;
- **sample ingestion:** bounded reads and writes for uniquely prefixed demo data.

Runtime RAG is read-only. Public filters are typed and operator-limited; no
model controls BSON, MongoDB field names, operators, index names, or pipelines.

## Atlas Automated Embedding

Set `automated_embedding_model` on `MongoDBMemoryContextProvider` or
`MongoDBRAGProviderOptions` to use [a model supported by Atlas](https://www.mongodb.com/docs/vector-search/crud-embeddings/automated-embedding/models/).
Omit `embedding_generator` and `vector_dimensions`. The model lives in the
Vector Search index. MongoDB embeds the stored text and the text sent in queries.
See the [embedding mode contract](../docs/spec/features/index-management.md#vector-search-embedding-modes).

```python
from agent_framework_mongodb import (
    MongoDBMemoryContextProvider,
    MongoDBRAGProvider,
    MongoDBRAGProviderOptions,
    MongoDBSearchMode,
)

model = "voyage-4"
memory = MongoDBMemoryContextProvider(
    automated_embedding_model=model,
    connection_string=mongodb_uri,
    user_id="user-123",
    index_name="memory_auto_vector",
)
rag = MongoDBRAGProvider(
    MongoDBRAGProviderOptions(
        mode=MongoDBSearchMode.HYBRID_RRF,
        automated_embedding_model=model,
        vector_index_name="knowledge_auto_vector",
        search_index_name="knowledge_text",
    ),
    connection_string=mongodb_uri,
)
```

Memory indexes its `content` field. RAG uses the first entry in `text_fields`
(`content` by default) for semantic retrieval. Set `automated_embedding_field`
on RAG options to index a different text field. In hybrid mode the full-text
branch uses the existing Search index on `text_fields`.

Provision the `autoEmbed` indexes explicitly with
`ensure_vector_search_index(wait_until_ready=True)` on both providers, and call
`ensure_search_index(wait_until_ready=True)` for hybrid RAG. Use distinct index
names for each embedding mode. `ensure_vector_search_index()` rejects an index
configured for the other mode. Atlas generates embeddings for existing text
when it builds the index. An explicit
change to the model on an Atlas index rebuilds the index and regenerates its
embeddings. Writes become searchable asynchronously. [Atlas model migration](https://www.mongodb.com/docs/voyageai/tutorials/migrate-embedding-model/)

The [automated embedding quickstart](samples/README.md#automated-embedding)
demonstrates Memory and hybrid RAG, including setup for the `:preview` Atlas
Local image. To bring your own embeddings, continue supplying the generator and
matching dimensions, with the connector for your model installed in your app.

## Index provisioning

For development, set `auto_create_indexes=True` on `MongoDBMemoryContextProvider`
or on the options for History, Session Store, Checkpoints, or RAG. The first
data operation creates the collection and any missing indexes. Concurrent
calls share setup. Once setup succeeds, that instance skips it on later calls.
A failed or cancelled setup can be retried on the next call. Timeouts and
transient failures follow the policy of the operation that triggered setup.
Memory and RAG can skip retrieval for that turn. Memory skips persistence
unless `persistence_fail_fast=True`. Direct calls surface the error.
Automatic setup rejects incompatible definitions without replacing them.

The first call waits for MongoDB to accept Search index creation. The build
continues in MongoDB while Memory can store messages. If Memory or single-index
RAG returns no documents during a build, the provider warns once per instance.
Hybrid RAG requires both indexes to be queryable and raises
`MongoDBIndexNotReadyError` immediately if either is still building.
Use explicit provisioning with `wait_until_ready=True` to wait before querying.

Memory provisions its Vector Search index. Its optional administrative and
retention indexes remain separate through `ensure_regular_indexes()` and
`validate_regular_indexes()`.

RAG automatic setup includes the provider filters, parent-child discriminator,
and filter fields from the first search. Later searches validate their own
fields against the index. If different requests need different fields, provision
an index covering all of them before serving traffic.

For up to 10 seconds after MongoDB accepts an automatic RAG index creation,
a search can use the submitted definition for validation while the index
is absent from the listing. The first visible definition takes precedence.
Explicit validation always checks MongoDB directly.

The default for `auto_create_indexes` is `False`. In production, give a separate
provisioning identity
permission to create collections and manage indexes. Explicit create and
ensure methods also work on a new database. Use the following calls in
separate deployment and runtime steps, omitting providers the app doesn't use.

```python
from agent_framework_mongodb import MongoDBIndexSetup

# Deployment step. Explicit ensure can update existing Search definitions.
await MongoDBIndexSetup.ensure_all(
    history=history, sessions=store, checkpoints=checkpoints,
    memory=memory, rag=rag, wait_for_search_indexes=True,
)

# Application startup. Validation is read-only even with automatic setup enabled.
await MongoDBIndexSetup.validate_all(
    history=history, sessions=store, checkpoints=checkpoints, memory=memory, rag=rag,
)
```

Validation raises on the first missing, incompatible, failed, or unready
index. Index errors report the operation, MongoDB error code when available,
and recognized error names. The original driver exception in `__cause__` can
contain commands, filters, or duplicate key values. Avoid exposing chained
tracebacks to users. Memory checks the index when a search returns no
documents, so the runtime identity needs permission to list Search indexes.
A missing index raises `MongoDBIndexMissingError` by default. If an index
disappears after automatic Memory setup, the provider warns once per instance.
RAG validates required indexes before querying.

Run `samples\index_provisioning.py` under a dedicated provisioner identity to
explicitly create/update and wait for RAG Vector Search and Search indexes. Set
`MONGODB_URI`, `MONGODB_DATABASE`, `MONGODB_RAG_COLLECTION`,
`MONGODB_RAG_VECTOR_INDEX`, `MONGODB_RAG_SEARCH_INDEX`, and the positive
`MONGODB_RAG_VECTOR_DIMENSIONS`, then pass `--apply` to acknowledge the explicit
index mutation.

## Memory quickstart

The Memory provider performs scoped semantic conversation recall. It does not
replace exact Chat History or authoritative RAG.

With client-generated embeddings, Memory stores vectors in `content_embedding`
by default. To use a custom field, set `vector_field` to a top-level name
such as `"embedding"` and use the same path in your Vector Search index.
The provider rejects dotted paths and names reserved for memory documents
during initialization. Atlas Automated Embedding always indexes `content`.

```python
memory = MongoDBMemoryContextProvider(
    embedding_generator,
    connection_string=os.environ["MONGODB_URI"],
    database_name=os.environ["MONGODB_DATABASE"],
    collection_name=os.environ["MONGODB_MEMORY_COLLECTION"],
    vector_dimensions=1536,
    application_id="my-app",
    user_id="user-123",
)
await memory.ensure_vector_search_index(wait_until_ready=True)
```

Memory search, metadata listing, and deletion match `application_id`, `agent_id`,
and `user_id` exactly. Each omitted dimension matches documents where that
field is absent or `null`. The provider logs a warning when configured without
`user_id`.
Supply the authenticated user's ID for private memory in a multi-user app.
Search spans sessions within the scope unless you pass `session_id`.

Memory ANN searches default to 20 candidates per requested result, or 60
candidates with `max_results=3`. If you set `num_candidates` explicitly,
requesting more results than that budget raises `MongoDBConfigurationError`.

Conversation text can contain planted instructions or false policy claims.
Automatic recall presents it as untrusted quotes with provenance. Keep policy
in application instructions or a trusted knowledge source, and ask the agent
to say when no authoritative answer is available. If you inject results from
`search()` yourself, quote them as untrusted data because the API returns
their original roles.

Run `samples\memory_quickstart.py` after setting `MONGODB_URI`,
`MONGODB_DATABASE`, and `MONGODB_MEMORY_COLLECTION`. Replace its deterministic
demonstration generator with a production embedding generator whose dimensions
match the configured index. The sample explicitly waits for the index before
storing the message. Pass `--keep` to retain its scoped fixture messages. By
default the sample deletes only its own session. Collection cleanup remains an
administrator decision.

## Chat History quickstart

Chat History preserves the exact ordered transcript for one authorized session. It
does not perform semantic recall or store complete Agent Framework session state.

```python
history = MongoDBHistoryProvider(
    collection,
    options=MongoDBHistoryProviderOptions(
        application_id="my-app",
        agent_id="my-agent",
        session_id="session-123",
    ),
)
await history.ensure_indexes()
```

History stores attachments inline and checks the complete BSON message document
against MongoDB's 16 MiB limit. Set `max_document_size_bytes` in
`MongoDBHistoryProviderOptions` to enforce a lower limit. Oversized messages
raise `MongoDBPersistenceError`. With history loading enabled, incoming
messages selected for storage are checked before the model runs. All stored
messages are checked before a write, including with `load_messages=False`.

Run `samples\history_quickstart.py` after setting `MONGODB_URI`,
`MONGODB_DATABASE`, `MONGODB_HISTORY_COLLECTION`,
`MONGODB_HISTORY_APPLICATION_ID`, `MONGODB_HISTORY_AGENT_ID`, and
`MONGODB_HISTORY_SESSION_ID`. Index creation and session clearing are explicit.

## Session Store quickstart

Session Store persists a complete `AgentSession`, including registered
provider-owned state, for stateless hosting. It is not exact Chat History or a
workflow checkpoint ledger.

```python
from datetime import timedelta

from agent_framework_mongodb import MongoDBSessionStore, MongoDBSessionStoreOptions

store = MongoDBSessionStore(
    connection_string=os.environ["MONGODB_URI"],
    database_name=os.environ["MONGODB_DATABASE"],
    collection_name=os.environ["MONGODB_SESSION_COLLECTION"],
    options=MongoDBSessionStoreOptions(
        tenant_id=os.environ["MONGODB_SESSION_TENANT_ID"],
        application_id=os.environ["MONGODB_SESSION_APPLICATION_ID"],
        agent_id=os.environ["MONGODB_SESSION_AGENT_ID"],
        ttl=timedelta(days=7),
    ),
)
await store.ensure_indexes()
version = await store.create("session-123", session)
version = await store.compare_and_set(
    "session-123",
    continued_session,
    expected_version=version,
)
```

The package publicly exports `MongoDBSessionStore`,
`MongoDBSessionStoreOptions`, `MongoDBVersionedSession`, and
`MongoDBConcurrencyError`. Every operation uses the immutable authorization
scope in its MongoDB filter. Index provisioning and authorized deletion are
explicit. See `samples\session_persistence.py` and
[`docs/development/persistence/python-session-store.md`](../docs/development/persistence/python-session-store.md).

## Workflow Checkpoint Store quickstart

Workflow Checkpoint Store persists immutable resumable workflow history,
including pending approvals, executor state, and parent lineage. It is separate
from complete Session Store snapshots and exact Chat History.
Checkpoints that exceed the 16 MiB BSON document limit raise
`MongoDBPersistenceError` before a sequence is allocated.

```python
from agent_framework_mongodb import (
    MongoDBCheckpointStorage,
    MongoDBCheckpointStorageOptions,
)

checkpoints = MongoDBCheckpointStorage(
    connection_string=os.environ["MONGODB_URI"],
    database_name=os.environ["MONGODB_DATABASE"],
    collection_name=os.environ["MONGODB_CHECKPOINT_COLLECTION"],
    options=MongoDBCheckpointStorageOptions(
        tenant_id=os.environ["MONGODB_CHECKPOINT_TENANT_ID"],
        workflow_name="approval-workflow",
        session_id="run-123",
        ttl=timedelta(days=7),
    ),
)
await checkpoints.ensure_indexes()
workflow = WorkflowBuilder(
    name="approval-workflow",
    start_executor=approval_executor,
    checkpoint_storage=checkpoints,
).build()
```

The package exports `MongoDBCheckpointStorage`,
`MongoDBCheckpointStorageOptions`, `MongoDBCheckpointPage`,
`MongoDBCheckpointClearResult`, and
`MongoDBCheckpointNotFoundError`. The exact `CheckpointStorage` list methods
traverse bounded pages to enumerate the complete run;
`list_checkpoint_page()` exposes one bounded cursor page. `clear_run()` removes
the exact authorized run's checkpoints and sequence counter with acknowledged
counts. Every operation uses the immutable tenant/workflow/session scope.
See `samples\workflow_checkpoint_resume.py` and
[`docs/development/persistence/python-checkpoints.md`](../docs/development/persistence/python-checkpoints.md).

## Vector RAG quickstart

Vector RAG performs read-only retrieval from a pre-ingested knowledge collection.
Its mandatory typed filter is applied inside `$vectorSearch` before candidates
or results are limited.

```python
from agent_framework_mongodb import (
    AndFilter,
    EqualFilter,
    InFilter,
    MongoDBRAGContextProvider,
    MongoDBRAGProvider,
    MongoDBRAGProviderOptions,
    MongoDBSearchMode,
)

direct = MongoDBRAGProvider(
    MongoDBRAGProviderOptions(
        mode=MongoDBSearchMode.VECTOR_ANN,
        vector_dimensions=1536,
        vector_index_name="knowledge_vector",
        text_fields=("content",),
        vector_field="embedding",
        filter=AndFilter(
            EqualFilter("tenant_id", "tenant-123"),
            InFilter("visibility", ("public", "tenant")),
        ),
    ),
    embedding_generator=embedding_generator,
    connection_string=os.environ["MONGODB_URI"],
    database_name=os.environ["MONGODB_DATABASE"],
    collection_name=os.environ["MONGODB_RAG_COLLECTION"],
)
rag = MongoDBRAGContextProvider(direct)
await direct.validate_vector_search_index()
results = await rag.search("tenant isolation")
```

Public filters are typed and bounded; raw dictionaries, BSON, field names,
operators, and pipelines are not accepted as filter input. The package exports
`MongoDBRAGProvider`, `MongoDBRAGContextProvider`, `MongoDBRAGProviderOptions`,
`MongoDBRAGSearchOptions`, `MongoDBRAGParentOptions`, `MongoDBRAGResult`, and
`MongoDBSearchMode`. Vector ANN/ENN, full-text Search, and native hybrid RRF are implemented.
ENN verifies exact-search planning through public MongoDB commands before
embedding and caches the observed capability for a bounded interval; it does
not infer support from an unverified server-version threshold. Only recognized capability
error codes trigger a negative cache entry. Configuration and operational errors
propagate, and the next capability evaluation retries the probe.

Membership values and field-path collections must be explicit lists or tuples;
scalar strings and bytes are rejected rather than split into characters.
Integer filter values must fit BSON int64, and range filters do not treat
booleans as numbers. Repeated configured field paths are normalized once in
first-seen order.

Parent-document mode defaults to a provider-controlled
`record_type == "child"` retrieval predicate. Configure
`MongoDBRAGParentOptions.child_record_field` and `child_record_value` only for a
different safe schema. The field path and non-null scalar value are validated,
the discriminator is required in each active search index, and it is applied
before child candidates are limited. Parent hydration reapplies authorization
but not this child-only predicate.

Run `samples\rag_vector_quickstart.py` after setting `MONGODB_URI`,
`MONGODB_DATABASE`, `MONGODB_RAG_COLLECTION`, `MONGODB_RAG_VECTOR_INDEX`, and
`MONGODB_RAG_TENANT`. The collection must already contain three-dimensional
vectors produced by the sample generator; production dimensions and embeddings
must match the configured index. Explicit index ensure requires provisioner
privileges. Runtime search needs only read/aggregate and Search query privileges.
The sample does not ingest or delete documents.

For ANN searches, `num_candidates` defaults to 20 times the effective vector
search limit, capped at 10,000, following
[MongoDB's recommendation](https://www.mongodb.com/docs/vector-search/query/aggregation-stages/vector-search-stage/).
Set `num_candidates` explicitly to tune recall and latency. Higher values can
improve recall at the cost of increased query latency. The configured value
must be at least the effective vector search limit.

## Full-text RAG quickstart

Full-text RAG queries a pre-ingested collection without generating embeddings.
The complete provider authorization filter and optional per-call relevance
filter are translated into `$search.compound.filter` before `$limit`.

```python
direct = MongoDBRAGProvider(
    MongoDBRAGProviderOptions(
        mode=MongoDBSearchMode.FULL_TEXT,
        search_index_name="knowledge_search",
        text_fields=("content",),
        # Only documented built-in analyzers are accepted; custom definitions
        # are intentionally outside this narrow provider option.
        search_analyzer="lucene.standard",
        filter=EqualFilter("tenant_id", "tenant-123"),
    ),
    connection_string=os.environ["MONGODB_URI"],
    database_name=os.environ["MONGODB_DATABASE"],
    collection_name=os.environ["MONGODB_RAG_COLLECTION"],
)
await direct.validate_search_index()
results = await direct.search("tenant isolation")
```

Run `samples\rag_full_text_quickstart.py` after setting `MONGODB_URI`,
`MONGODB_DATABASE`, `MONGODB_RAG_COLLECTION`, `MONGODB_RAG_SEARCH_INDEX`, and
`MONGODB_RAG_TENANT`. The collection must already contain the configured text
and authorization fields. Explicit Search index ensure requires a provisioner
identity; runtime search is read-only and needs only index inspection,
read/aggregate, and Search query permissions. The sample performs no ingestion
or cleanup.

## Hybrid RAG quickstart

Hybrid RAG combines ANN and full-text input rankings with MongoDB's native
`$rankFusion` reciprocal-rank fusion. Both branches independently apply the
complete typed authorization filter before their candidate limits. MongoDB
deduplicates results by `_id`. With a custom `id_field`, the provider also
keeps only the highest-scoring document for each logical ID.

For both client-generated and Atlas Automated Embedding queries, the provider
caches successful hybrid capability checks and confirmed unsupported results
for `capability_cache_ttl` seconds (default 300). Call
`await provider.validate_capabilities(refresh=True)` to recheck immediately.

Each branch returns up to 50 documents by default. This limit grows to cover
a larger `top_k` or reranking pool. A smaller explicit `num_candidates` caps
both branches if it covers the required results. Increasing `num_candidates`
above the branch limit expands only ANN exploration.

The optional `num_candidates=100` below sets a 2× budget for the 50-document
vector branch. Omit it to use the 20× default of 1,000 candidates. In both
cases, `top_k=5` limits the final fused results.

```python
direct = MongoDBRAGProvider(
    MongoDBRAGProviderOptions(
        mode=MongoDBSearchMode.HYBRID_RRF,
        vector_dimensions=1536,
        vector_index_name="knowledge_vector",
        search_index_name="knowledge_search",
        num_candidates=100,
        top_k=5,
        vector_weight=1.0,
        text_weight=1.0,
        filter=EqualFilter("tenant_id", "tenant-123"),
    ),
    embedding_generator=embedding_generator,
    connection_string=os.environ["MONGODB_URI"],
    database_name=os.environ["MONGODB_DATABASE"],
    collection_name=os.environ["MONGODB_RAG_COLLECTION"],
)
await direct.validate_vector_search_index()
await direct.validate_search_index()
await direct.validate_capabilities()
results = await direct.search("tenant isolation")
```

Run `samples\rag_hybrid_quickstart.py` after setting `MONGODB_URI`,
`MONGODB_DATABASE`, `MONGODB_RAG_COLLECTION`, `MONGODB_RAG_VECTOR_INDEX`,
`MONGODB_RAG_SEARCH_INDEX`, and `MONGODB_RAG_TENANT`. Its deterministic
three-dimensional generator is runnable only with pre-ingested matching vectors;
replace it with the generator used to embed production content. The target must
be MongoDB 8.0 or later with Search, Vector Search, and native `$rankFusion`
enabled. Explicit index ensure needs provisioner privileges. Normal retrieval
needs index inspection, read/aggregate, and Search query privileges and performs
no writes.

## Atlas Native Reranking

Set `rerank_model` on `MongoDBRAGProviderOptions` to enable native reranking in
any search mode, including hybrid RRF. Set `rerank_candidates` to control how
many retrieved chunks Voyage evaluates. If omitted, `rerank_candidates` stays
`None` and each search uses the largest of 20, the provider's `top_k`, and the
per-call `top_k`, capped at `num_candidates` in ANN and hybrid RRF. The
effective `top_k` limits the final results.

```python
options = MongoDBRAGProviderOptions(
    mode=MongoDBSearchMode.FULL_TEXT,
    search_index_name="knowledge_search",
    rerank_model="rerank-2.5",
    rerank_candidates=30,
    top_k=5,
)
```

Keep `top_k <= rerank_candidates <= 1000`. If you override `num_candidates`
in ANN or hybrid RRF, it must cover any explicit `rerank_candidates`. Results and citation
annotations use the final ranking score as `score`. With reranking enabled,
`score` equals `rerank_score` and `score_details` contains `retrieval_score`,
`rerank_score`, and `rerank_model`. Hydrated parents inherit both scores from
their highest-ranked child.

`$rerank` reads the configured `text_fields` directly. Configure fields that
contain text in every candidate document. Atlas rejects a rerank query when a
candidate is missing one of those fields.

Use MongoDB Atlas 9.0 or later with Native Reranking enabled in Project Settings.
The `rerank-3` and `rerank-3-lite` models require a dedicated M10 or higher cluster.
See the [MongoDB requirements](https://www.mongodb.com/docs/vector-search/query/aggregation-stages/rerank/#requirements)
and the [answer comparison sample](samples/README.md#atlas-native-reranking).

## Sample-only incremental ingestion

Runtime RAG is read-only. The separately run
[`samples\incremental_ingestion.py`](samples/README.md) demonstration uses a
dedicated write-capable identity to load only uniquely sample-prefixed source
records, skip unchanged hashes, replace changed records, process tombstones, and
perform prefix-targeted cleanup. It waits for an existing Vector Search index but
never creates one. Prefix reads and cleanup force simple binary collation, and a
Unicode-successor upper bound safely includes supplementary IDs. A duplicate
source-ID preflight fails before any target write.

The sample requires explicit connection, collection, index, model, dimensions,
embedding-factory, and unique-prefix environment configuration and refuses to
write without `--apply`. See [`samples\README.md`](samples/README.md) for the
collection contract, least-privilege split, limits, commands, and cleanup.

## Limitations and release status

- Search modes require compatible MongoDB Search deployment capabilities and
  explicitly provisioned indexes; there is no in-memory downgrade.
- The package does not provide production ingestion, arbitrary MongoDB agent
  tools, model-generated pipelines, fact extraction, or graph behavior.
- Python and .NET preserve equivalent observable behavior but do not claim a
  shared physical stored schema without cross-language fixture evidence.
- Credentialed Search and persistence integration evidence, named publishing
  owners, the PyPI trusted-publishing environment, support/security contacts,
  and the organization signing policy remain external release blockers.
See the [developer packaging guide](../docs/development/release/python-packaging.md)
for artifact policy, API compatibility, dependency evidence, and exact
validation commands.
