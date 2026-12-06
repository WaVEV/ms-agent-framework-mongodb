# Index Management

This specification applies to both Memory and RAG index facades and their shared internal index manager.

## Vector Search embedding modes

Python Memory and vector or hybrid RAG support two configurations. Each configuration uses a
`vectorSearch` index with a field that matches its embedding mode.

| | Application-generated embeddings | Automated Embedding |
| --- | --- | --- |
| Application configuration | `embedding_generator` and matching `vector_dimensions` | `automated_embedding_model` with a deployment-supported model |
| Indexed field | Stored vector, indexed as `vector` with `numDimensions` | Stored text, indexed as `autoEmbed` with `modality: "text"` and `model` |
| `$vectorSearch` query input | `queryVector: queryEmbedding` | `query: { text: queryText }` |

The provider MUST reject combining the automated model with a caller generator or dimensions. In automated mode,
MongoDB generates embeddings from indexed text and query text. The provider MUST NOT require the caller to set
`numDimensions` when provisioning the automated index. Both modes support similarity and required filter paths.
Use distinct index names for the two modes when sharing a collection. Ensure MUST reject an existing index configured
for the other mode and identify the need for a different index name.

## RAG index lifecycle

- Assume the knowledge collection is pre-ingested.
- Provide validation helpers for required vector and Search indexes.
- Index creation, document chunking, embedding backfill, and bulk ingestion are deployment concerns, not side effects
  of `before_run` or `ProvideAIContextAsync`.
- Samples may include explicit bootstrap helpers to create a small demonstration collection and indexes.
- Production documentation must explain MongoDB Search index readiness and required privileges.

## Index-management interface

Memory and RAG MAY expose feature-specific facades, but both MUST delegate to one internal index manager with equivalent
operations:

```text
list indexes
inspect named index
validate expected definition (read-only)
ensure expected definition (explicit create/update plus bounded polling)
create index
update index
wait until queryable
drop index
```

The public interface SHOULD use explicit methods such as:

```python
await provider.validate_indexes()
await provider.ensure_indexes(wait_until_ready=True, timeout=timedelta(minutes=10))
```

```csharp
await provider.ValidateIndexesAsync(cancellationToken);
await provider.EnsureIndexesAsync(waitUntilReady: true, timeout, cancellationToken);
```

`validate_*` MUST be read-only. `ensure_*` MUST be an explicit application/deployment action and MUST NOT be called by
agent lifecycle hooks or direct search, **except** through an explicit opt-in development option (`AutoCreateIndexes`,
default `false`). That option exists so a developer can go from an empty database to a working agent without
hand-provisioning indexes; when it is set, the provider MAY ensure its collection and the indexes its configuration
requires on first use, at most once per provider instance, and MUST NOT do so when it is unset. Production deployments
MUST keep index provisioning an explicit, separately privileged operation (see the least-privilege roles below). A
successful create/update command means the asynchronous build was accepted; it does not mean the index is queryable.

Index creation MUST tolerate a collection that does not exist yet: every ensure/create path (explicit or
`AutoCreateIndexes`) creates the backing collection first, so first-run setup on a brand-new database does not fail.

When a search-capable provider's index is missing, a query that would otherwise silently return no results MUST NOT
look like a configured-but-empty store: on the empty-result path the provider checks whether the index it read exists
and raises a clear typed missing-index error (or, with `AutoCreateIndexes` set, logs a warning once) instead of
returning empty results. A one-call startup helper SHOULD validate or provision every configured provider's indexes at
once.

Validation MUST compare every applicable property:

- index name and Search versus Vector Search type
- indexed path and field type (`vector` or `autoEmbed`)
- vector dimensions for application-generated embeddings
- model and text modality for Automated Embedding
- vector similarity
- required vector filter paths
- required Search text paths/analyzers where inspectable
- index `status`
- `queryable == true`

Definition comparison MUST tolerate server-added defaults and unordered BSON object fields while rejecting semantic
differences. Secrets and full index command responses MUST not appear in ordinary logs.

## Index state machine

```mermaid
stateDiagram-v2
    [*] --> Missing
    Missing --> Building: explicit create
    Building --> Ready: status READY and queryable true
    Building --> Failed: server failure or bounded timeout
    Ready --> Building: explicit definition update
    Ready --> Missing: explicit drop
    Failed --> Building: explicit retry or repair
```

Polling MUST:

- use a monotonic deadline
- support cancellation on every request and delay
- use a bounded interval with configurable timeout
- fetch only the named index when the driver/API permits it
- distinguish failed, missing, building, ready-but-not-queryable, and timeout states
- return the final inspected definition on success
- include the index name, last known state, and remediation in errors

Index managers MUST NOT retry a failed definition automatically. Update MUST be explicit because changing a production
index may consume substantial resources or change retrieval behavior.

## Required privileges by operation

Documentation MUST give separate least-privilege guidance for:

| Role/workload | Required operation categories |
| --- | --- |
| RAG runtime | Read/aggregate on knowledge collection and Search query permissions |
| Memory runtime | Read/aggregate/insert on memory collection and Search query permissions |
| Index provisioner | List/create/update/drop Search indexes on approved collections |
| Integration tests | Create/drop test-prefixed collections and indexes in isolated database |

Runtime identities SHOULD NOT receive index-management privileges. Exact built-in/custom MongoDB roles MUST be verified
against the target deployment and documented before package publication.
