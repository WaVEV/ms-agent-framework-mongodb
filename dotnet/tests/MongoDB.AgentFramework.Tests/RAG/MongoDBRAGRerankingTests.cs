using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Covers native reranking (<c>$rerank</c>) end-to-end through <see cref="MongoDBRAGProvider.SearchAsync"/>:
/// pipeline shape per search mode, result mapping (rerank score plus the preserved retrieval score in
/// <see cref="MongoDBRAGResult.ScoreDetails"/>), the proactive MongoDB 9.0+ capability gate, and the clear
/// <see cref="MongoDBCapabilityException"/> mapping of recognized server rejections (self-managed/Atlas Local
/// deployments, or Atlas with Native Reranking disabled in Project Settings).
/// </summary>
public sealed class MongoDBRAGRerankingTests
{
    private static BsonDocument RerankedChunk(string id, string text, double rerankScore, double retrievalScore) =>
        new()
        {
            { "_id", id },
            { "text", text },
            { "_ragScore", rerankScore },
            {
                "_ragScoreDetails",
                new BsonDocument
                {
                    { "retrievalScore", retrievalScore },
                    { "rerankScore", rerankScore },
                    { "rerankModel", "rerank-2.5" },
                }
            },
        };

    [Fact]
    public async Task RerankingSurfacesTheRerankScoreAndPreservesTheRetrievalScoreInDetails()
    {
        var state = new RAGCollectionState
        {
            BuildInfoResult = new BsonDocument("version", "9.0.0"),
            // The reranker reorders: chunk-2's retrieval score was lower, but its rerank score wins.
            Results =
            [
                RerankedChunk("chunk-2", "Second by retrieval, first by relevance.", rerankScore: 0.95, retrievalScore: 0.61),
                RerankedChunk("chunk-1", "First by retrieval, second by relevance.", rerankScore: 0.72, retrievalScore: 0.88),
            ],
        };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
            RerankCandidateCount = 40,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        IReadOnlyList<MongoDBRAGResult> results = await provider.SearchAsync("blue widgets");

        Assert.Equal(2, results.Count);
        Assert.Equal("chunk-2", results[0].Id);
        // Score is the rerank score; the retrieval score survives in ScoreDetails.
        Assert.Equal(0.95, results[0].Score);
        Assert.Equal(0.95, results[0].RerankScore);
        Assert.Equal(0.61, results[0].ScoreDetails!["retrievalScore"].ToDouble());
        Assert.Equal(0.95, results[0].ScoreDetails!["rerankScore"].ToDouble());
        Assert.Equal("rerank-2.5", results[0].ScoreDetails!["rerankModel"].AsString);
        Assert.Equal("chunk-1", results[1].Id);
        Assert.Equal(0.72, results[1].RerankScore);
        // Reserved aliases must never leak into the public raw document.
        Assert.False(results[0].RawDocument.Contains("_ragScore"));
        Assert.False(results[0].RawDocument.Contains("_ragScoreDetails"));
        Assert.False(results[0].RawDocument.Contains("_ragRetrievalScore"));
    }

