using Microsoft.Extensions.AI;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Covers the opt-in development auto-index path (<see cref="MongoDBMemoryProviderOptions.AutoCreateIndexes"/>)
/// and the missing-index no-longer-silent behavior on the Memory search path.
/// </summary>
public sealed class MongoDBMemoryAutoIndexTests
{
    private static MongoDBMemoryProvider CreateProvider(
        MemoryCollectionState state,
        MongoDBMemoryProviderOptions? options = null) =>
        new(
            MemoryCollectionProxy.Create(state),
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "u")),
            options);

    [Fact]
    public async Task AutoCreateIndexesProvisionsCollectionAndIndexOnFirstUse()
    {
        var state = new MemoryCollectionState();
        MongoDBMemoryProvider provider = CreateProvider(
            state,
            new MongoDBMemoryProviderOptions { AutoCreateIndexes = true });

        await provider.StoreAsync([new ChatMessage(ChatRole.User, "I prefer blue.")], new MongoDBMemoryScope(userId: "u"));

        Assert.Equal(1, state.CreateCollectionCallCount);
        Assert.Equal(1, state.CreateOneCallCount);
        Assert.Equal("agent_framework_memory", state.CreatedSearchIndex?.Name);
    }

    [Fact]
    public async Task AutoCreateIndexesRunsAtMostOncePerProviderInstance()
    {
        var state = new MemoryCollectionState();
        MongoDBMemoryProvider provider = CreateProvider(
            state,
            new MongoDBMemoryProviderOptions { AutoCreateIndexes = true });

        var scope = new MongoDBMemoryScope(userId: "u");
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "first")], scope);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "second")], scope);
        await provider.SearchAsync("blue", scope);

        Assert.Equal(1, state.CreateCollectionCallCount);
        Assert.Equal(1, state.CreateOneCallCount);
    }

    [Fact]
    public async Task MissingIndexOnEmptySearchRaisesATypedErrorWhenAutoCreateIsDisabled()
    {
        var state = new MemoryCollectionState { Results = [] };
        MongoDBMemoryProvider provider = CreateProvider(state);

        MongoDBIndexMissingException exception = await Assert.ThrowsAsync<MongoDBIndexMissingException>(
            () => provider.SearchAsync("blue", new MongoDBMemoryScope(userId: "u")));

        Assert.Contains("agent_framework_memory", exception.Message);
        Assert.Contains("AutoCreateIndexes", exception.Message);
    }

    [Fact]
    public async Task EmptySearchWithAnExistingIndexReturnsEmptyWithoutError()
    {
        var state = new MemoryCollectionState
        {
            Results = [],
            SearchIndexes = [MemoryIndexFixtures.ValidVectorIndex(indexName: "agent_framework_memory")],
        };
        MongoDBMemoryProvider provider = CreateProvider(state);

        IReadOnlyList<MongoDBMemorySearchResult> results =
            await provider.SearchAsync("blue", new MongoDBMemoryScope(userId: "u"));

        Assert.Empty(results);
    }

    [Fact]
    public async Task ExplicitEnsureVectorSearchIndexCreatesTheCollectionFirst()
    {
        var state = new MemoryCollectionState();
        MongoDBMemoryProvider provider = CreateProvider(state);

        await provider.EnsureVectorSearchIndexAsync();

        Assert.Equal(1, state.CreateCollectionCallCount);
        Assert.Equal(1, state.CreateOneCallCount);
    }
}
