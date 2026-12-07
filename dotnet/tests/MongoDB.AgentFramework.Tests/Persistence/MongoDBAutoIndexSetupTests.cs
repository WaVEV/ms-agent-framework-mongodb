using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.AgentFramework.Tests.History;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.AgentFramework.Tests.RAG;
using RecordingEmbeddingGenerator = MongoDB.AgentFramework.Tests.Memory.RecordingEmbeddingGenerator;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// Covers the opt-in development auto-index path (<c>AutoCreateIndexes</c>) on the regular-index providers
/// (History, Session store, Checkpoint store) and the one-call <see cref="MongoDBIndexSetup"/> startup facade.
/// </summary>
public sealed class MongoDBAutoIndexSetupTests
{
    [Fact]
    public async Task HistoryAutoCreateIndexesProvisionsCollectionAndIndexesOnFirstUse()
    {
        var state = new HistoryCollectionState();
        var provider = new MongoDBChatHistoryProvider(
            HistoryCollectionProxy.Create(state),
            new MongoDBChatHistoryProviderOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                SessionId = "session",
                AutoCreateIndexes = true,
            });

        await provider.GetMessagesAsync("session");

        Assert.Equal(1, state.CreateCollectionCallCount);
        Assert.NotEmpty(state.CreatedIndexes);
    }

    [Fact]
    public async Task HistoryAutoCreateIndexesRunsAtMostOncePerProviderInstance()
    {
        var state = new HistoryCollectionState();
        var provider = new MongoDBChatHistoryProvider(
            HistoryCollectionProxy.Create(state),
            new MongoDBChatHistoryProviderOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                SessionId = "session",
                AutoCreateIndexes = true,
            });

        await provider.GetMessagesAsync("session");
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "hello")]);

        Assert.Equal(1, state.CreateCollectionCallCount);
    }

    [Fact]
    public async Task SessionStoreAutoCreateIndexesProvisionsCollectionAndIndexesOnFirstUse()
    {
        var state = new SessionCollectionState();
        var store = new MongoDBAgentSessionStore(
            SessionCollectionProxy.Create(state),
            new MongoDBAgentSessionStoreOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                AutoCreateIndexes = true,
            });

        await store.ListAsync(10);

        Assert.Equal(1, state.CreateCollectionCallCount);
        Assert.Contains(state.CreatedIndexes, model => model.Options.Name == "session_scope_lookup");
    }

    [Fact]
    public async Task CheckpointStoreAutoCreateIndexesProvisionsCollectionAndIndexesOnFirstUse()
    {
        var state = new CheckpointCollectionState();
        var store = new MongoDBCheckpointStore(
            CheckpointCollectionProxy.Create(state),
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                ContinuationTokenSigningKey = new byte[32],
                AutoCreateIndexes = true,
            });

        await store.GetLatestCheckpointAsync("session");

        Assert.Equal(1, state.CreateCollectionCallCount);
        Assert.Contains(state.CreatedIndexes, model => model.Options.Name == "checkpoint_identity_lookup");
    }

    [Fact]
    public async Task EnsureAllAsyncProvisionsEveryConfiguredProviderAtOnce()
    {
        var historyState = new HistoryCollectionState();
        var history = new MongoDBChatHistoryProvider(
            HistoryCollectionProxy.Create(historyState),
            new MongoDBChatHistoryProviderOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                SessionId = "session",
            });
        var sessionState = new SessionCollectionState();
        var sessions = new MongoDBAgentSessionStore(
            SessionCollectionProxy.Create(sessionState),
            new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" });
        var memoryState = new MemoryCollectionState();
        var memory = new MongoDBMemoryProvider(
            MemoryCollectionProxy.Create(memoryState),
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "u")));
        var ragState = new RAGCollectionState();
        var rag = new MongoDBRAGIndexManager(
            RAGCollectionProxy.Create(ragState),
            new MongoDBVectorSearchIndexDefinition("rag_vector", "embedding", 3),
            new MongoDBSearchIndexDefinition("rag_search", ["text"]));

        IReadOnlyList<string> ensured = await MongoDBIndexSetup.EnsureAllAsync(
            history: history,
            sessions: sessions,
            memory: memory,
            rag: rag);

        Assert.Equal(1, historyState.CreateCollectionCallCount);
        Assert.NotEmpty(historyState.CreatedIndexes);
        Assert.Equal(1, sessionState.CreateCollectionCallCount);
        Assert.Contains(sessionState.CreatedIndexes, model => model.Options.Name == "session_scope_lookup");
        Assert.Equal(1, memoryState.CreateCollectionCallCount);
        Assert.Equal(1, memoryState.CreateOneCallCount);
        // Each of the RAG manager's per-index ensures self-provisions the collection; the second create is a
        // tolerated NamespaceExists no-op on the server, so the count may be 1 or 2 but the outcome is identical.
        Assert.True(ragState.CreateCollectionCallCount >= 1);
        Assert.Equal(2, ragState.CreateOneCallCount);
        Assert.Contains("agent_framework_memory", ensured);
        Assert.Contains("rag_vector", ensured);
        Assert.Contains("rag_search", ensured);
    }

    [Fact]
    public async Task ValidateAllAsyncReportsAMissingIndex()
    {
        var memoryState = new MemoryCollectionState();
        var memory = new MongoDBMemoryProvider(
            MemoryCollectionProxy.Create(memoryState),
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "u")));

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(
            () => MongoDBIndexSetup.ValidateAllAsync(memory: memory));
    }
}
