using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Covers the opt-in development auto-index path (<see cref="MongoDBRAGProviderOptions.AutoCreateIndexes"/>) and
/// the missing-index no-longer-silent behavior on the RAG search path.
/// </summary>
public sealed class MongoDBRAGAutoIndexTests
{
    [Fact]
    public async Task AutoCreateIndexesProvisionsCollectionAndBothIndexesForHybrid()
    {
        var state = new RAGCollectionState { BuildInfoResult = new BsonDocument("version", "9.0.0") };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            AutoCreateIndexes = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("blue widgets");

        Assert.Equal(1, state.CreateCollectionCallCount);
        Assert.Equal(2, state.CreateOneCallCount);
        Assert.Contains(state.SearchIndexes, index => index["name"].AsString == "agent_framework_rag_vector");
        Assert.Contains(state.SearchIndexes, index => index["name"].AsString == "agent_framework_rag_search");
    }

    [Fact]
    public async Task AutoCreateIndexesCreatesOnlyTheIndexTheModeUses()
    {
        var state = new RAGCollectionState();
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.FullText,
            AutoCreateIndexes = true,
        };
        MongoDBRAGProvider provider = new(RAGCollectionProxy.Create(state), options);

        await provider.SearchAsync("blue widgets");

        Assert.Equal(1, state.CreateCollectionCallCount);
        Assert.Equal(1, state.CreateOneCallCount);
        Assert.Contains(state.SearchIndexes, index => index["name"].AsString == "agent_framework_rag_search");
        Assert.DoesNotContain(state.SearchIndexes, index => index["name"].AsString == "agent_framework_rag_vector");
    }

    [Fact]
    public async Task AutoCreateIndexesRunsAtMostOncePerProviderInstance()
    {
        var state = new RAGCollectionState();
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            AutoCreateIndexes = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("first");
        await provider.SearchAsync("second");

        Assert.Equal(1, state.CreateCollectionCallCount);
        Assert.Equal(1, state.CreateOneCallCount);
    }

    [Fact]
    public async Task MissingIndexOnEmptyVectorSearchRaisesATypedErrorWhenAutoCreateIsDisabled()
    {
        var state = new RAGCollectionState { Results = [] };
        MongoDBRAGProvider provider = CreateProvider(
            state,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });

        MongoDBIndexMissingException exception = await Assert.ThrowsAsync<MongoDBIndexMissingException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Contains("agent_framework_rag_vector", exception.Message);
        Assert.Contains("AutoCreateIndexes", exception.Message);
    }

    [Fact]
    public async Task MissingSearchIndexOnEmptyFullTextSearchRaisesATypedError()
    {
        var state = new RAGCollectionState { Results = [] };
        MongoDBRAGProvider provider = new(
            RAGCollectionProxy.Create(state),
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.FullText });

        MongoDBIndexMissingException exception = await Assert.ThrowsAsync<MongoDBIndexMissingException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Contains("agent_framework_rag_search", exception.Message);
    }

    [Fact]
    public async Task EmptySearchWithAnExistingIndexReturnsEmptyWithoutError()
    {
        var state = new RAGCollectionState
        {
            Results = [],
            SearchIndexes = [RAGIndexFixtures.ValidVectorIndex()],
        };
        MongoDBRAGProvider provider = CreateProvider(
            state,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });

        IReadOnlyList<MongoDBRAGResult> results = await provider.SearchAsync("blue widgets");

        Assert.Empty(results);
    }

    private static MongoDBRAGProvider CreateProvider(
        RAGCollectionState state,
        MongoDBRAGProviderOptions options) =>
        new(
            RAGCollectionProxy.Create(state),
            new RecordingEmbeddingGenerator(),
            3,
            options);
}