    [Theory]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.FullText)]
    [InlineData(MongoDBSearchMode.HybridRrf)]
    public async Task EverySupportedModeAppendsRerankAfterRetrievalAndNarrowsToTopK(MongoDBSearchMode mode)
    {
        var state = new RAGCollectionState
        {
            BuildInfoResult = new BsonDocument("version", "9.0.0"),
            SearchIndexes =
            [
                RAGIndexFixtures.ValidVectorIndex(),
                RAGIndexFixtures.ValidSearchIndex(),
            ],
            Results = [RerankedChunk("chunk-1", "chunk", rerankScore: 0.9, retrievalScore: 0.7)],
        };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = mode,
            TopK = 5,
            EnableReranking = true,
            RerankModel = "rerank-3",
            RerankCandidateCount = 40,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("blue widgets");

        List<BsonDocument> stages = state.AggregateStages;
        int rerankIndex = stages.FindIndex(stage => stage.Contains("$rerank"));
        Assert.True(rerankIndex > 0, $"{mode} must place $rerank after the retrieval stage.");

        BsonDocument rerank = stages[rerankIndex]["$rerank"].AsBsonDocument;
        Assert.Equal("blue widgets", rerank["query"]["text"].AsString);
        Assert.Equal("text", rerank["path"].AsString);
        Assert.Equal(40, rerank["numDocsToRerank"].AsInt32);
        Assert.Equal("rerank-3", rerank["model"].AsString);

        Assert.Equal(new BsonDocument("$limit", 5), stages[rerankIndex + 1]);

        // The retrieval stage itself over-fetches to the rerank candidate count.
        int retrievalLimit = mode switch
        {
            MongoDBSearchMode.VectorAnn => stages[0]["$vectorSearch"]["limit"].AsInt32,
            MongoDBSearchMode.FullText => stages[1]["$limit"].AsInt32,
            _ => stages[1]["$limit"].AsInt32,
        };
        Assert.Equal(40, retrievalLimit);
    }

    [Fact]
    public async Task RerankCandidateCountDefaultsToTopKWhileRetrievalInputsStillOverFetch()
    {
        var state = new RAGCollectionState { BuildInfoResult = new BsonDocument("version", "9.0.0") };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            TopK = 5,
            EnableReranking = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("blue widgets");

        BsonDocument vectorSearch = state.AggregateStages[0]["$vectorSearch"].AsBsonDocument;
        // $vectorSearch.limit is TopK (the effective rerank candidate count), but numCandidates keeps the
        // over-fetch heuristic default so the ANN pool feeding the reranker is 10x wider.
        Assert.Equal(5, vectorSearch["limit"].AsInt32);
        Assert.Equal(100, vectorSearch["numCandidates"].AsInt32);
        Assert.Equal(5, state.AggregateStages[2]["$rerank"]["numDocsToRerank"].AsInt32);
        // The default model is rerank-2.5, available on every Native Reranking tier.
        Assert.Equal("rerank-2.5", state.AggregateStages[2]["$rerank"]["model"].AsString);
    }

    [Fact]
    public async Task RerankingWidensAnnCandidatesToCoverTheRerankCandidateCount()
    {
        var state = new RAGCollectionState { BuildInfoResult = new BsonDocument("version", "9.0.0") };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            TopK = 5,
            NumCandidates = 30,
            EnableReranking = true,
            RerankCandidateCount = 50,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("blue widgets");

        BsonDocument vectorSearch = state.AggregateStages[0]["$vectorSearch"].AsBsonDocument;
        // $vectorSearch requires numCandidates >= limit; the provider widens numCandidates rather than sending
        // an invalid pipeline (limit 50 with numCandidates 30) to MongoDB.
        Assert.Equal(50, vectorSearch["limit"].AsInt32);
        Assert.Equal(50, vectorSearch["numCandidates"].AsInt32);
    }

    [Fact]
    public async Task RerankingKeepsTheMandatoryFilterInsideTheRetrievalStage()
    {
        var state = new RAGCollectionState { BuildInfoResult = new BsonDocument("version", "9.0.0") };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
            RerankCandidateCount = 40,
            MandatoryFilter = MongoDBRAGFilter.Equal("tenant_id", "tenant-a"),
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("blue widgets");

        Assert.Equal(
            BsonDocument.Parse("""{"tenant_id":{"$eq":"tenant-a"}}"""),
            state.AggregateStages[0]["$vectorSearch"]["filter"].AsBsonDocument);
        Assert.DoesNotContain(state.AggregateStages, stage => stage.Contains("$match"));
    }

    [Fact]
    public async Task HybridRerankingPreservesTheFusedScoreAndRawScoreDetailsBeforeRerank()
    {
        var state = new RAGCollectionState
        {
            BuildInfoResult = new BsonDocument("version", "9.0.0"),
            SearchIndexes =
            [
                RAGIndexFixtures.ValidVectorIndex(),
                RAGIndexFixtures.ValidSearchIndex(),
            ],
        };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            EnableReranking = true,
            RerankCandidateCount = 40,
            IncludeScoreDetails = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("blue widgets");

        List<BsonDocument> stages = state.AggregateStages;
        int rerankIndex = stages.FindIndex(stage => stage.Contains("$rerank"));
        // The preservation $set comes strictly before $rerank and carries both the fused score and the raw
        // $rankFusion scoreDetails, which the rerank stage's metadata would otherwise replace.
        BsonDocument preserve = stages[rerankIndex - 1]["$set"].AsBsonDocument;
        Assert.Equal(
            new BsonDocument("$meta", "score"),
            preserve["_ragRetrievalScore"].AsBsonDocument);
        Assert.Equal(
            new BsonDocument("$meta", "scoreDetails"),
            preserve["_ragScoreDetails"].AsBsonDocument);
    }

    [Fact]
    public async Task ValidateRerankCapabilityFailsClearlyBelowMongoDB9()
    {
        var state = new RAGCollectionState { BuildInfoResult = new BsonDocument("version", "8.0.4") };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Contains("9.0+", exception.Message);
        Assert.Contains("8.0.4", exception.Message);
        // No retrieval stage ever reached the server: the version gate failed first.
        Assert.Empty(state.AggregateStages);
    }

    [Fact]
    public async Task ValidateRerankCapabilityResultIsCachedForABoundedInterval()
    {
        var state = new RAGCollectionState { BuildInfoResult = new BsonDocument("version", "9.0.0") };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("first");
        await provider.SearchAsync("second");

        Assert.Equal(1, state.RunCommandCallCount);

        await provider.ValidateRerankCapabilityAsync(refresh: true);

        Assert.Equal(2, state.RunCommandCallCount);
    }

    [Fact]
    public async Task ValidateRerankCapabilityRequiresRerankingToBeEnabled()
    {
        var state = new RAGCollectionState();
        MongoDBRAGProvider provider = CreateProvider(
            state,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.ValidateRerankCapabilityAsync());

        Assert.Contains(nameof(MongoDBRAGProviderOptions.EnableReranking), exception.Message);
        Assert.Equal(0, state.RunCommandCallCount);
    }

    [Fact]
    public async Task ARecognizedRerankRejectionIsACapabilityErrorNotAGenericRetrievalFailure()
    {
        // Self-managed / Atlas Local deployments, or Atlas with Native Reranking disabled in Project Settings,
        // reject $rerank with "Unrecognized pipeline stage name" regardless of the reported server version; the
        // version gate cannot see that, so the server rejection must still map to a capability error.
        var state = new RAGCollectionState
        {
            BuildInfoResult = new BsonDocument("version", "9.0.0"),
            AggregateException = RAGIndexFixtures.CommandException(
                40324, "Unrecognized pipeline stage name: '$rerank'"),
        };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Contains("$rerank", exception.Message);
        Assert.Contains("Atlas", exception.Message);
    }

    [Fact]
    public async Task AnUnrelatedCommandFailureRemainsAGenericRetrievalFailure()
    {
        var state = new RAGCollectionState
        {
            BuildInfoResult = new BsonDocument("version", "9.0.0"),
            AggregateException = RAGIndexFixtures.CommandException(166, "some other command failure"),
        };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await Assert.ThrowsAsync<MongoDBRetrievalException>(() => provider.SearchAsync("blue widgets"));
    }

    [Fact]
    public async Task WithoutRerankingResultsCarryNoRerankScoreOrDetails()
    {
        var state = new RAGCollectionState
        {
            Results =
            [
                new BsonDocument { { "_id", "chunk-1" }, { "text", "chunk" }, { "_ragScore", 0.9 } },
            ],
        };
        MongoDBRAGProvider provider = CreateProvider(
            state,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });

        MongoDBRAGResult result = Assert.Single(await provider.SearchAsync("blue widgets"));

        Assert.Null(result.RerankScore);
        Assert.Null(result.ScoreDetails);
        // The non-rerank pipeline still skips the buildInfo gate entirely.
        Assert.Equal(0, state.RunCommandCallCount);
    }

    private static MongoDBRAGProvider CreateProvider(
        RAGCollectionState state,
        MongoDBRAGProviderOptions options)
    {
        // The empty-result path reports a missing index clearly (ThrowIfIndexMissingAsync); rerank tests that
        // legitimately return no results stub a ready index of the kind the configured mode reads.
        if (state.Results.Count == 0 && state.SearchIndexes.Count == 0)
        {
            state.SearchIndexes.Add(
                options.SearchMode == MongoDBSearchMode.FullText
                    ? RAGIndexFixtures.ValidSearchIndex()
                    : RAGIndexFixtures.ValidVectorIndex());
        }

        return options.SearchMode == MongoDBSearchMode.FullText
            ? new MongoDBRAGProvider(RAGCollectionProxy.Create(state), options)
            : new MongoDBRAGProvider(
                RAGCollectionProxy.Create(state),
                new RecordingEmbeddingGenerator(),
                3,
                options);
    }
}
