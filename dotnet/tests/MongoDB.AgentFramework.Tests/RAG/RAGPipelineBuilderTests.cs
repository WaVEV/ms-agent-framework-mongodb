using MongoDB.AgentFramework.Internal;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.RAG;

public sealed class RAGPipelineBuilderTests
{
    private static readonly float[] QueryVector = [0.1f, 0.2f, 0.3f];

    [Fact]
    public void Ann_stage_places_numCandidates_and_filter_inside_vectorSearch()
    {
        BsonDocument filter = BsonDocument.Parse("""{"tenant_id":"tenant-a"}""");

        BsonDocument[] stages = RAGPipelineBuilder.BuildVectorSearchPipeline(
            indexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            limit: 5,
            exact: false,
            numCandidates: 150,
            filter: filter);

        BsonDocument vectorSearch = stages[0]["$vectorSearch"].AsBsonDocument;
        Assert.Equal("vector_index", vectorSearch["index"].AsString);
        Assert.Equal("embedding", vectorSearch["path"].AsString);
        Assert.Equal(5, vectorSearch["limit"].AsInt32);
        Assert.Equal(150, vectorSearch["numCandidates"].AsInt32);
        Assert.Equal(filter, vectorSearch["filter"].AsBsonDocument);
        Assert.False(vectorSearch.Contains("exact"));
        Assert.Equal(
            new BsonArray(QueryVector.Select(value => (BsonValue)value)),
            vectorSearch["queryVector"].AsBsonArray);
    }

    [Fact]
    public void Enn_stage_sets_exact_true_and_omits_numCandidates()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildVectorSearchPipeline(
            indexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            limit: 5,
            exact: true,
            numCandidates: null,
            filter: null);

