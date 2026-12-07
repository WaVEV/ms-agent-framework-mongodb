# .NET native reranking ($rerank) for RAG

This document describes the native-reranking extension to the .NET RAG direct-search implementation, governed by
the [RAG specification](../../spec/features/rag.md) ("Retrieval strategy extensions" and the capability matrix).
It builds on the `SearchAsync` seam and pipeline construction from
[vector search](dotnet-rag-vector-search.md), [full-text search](dotnet-rag-full-text-search.md), and
[hybrid RRF](dotnet-rag-hybrid-rrf.md), reusing their result mapping, filter translation, timeout, and telemetry
entirely unchanged.

## Status of `$rerank`

Verified against MongoDB's public documentation before implementation:

- **GA**: Native Reranking in MongoDB Atlas went GA on 2026-09-29 (public preview 2026-07-01).
- **Availability**: MongoDB Atlas only, on clusters running **MongoDB 9.0+**, with **Native Reranking enabled in
  Atlas Project Settings**. Not available on self-managed or Atlas Local deployments. `rerank-3`/`rerank-3-lite`
  additionally require a dedicated (M10+) cluster; `rerank-2.5`/`rerank-2.5-lite` are the broadly available
  generalist models.
- **Stage shape**: `{ $rerank: { query: { text }, path, numDocsToRerank, model } }`, `numDocsToRerank` capped at
  1000, and the rerank score is exposed as `{ $meta: "score" }` — `$rerank` **replaces** that metadata keyword,
  so a preceding stage's score must be projected into a plain field before reranking or it is unrecoverable.
- The minimum supported MongoDB.Driver (3.10) has no typed `$rerank` builder, so the stage is assembled as BSON —
  explicitly permitted by rag.md's "typed builders for supported stages" rule.

## Options

`MongoDBRAGProviderOptions` gains:

- `EnableReranking` (default `false`) — the single opt-in switch.
- `RerankModel` (default `rerank-2.5`, exposed as `DefaultRerankModel`) — the Voyage AI model name passed to
  `$rerank`. Chosen over `rerank-3` because it does not require a dedicated M10+ cluster.
- `RerankCandidateCount` (default `TopK`, max `MaxRerankCandidates` = 1000) — the pre-rerank candidate count,
  mapped to `numDocsToRerank`. Validation requires it to be at least `TopK` (`$rerank` never expands its input,
  so a smaller value would silently cap results below the configured `TopK`).
- `EnableReranking: true` is rejected for `VectorEnn`: exact search is a full scan whose contract returns exactly
  `limit` results, so the pipeline cannot over-fetch the candidate pool a reranker needs. Setting
  `RerankModel`/`RerankCandidateCount` while reranking is disabled is likewise rejected (fail-fast rather than
  silently ignored), matching the Hybrid-only options' contract.

## Pipelines

Every supported mode keeps its existing retrieval stages and mandatory-filter placement untouched; reranking only
widens the retrieval output limit and appends stages:

```javascript
// VectorAnn / FullText (HybridRrf analogous, see below)
[ retrieval...,                    // $vectorSearch limit / trailing $limit widened to RerankCandidateCount
  { $set: { _ragScore: { $meta: "<mode score>" } } },           // capture BEFORE $rerank replaces $meta: "score"
  { $rerank: { query: { text: query }, path: chunkTextField, numDocsToRerank, model } },
  { $limit: topK },
  { $set: {
      _ragScoreDetails: {
        retrievalScore: <pre-rerank score expression>,
        rerankScore: { $meta: "score" },
        rerankModel: model },
      _ragScore: { $meta: "score" } } } ]
```

For `HybridRrf` the input branches are unchanged (their per-branch candidate limits already over-fetch, so the
fused pool is at least `RerankCandidateCount` deep); only the post-fusion `$limit` widens. Because `$rankFusion`'s
score also lives in `$meta: "score"`, the hybrid rerank pipeline first preserves it under a transient
`_ragRetrievalScore` alias (registered with `FieldPath.Validate`'s reserved-alias collision guard), and — when
`IncludeScoreDetails` is set — captures `$meta: "scoreDetails"` at the same point, since after `$rerank` that
keyword would describe the rerank stage rather than `$rankFusion`.

`$rerank` is never placed inside a `$rankFusion` input pipeline (MongoDB forbids it there); it runs on the fused
output. No pipeline adds a narrowing `$project`, so `RawDocument` preservation is unchanged.

## Results and capability gating

`MongoDBRAGResult.RerankScore` (nullable) carries the rerank relevance score; when reranking is enabled `Score`
equals it (the rerank score is the ranking score), and `ScoreDetails` carries `{ retrievalScore, rerankScore,
rerankModel }` so both orderings are diagnosable.

`MongoDBRAGProvider.ValidateRerankCapabilityAsync` gates on the `buildInfo` major version (9+), cached for the
same bounded 30-second interval as the hybrid capability check and explicitly refreshable; `SearchAsync` invokes
it before every reranking retrieval so an unsupported deployment fails fast instead of surfacing a generic
retrieval failure. The version gate cannot see every unsupported topology (Native Reranking disabled in Project
Settings, self-managed/Atlas Local reporting a new-enough version), so a recognized server rejection of `$rerank`
(error codes 40324/115, or a message naming `$rerank`) is additionally mapped to `MongoDBCapabilityException` at
retrieval time with an actionable Atlas/9.0+/Project-Settings message. Unrelated command failures remain generic
`MongoDBRetrievalException`s.

## Sample

`dotnet/samples/RAGReranking` seeds a small knowledge base (one chunk answering "How do I return a widget under
warranty?" plus distractors sharing its vocabulary), ensures its own Vector Search and Search indexes, and prints
the same HybridRrf query's ordering with and without `EnableReranking` — the reranked listing shows each chunk's
rerank score alongside its preserved retrieval score, demonstrating the answer-quality difference on one
knowledge base.
