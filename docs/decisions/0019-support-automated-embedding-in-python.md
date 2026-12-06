---
status: proposed
contact: sgsshankar
date: 2026-12-06
deciders: [sgsshankar]
informed: [Contributors]
---

# Support Automated Embedding in Python

## Context and Problem Statement

Python Memory and RAG require applications to install an embedding connector, configure a generator, and match its
dimensions to the Vector Search index. INTPYTHON-1204 adds MongoDB Automated Embedding for applications that want
MongoDB to manage embeddings for stored text and queries.

## Considered Options

- Keep application-generated embeddings as the only mode. This keeps configuration and index definitions stable and
  leaves embedding setup and maintenance to each application.
- Offer Automated Embedding as an explicit second mode. This retains the existing client-generated path and adds a
  deployment capability and an index field type to validate.
- Make Automated Embedding the default. This simplifies setup on supported deployments and changes how existing
  callers configure their model, queries, and indexes.

## Decision Outcome

Offer Automated Embedding as an explicit second mode for Python Memory and RAG ANN, ENN, and hybrid RRF. The caller
selects `automated_embedding_model` and omits the client generator and vector dimensions. The Vector Search index
embeds text through an `autoEmbed` field and accepts query text through `$vectorSearch`. Python RAG keeps the existing
Search index and text input for the lexical branch of hybrid RRF.

Existing applications continue to provide the generator and dimensions and use stored vectors and `queryVector`.
Scope filters and explicit index provisioning apply to both modes. RAG continues to read from a pre-ingested
collection. See the [embedding mode contract](../spec/features/index-management.md#vector-search-embedding-modes).

### Consequences

- Applications using a supported deployment can store source text and let MongoDB maintain its embeddings.
- An application selecting a mode must use a matching index. Stored text becomes searchable asynchronously.
- Switching models requires the index change supported by the target deployment and can rebuild embeddings.

## Validation

Verify both index definitions, both query inputs, rejection of mixed configuration, and scoped retrieval. Exercise
the [quickstart](../../python/samples/README.md#automated-embedding) on a compatible deployment for Memory and native
hybrid RAG.