        BsonDocument vectorSearch = stages[0]["$vectorSearch"].AsBsonDocument;
        Assert.True(vectorSearch["exact"].AsBoolean);
        Assert.False(vectorSearch.Contains("numCandidates"));
        Assert.False(vectorSearch.Contains("filter"));
    }

    [Fact]
    public void Filter_is_omitted_from_the_stage_when_there_is_no_effective_filter()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildVectorSearchPipeline(
            indexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            limit: 5,
            exact: false,
            numCandidates: 50,
            filter: null);

        BsonDocument vectorSearch = stages[0]["$vectorSearch"].AsBsonDocument;
        Assert.False(vectorSearch.Contains("filter"));
    }

    [Fact]
    public void Exact_and_numCandidates_together_are_rejected_before_any_stage_is_built()
    {
        Assert.Throws<MongoDBConfigurationException>(() => RAGPipelineBuilder.BuildVectorSearchPipeline(
            indexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            limit: 5,
            exact: true,
            numCandidates: 10,
            filter: null));
    }

    [Fact]
    public void Pipeline_appends_only_the_score_stage_after_vectorSearch_and_does_not_narrow_the_document()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildVectorSearchPipeline(
            indexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            limit: 5,
            exact: false,
            numCandidates: 50,
            filter: null);

        // Exactly two stages: $vectorSearch and the $set score stage. There must be no trailing $project stage,
        // since narrowing the result there would discard fields of the original document that were not explicitly
        // configured, breaking the guarantee that MongoDBRAGResult.RawDocument preserves the complete document.
        Assert.Equal(2, stages.Length);
        Assert.True(stages[0].Contains("$vectorSearch"));
        Assert.Equal(
            BsonDocument.Parse("""{"$set":{"_ragScore":{"$meta":"vectorSearchScore"}}}"""),
            stages[1]);
        Assert.DoesNotContain(stages, stage => stage.Contains("$project"));
    }

    [Fact]
    public void The_score_stage_uses_the_shared_reserved_alias_constant()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildVectorSearchPipeline(
            indexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            limit: 5,
            exact: false,
            numCandidates: 50,
            filter: null);

        BsonDocument setStage = stages[1]["$set"].AsBsonDocument;
        Assert.True(setStage.Contains(FieldPath.ReservedScoreAlias));
    }

    [Fact]
    public void FullText_stage_places_index_compound_must_and_a_single_scalar_text_path()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildFullTextSearchPipeline(
            indexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            limit: 5,
            filter: null);

        BsonDocument search = stages[0]["$search"].AsBsonDocument;
        Assert.Equal("search_index", search["index"].AsString);
        BsonDocument compound = search["compound"].AsBsonDocument;
        BsonDocument textClause = compound["must"].AsBsonArray[0].AsBsonDocument["text"].AsBsonDocument;
        Assert.Equal("blue widgets", textClause["query"].AsString);
        // A single configured field renders as a scalar path, not a single-element array, matching the $search
        // "text" operator's own scalar/array duality for its "path" property.
        Assert.Equal("text", textClause["path"].AsString);
        Assert.False(compound.Contains("filter"));
    }

    [Fact]
    public void FullText_stage_renders_multiple_text_field_names_as_a_path_array()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildFullTextSearchPipeline(
            indexName: "search_index",
            textFieldNames: ["title", "body"],
            queryText: "blue widgets",
            limit: 5,
            filter: null);

        BsonDocument textClause = stages[0]["$search"]["compound"]["must"].AsBsonArray[0]
            .AsBsonDocument["text"].AsBsonDocument;
        Assert.Equal(new BsonArray(["title", "body"]), textClause["path"].AsBsonArray);
    }

    [Fact]
    public void FullText_stage_places_the_translated_filter_inside_compound_filter()
    {
        var filter = new BsonArray { BsonDocument.Parse("""{"equals":{"path":"tenant_id","value":"tenant-a"}}""") };

        BsonDocument[] stages = RAGPipelineBuilder.BuildFullTextSearchPipeline(
            indexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            limit: 5,
            filter: filter);

        BsonDocument compound = stages[0]["$search"]["compound"].AsBsonDocument;
        Assert.Equal(filter, compound["filter"].AsBsonArray);
    }

    [Fact]
    public void FullText_pipeline_is_search_then_limit_then_the_shared_score_alias_from_searchScore()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildFullTextSearchPipeline(
            indexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            limit: 7,
            filter: null);

        // $search MUST be the first stage per rag.md's full-text pipeline pseudocode; $limit narrows to topK before
        // the score alias is captured; no stage narrows the document itself (no $project), matching the vector
        // pipeline's raw-document preservation guarantee.
        Assert.Equal(3, stages.Length);
        Assert.True(stages[0].Contains("$search"));
        Assert.Equal(new BsonDocument("$limit", 7), stages[1]);
        Assert.Equal(
            BsonDocument.Parse("""{"$set":{"_ragScore":{"$meta":"searchScore"}}}"""),
            stages[2]);
        Assert.Equal(FieldPath.ReservedScoreAlias, stages[2]["$set"].AsBsonDocument.GetElement(0).Name);
        Assert.DoesNotContain(stages, stage => stage.Contains("$project"));
    }

    [Fact]
    public void Hybrid_pipeline_leads_with_rankFusion_and_places_the_vector_filter_inside_the_vector_input()
    {
        BsonDocument vectorFilter = BsonDocument.Parse("""{"tenant_id":"tenant-a"}""");

        BsonDocument[] stages = RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            vectorIndexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            vectorNumCandidates: 150,
            vectorCandidateLimit: 40,
            vectorFilter: vectorFilter,
            searchIndexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            textCandidateLimit: 40,
            searchFilter: null,
            vectorWeight: 1.0,
            textWeight: 1.0,
            includeScoreDetails: false,
            limit: 5);

        Assert.True(stages[0].Contains("$rankFusion"));
        BsonDocument rankFusion = stages[0]["$rankFusion"].AsBsonDocument;
        BsonArray vectorPipeline = rankFusion["input"]["pipelines"]["vector"].AsBsonArray;
        Assert.Single(vectorPipeline);
        BsonDocument vectorSearch = vectorPipeline[0]["$vectorSearch"].AsBsonDocument;
        Assert.Equal("vector_index", vectorSearch["index"].AsString);
        Assert.Equal("embedding", vectorSearch["path"].AsString);
        Assert.Equal(40, vectorSearch["limit"].AsInt32);
        Assert.Equal(150, vectorSearch["numCandidates"].AsInt32);
        Assert.Equal(vectorFilter, vectorSearch["filter"].AsBsonDocument);
        Assert.False(vectorSearch.Contains("exact"));
    }

    [Fact]
    public void Hybrid_pipeline_places_the_search_filter_inside_the_text_input_followed_by_a_candidate_limit()
    {
        var searchFilter = new BsonArray { BsonDocument.Parse("""{"equals":{"path":"tenant_id","value":"tenant-a"}}""") };

        BsonDocument[] stages = RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            vectorIndexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            vectorNumCandidates: 150,
            vectorCandidateLimit: 40,
            vectorFilter: null,
            searchIndexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            textCandidateLimit: 60,
            searchFilter: searchFilter,
            vectorWeight: 1.0,
            textWeight: 1.0,
            includeScoreDetails: false,
            limit: 5);

        BsonDocument rankFusion = stages[0]["$rankFusion"].AsBsonDocument;
        BsonArray textPipeline = rankFusion["input"]["pipelines"]["text"].AsBsonArray;
        Assert.Equal(2, textPipeline.Count);
        BsonDocument search = textPipeline[0]["$search"].AsBsonDocument;
        Assert.Equal("search_index", search["index"].AsString);
        Assert.Equal(searchFilter, search["compound"]["filter"].AsBsonArray);
        Assert.Equal(new BsonDocument("$limit", 60), textPipeline[1].AsBsonDocument);
    }

    [Fact]
    public void Hybrid_pipeline_sets_combination_weights_from_options()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            vectorIndexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            vectorNumCandidates: 150,
            vectorCandidateLimit: 40,
            vectorFilter: null,
            searchIndexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            textCandidateLimit: 40,
            searchFilter: null,
            vectorWeight: 0.25,
            textWeight: 2.5,
            includeScoreDetails: false,
            limit: 5);

        BsonDocument weights = stages[0]["$rankFusion"]["combination"]["weights"].AsBsonDocument;
        Assert.Equal(0.25, weights["vector"].ToDouble());
        Assert.Equal(2.5, weights["text"].ToDouble());
    }

    [Fact]
    public void Hybrid_pipeline_omits_scoreDetails_by_default_and_only_sets_it_when_requested()
    {
        BsonDocument[] withoutDetails = RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            vectorIndexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            vectorNumCandidates: 150,
            vectorCandidateLimit: 40,
            vectorFilter: null,
            searchIndexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            textCandidateLimit: 40,
            searchFilter: null,
            vectorWeight: 1.0,
            textWeight: 1.0,
            includeScoreDetails: false,
            limit: 5);

        // The typed RankFusion() builder omits the "scoreDetails" property entirely rather than setting it false,
        // matching $rankFusion's own optional-property shape.
        Assert.False(withoutDetails[0]["$rankFusion"].AsBsonDocument.Contains("scoreDetails"));
        Assert.DoesNotContain(
            withoutDetails,
            stage => stage.Contains("$set") && stage["$set"].AsBsonDocument.Contains(FieldPath.ReservedScoreDetailsAlias));

        BsonDocument[] withDetails = RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            vectorIndexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            vectorNumCandidates: 150,
            vectorCandidateLimit: 40,
            vectorFilter: null,
            searchIndexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            textCandidateLimit: 40,
            searchFilter: null,
            vectorWeight: 1.0,
            textWeight: 1.0,
            includeScoreDetails: true,
            limit: 5);

        Assert.True(withDetails[0]["$rankFusion"].AsBsonDocument["scoreDetails"].AsBoolean);
        BsonDocument scoreDetailsStage = Assert.Single(
            withDetails,
            stage => stage.Contains("$set") && stage["$set"].AsBsonDocument.Contains(FieldPath.ReservedScoreDetailsAlias));
        Assert.Equal(
            "scoreDetails",
            scoreDetailsStage["$set"][FieldPath.ReservedScoreDetailsAlias]["$meta"].AsString);
    }

    [Fact]
    public void Hybrid_pipeline_applies_the_final_topK_limit_and_the_shared_score_alias_from_rankFusion_score()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            vectorIndexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            vectorNumCandidates: 150,
            vectorCandidateLimit: 40,
            vectorFilter: null,
            searchIndexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            textCandidateLimit: 40,
            searchFilter: null,
            vectorWeight: 1.0,
            textWeight: 1.0,
            includeScoreDetails: false,
            limit: 9);

        // $rankFusion, then the final topK $limit, then the score-alias $set; never a narrowing $project, and
        // never a filter after fusion.
        Assert.Equal(3, stages.Length);
        Assert.True(stages[0].Contains("$rankFusion"));
        Assert.Equal(new BsonDocument("$limit", 9), stages[1]);
        Assert.Equal(
            BsonDocument.Parse("""{"$set":{"_ragScore":{"$meta":"score"}}}"""),
            stages[2]);
        Assert.DoesNotContain(stages, stage => stage.Contains("$project"));
    }

    // -------------------------------------------------------------------------------------------------
    // Native reranking ($rerank) pipelines.
    // -------------------------------------------------------------------------------------------------

    private static readonly RAGPipelineBuilder.RerankSpec Rerank =
        new("blue widgets", ["text"], CandidateCount: 40, Model: "rerank-2.5", TopK: 5);

    private static void AssertSharedRerankTail(BsonDocument[] stages, int rerankIndex, string retrievalScoreJson)
    {
        // $rerank carries the query text, chunk-text path, candidate count, and model exactly as configured.
        BsonDocument rerank = stages[rerankIndex]["$rerank"].AsBsonDocument;
        Assert.Equal("blue widgets", rerank["query"]["text"].AsString);
        Assert.Equal("text", rerank["path"].AsString);
        Assert.Equal(40, rerank["numDocsToRerank"].AsInt32);
        Assert.Equal("rerank-2.5", rerank["model"].AsString);

        // The final $limit (topK) comes strictly after $rerank: the reranker sees the full candidate pool and
        // the pipeline narrows only after re-sorting.
        Assert.Equal(new BsonDocument("$limit", 5), stages[rerankIndex + 1]);

        // The tail $set re-aliases _ragScore to the rerank score and folds both scores plus the model into the
        // shared score-details alias, with the retrieval score read from the given expression.
        BsonDocument tail = stages[rerankIndex + 2]["$set"].AsBsonDocument;
        Assert.Equal(
            new BsonDocument("$meta", "score"),
            tail[FieldPath.ReservedScoreAlias].AsBsonDocument);
        BsonDocument details = tail[FieldPath.ReservedScoreDetailsAlias].AsBsonDocument;
        Assert.Equal(BsonDocument.Parse(retrievalScoreJson), details["retrievalScore"]);
        Assert.Equal(new BsonDocument("$meta", "score"), details["rerankScore"].AsBsonDocument);
        Assert.Equal("rerank-2.5", details["rerankModel"].AsString);

        // Never a narrowing $project, whatever the mode.
        Assert.DoesNotContain(stages, stage => stage.Contains("$project"));
    }

    [Fact]
    public void Vector_rerank_pipeline_over_fetches_the_retrieval_limit_then_reranks_to_topK()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildVectorSearchPipeline(
            indexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            limit: 5,
            exact: false,
            numCandidates: 150,
            filter: null,
            Rerank);

        // $vectorSearch widens its own limit to the rerank candidate count while keeping its ANN candidates and
        // filter; the vector score is aliased BEFORE $rerank (which would otherwise overwrite $meta: "score").
        Assert.Equal(5, stages.Length);
        BsonDocument vectorSearch = stages[0]["$vectorSearch"].AsBsonDocument;
        Assert.Equal(40, vectorSearch["limit"].AsInt32);
        Assert.Equal(150, vectorSearch["numCandidates"].AsInt32);
        Assert.Equal(
            BsonDocument.Parse("""{"$set":{"_ragScore":{"$meta":"vectorSearchScore"}}}"""),
            stages[1]);
        AssertSharedRerankTail(stages, rerankIndex: 2, """{"$meta":"vectorSearchScore"}""");
    }

    [Fact]
    public void Vector_rerank_pipeline_keeps_the_mandatory_filter_inside_vectorSearch()
    {
        BsonDocument filter = BsonDocument.Parse("""{"tenant_id":"tenant-a"}""");

        BsonDocument[] stages = RAGPipelineBuilder.BuildVectorSearchPipeline(
            indexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            limit: 5,
            exact: false,
            numCandidates: 150,
            filter: filter,
            Rerank);

        Assert.Equal(filter, stages[0]["$vectorSearch"]["filter"].AsBsonDocument);
        Assert.DoesNotContain(stages, stage => stage.Contains("$match"));
    }

    [Fact]
    public void FullText_rerank_pipeline_over_fetches_the_limit_then_reranks_to_topK()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildFullTextSearchPipeline(
            indexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            limit: 5,
            filter: null,
            Rerank);

        // $search stays first, the $limit over-fetches to the rerank candidate count, and the search score is
        // aliased before $rerank.
        Assert.Equal(6, stages.Length);
        Assert.True(stages[0].Contains("$search"));
        Assert.Equal(new BsonDocument("$limit", 40), stages[1]);
        Assert.Equal(
            BsonDocument.Parse("""{"$set":{"_ragScore":{"$meta":"searchScore"}}}"""),
            stages[2]);
        AssertSharedRerankTail(stages, rerankIndex: 3, """{"$meta":"searchScore"}""");
    }

    [Fact]
    public void Hybrid_rerank_pipeline_preserves_the_fused_score_before_rerank_overwrites_it()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            vectorIndexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            vectorNumCandidates: 150,
            vectorCandidateLimit: 40,
            vectorFilter: null,
            searchIndexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            textCandidateLimit: 40,
            searchFilter: null,
            vectorWeight: 1.0,
            textWeight: 1.0,
            includeScoreDetails: false,
            limit: 5,
            Rerank);

        // $rankFusion, then the candidate-count $limit, then a $set preserving the fused rank score under the
        // retrieval-score alias (since $rerank replaces $meta: "score"), then the shared rerank tail reading the
        // preserved field back.
        Assert.Equal(6, stages.Length);
        Assert.True(stages[0].Contains("$rankFusion"));
        Assert.Equal(new BsonDocument("$limit", 40), stages[1]);
        Assert.Equal(
            BsonDocument.Parse("""{"$set":{"_ragRetrievalScore":{"$meta":"score"}}}"""),
            stages[2]);
        Assert.False(stages[2]["$set"].AsBsonDocument.Contains(FieldPath.ReservedScoreDetailsAlias));
        AssertSharedRerankTail(
            stages,
            rerankIndex: 3,
            """{"$getField":{"field":"_ragRetrievalScore","input":"$$ROOT"}}""");
    }

    [Fact]
    public void Hybrid_rerank_pipeline_captures_scoreDetails_before_rerank_when_requested()
    {
        BsonDocument[] stages = RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            vectorIndexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            vectorNumCandidates: 150,
            vectorCandidateLimit: 40,
            vectorFilter: null,
            searchIndexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            textCandidateLimit: 40,
            searchFilter: null,
            vectorWeight: 1.0,
            textWeight: 1.0,
            includeScoreDetails: true,
            limit: 5,
            Rerank);

        // scoreDetails metadata must be captured alongside the preserved fused score, BEFORE $rerank: after
        // reranking the keyword would describe the rerank stage rather than $rankFusion.
        BsonDocument preserve = stages[2]["$set"].AsBsonDocument;
        Assert.Equal(
            new BsonDocument("$meta", "score"),
            preserve[FieldPath.ReservedRetrievalScoreAlias].AsBsonDocument);
        Assert.Equal(
            new BsonDocument("$meta", "scoreDetails"),
            preserve[FieldPath.ReservedScoreDetailsAlias].AsBsonDocument);
        Assert.True(stages[0]["$rankFusion"].AsBsonDocument["scoreDetails"].AsBoolean);
    }

    [Fact]
    public void Rerank_stage_renders_multiple_paths_as_an_array()
    {
        var multiPath = new RAGPipelineBuilder.RerankSpec("blue widgets", ["title", "body"], 40, "rerank-2.5", 5);

        BsonDocument[] stages = RAGPipelineBuilder.BuildFullTextSearchPipeline(
            indexName: "search_index",
            textFieldNames: ["text"],
            queryText: "blue widgets",
            limit: 5,
            filter: null,
            multiPath);

        Assert.Equal(
            new BsonArray(["title", "body"]),
            stages[3]["$rerank"]["path"].AsBsonArray);
    }

    [Fact]
    public void Query_text_appears_only_as_the_search_query_value_and_never_as_a_field_name_filter_or_stage()
    {
        // A distinctive query string: any occurrence anywhere other than the $search text clause's own "query"
        // value means the natural-language query was treated as a field name, a filter value, or a pipeline stage
        // -- the model-generated-input hazard RAG must never allow.
        const string QueryText = "__model_generated_query__";
        var filter = new BsonArray
        {
            BsonDocument.Parse("""{"equals":{"path":"tenant_id","value":"tenant-a"}}"""),
        };

        BsonDocument[] fullText = RAGPipelineBuilder.BuildFullTextSearchPipeline(
            indexName: "search_index",
            textFieldNames: ["text"],
            queryText: QueryText,
            limit: 5,
            filter: filter);
        BsonDocument[] hybrid = RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            vectorIndexName: "vector_index",
            vectorFieldName: "embedding",
            queryVector: QueryVector,
            vectorNumCandidates: 50,
            vectorCandidateLimit: 50,
            vectorFilter: null,
            searchIndexName: "search_index",
            textFieldNames: ["text"],
            queryText: QueryText,
            textCandidateLimit: 50,
            searchFilter: filter,
            vectorWeight: 1.0,
            textWeight: 1.0,
            includeScoreDetails: false,
            limit: 5);

        foreach (BsonDocument[] stages in new[] { fullText, hybrid })
        {
            var pipeline = new BsonArray(stages);

            // Never a field path or a stage name.
            Assert.DoesNotContain(QueryText, EnumerateKeys(pipeline), StringComparer.Ordinal);

            // Every string value equal to the query text must be the value of a "query" element, i.e. the
            // $search text clause -- never a filter value, a field path, or any other position.
            List<(string Key, string Value)> occurrences = EnumerateStringValues(pipeline)
                .Where(occurrence => occurrence.Value == QueryText)
                .ToList();
            Assert.NotEmpty(occurrences);
            Assert.All(occurrences, occurrence => Assert.Equal("query", occurrence.Key));
        }
    }

    private static IEnumerable<string> EnumerateKeys(BsonValue value)
    {
        switch (value)
        {
            case BsonDocument document:
                foreach (BsonElement element in document)
                {
                    yield return element.Name;
                    foreach (string nested in EnumerateKeys(element.Value))
                    {
                        yield return nested;
                    }
                }

                break;
            case BsonArray array:
                foreach (BsonValue item in array)
                {
                    foreach (string nested in EnumerateKeys(item))
                    {
                        yield return nested;
                    }
                }

                break;
        }
    }

    private static IEnumerable<(string Key, string Value)> EnumerateStringValues(BsonValue value)
    {
        switch (value)
        {
            case BsonDocument document:
                foreach (BsonElement element in document)
                {
                    if (element.Value.IsString)
                    {
                        yield return (element.Name, element.Value.AsString);
                    }

                    foreach ((string Key, string Value) nested in EnumerateStringValues(element.Value))
                    {
                        yield return nested;
                    }
                }

                break;
            case BsonArray array:
                foreach (BsonValue item in array)
                {
                    foreach ((string Key, string Value) nested in EnumerateStringValues(item))
                    {
                        yield return nested;
                    }
                }

                break;
        }
    }
}
