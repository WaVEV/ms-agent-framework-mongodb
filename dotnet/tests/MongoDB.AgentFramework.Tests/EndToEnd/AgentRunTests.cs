#pragma warning disable MAAI001 // AIContextProvider is an evaluation-purposes-only API in this package version.

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.RAG;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.EndToEnd;

/// <summary>
/// End-to-end tests that drive the package the way a user does: a real <see cref="ChatClientAgent"/> over a
/// scripted <see cref="RecordingChatClient"/>, with the MongoDB providers wired through
/// <see cref="ChatClientAgentOptions.ChatHistoryProvider"/> and <see cref="ChatClientAgentOptions.AIContextProviders"/>.
/// These exercise the composition seams the unit tests cannot.
/// </summary>
public sealed class AgentRunTests : IAsyncLifetime
{
    private static readonly TimeSpan IndexReadyTimeout = TimeSpan.FromMinutes(2);

    private MongoClient _client = null!;
    private string? _databaseName;

    public async ValueTask InitializeAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        _client = new MongoClient(MongoTestEnvironment.Uri);
    }

    public async ValueTask DisposeAsync()
    {
        if (_databaseName is not null)
        {
            await _client.DropDatabaseAsync(_databaseName);
        }

        _client?.Dispose();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HistoryRoundTripsAcrossTwoRuns()
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(nameof(HistoryRoundTripsAcrossTwoRuns));
        IMongoCollection<BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("chat_history");

        var options = new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "end-to-end",
            AgentId = "history-agent",
            // The provider takes its session id from options, so one instance serves one conversation.
            SessionId = "session-a",
        };
        await using var history = new MongoDBChatHistoryProvider(collection, options);
        await history.EnsureIndexesAsync();

        var chatClient = new RecordingChatClient("first-reply", "second-reply");
        var agent = new ChatClientAgent(
            chatClient,
            new ChatClientAgentOptions { ChatHistoryProvider = history });
        AgentSession session = await agent.CreateSessionAsync();

        await agent.RunAsync("first question", session);
        await agent.RunAsync("second question", session);

        Assert.Equal(2, chatClient.Requests.Count);
        IReadOnlyList<ChatMessage> secondRequest = chatClient.Requests[1];
        int firstUser = IndexOf(secondRequest, ChatRole.User, "first question");
        int firstAssistant = IndexOf(secondRequest, ChatRole.Assistant, "first-reply");
        int secondUser = IndexOf(secondRequest, ChatRole.User, "second question");

        Assert.True(
            firstUser >= 0 && firstAssistant > firstUser && secondUser > firstAssistant,
            "The second request should replay the first turn's user and assistant messages, in order, before the " +
            "new user message. Actual request: " + Describe(secondRequest));
    }

    [Fact(Skip = "R-026: RAG injects Tool-role messages")]
    [Trait("Category", "Integration")]
    public async Task RagContextReachesTheModelAsUserContent()
    {
        (MongoDBRAGProvider ragProvider, string retrievedText) =
            await SeedAndProvisionRagAsync(nameof(RagContextReachesTheModelAsUserContent));
        await using (ragProvider)
        {
            var ragContext = new MongoDBRAGContextProvider(ragProvider);
            var chatClient = new RecordingChatClient("answer");
            var agent = new ChatClientAgent(
                chatClient,
                new ChatClientAgentOptions { AIContextProviders = [ragContext] });
            AgentSession session = await agent.CreateSessionAsync();

            await agent.RunAsync("blue widgets", session);

            IReadOnlyList<ChatMessage> request = Assert.Single(chatClient.Requests);
            Assert.True(
                request.Any(message =>
                    message.Role != ChatRole.Tool &&
                    message.Text?.Contains(retrievedText, StringComparison.Ordinal) == true),
                "The retrieved chunk text should reach the model in a non-Tool message. Actual request: " +
                Describe(request));
        }
    }

    [Fact(Skip = "R-027: history stores injected context")]
    [Trait("Category", "Integration")]
    public async Task HistoryDoesNotPersistRagContext()
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(nameof(HistoryDoesNotPersistRagContext));
        IMongoCollection<BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("chat_history");

        var options = new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "end-to-end",
            AgentId = "history-agent",
            SessionId = "session-a",
        };
        await using var history = new MongoDBChatHistoryProvider(collection, options);
        await history.EnsureIndexesAsync();

        // The context message is injected by a minimal provider rather than by MongoDBRAGContextProvider: the real
        // RAG provider's message carries a MongoDBRAGResult (in its AdditionalProperties and its citation
        // annotation) that MongoDBChatHistoryProvider's JSON serializer cannot round-trip, so it would fail in
        // SerializeMessage before the store's message filtering (R-027) could ever be observed. Injecting the same
        // Tool-role, chunk-text context message through a serializable provider isolates R-027 exactly.
        const string RetrievedText = "Widgets ship in blue for tenant A.";
        var contextProvider = new FakeRagContextProvider(RetrievedText);
        var chatClient = new RecordingChatClient("first-reply", "second-reply");
        var agent = new ChatClientAgent(
            chatClient,
            new ChatClientAgentOptions
            {
                ChatHistoryProvider = history,
                AIContextProviders = [contextProvider],
            });
        AgentSession session = await agent.CreateSessionAsync();

        await agent.RunAsync("blue widgets", session);
        await agent.RunAsync("more blue widgets", session);

        // Non-vacuity guard: the injected context must actually have reached the model, otherwise "no injected
        // context in history" would hold merely because nothing was injected at all.
        Assert.True(
            chatClient.Requests.SelectMany(request => request).Any(message =>
                message.Text?.Contains(RetrievedText, StringComparison.Ordinal) == true),
            "The context provider injected no context into any request.");

        IReadOnlyList<ChatMessage> stored = await history.GetMessagesAsync("session-a");
        Assert.NotEmpty(stored);
        Assert.DoesNotContain(
            stored,
            message => message.Text?.Contains(RetrievedText, StringComparison.Ordinal) == true);
        Assert.All(stored, message => Assert.Contains(message.Role, new[] { ChatRole.User, ChatRole.Assistant }));
    }

    private static int IndexOf(IReadOnlyList<ChatMessage> messages, ChatRole role, string text)
    {
        for (int index = 0; index < messages.Count; index++)
        {
            if (messages[index].Role == role && messages[index].Text == text)
            {
                return index;
            }
        }

        return -1;
    }

    private static string Describe(IReadOnlyList<ChatMessage> messages) =>
        "[" + string.Join("; ", messages.Select(message => $"{message.Role.Value}:{message.Text}")) + "]";

    /// <summary>
    /// Creates a per-test database and collection, seeds one tenant-A chunk, provisions and waits for the vector
    /// index with <see cref="MongoDBRAGIndexManager"/>, and returns a provider already proven to retrieve that
    /// chunk. Atlas Search indexes newly written documents asynchronously, so the caller is handed a provider that
    /// is known to return the chunk before an agent run, keeping the run itself deterministic.
    /// </summary>
    private async Task<(MongoDBRAGProvider Provider, string RetrievedText)> SeedAndProvisionRagAsync(string testName)
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(testName);
        const string RetrievedText = "Widgets ship in blue for tenant A.";
        const string VectorIndexName = "agent_framework_rag_vector";

        IMongoDatabase database = _client.GetDatabase(_databaseName);
        await database.CreateCollectionAsync("rag_chunks");
        IMongoCollection<BsonDocument> collection = database.GetCollection<BsonDocument>("rag_chunks");
        await collection.InsertOneAsync(
            new BsonDocument
            {
                { "_id", "chunk-1" },
                { "text", RetrievedText },
                { "embedding", new BsonArray([1.0, 0.0, 0.0]) },
                { "tenant_id", "tenant-a" },
            });

        var vectorDefinition = new MongoDBVectorSearchIndexDefinition(
            VectorIndexName,
            "embedding",
            vectorDimensions: 3,
            similarity: "cosine",
            filterFieldPaths: ["tenant_id"]);
        await using (var indexManager = new MongoDBRAGIndexManager(collection, vectorDefinition, searchDefinition: null))
        {
            await indexManager.EnsureVectorSearchIndexAsync();
            await indexManager.WaitUntilVectorSearchIndexReadyAsync(IndexReadyTimeout);
        }

        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            VectorIndexName = VectorIndexName,
            TopK = 5,
            MandatoryFilter = MongoDBRAGFilter.Equal("tenant_id", "tenant-a"),
        };
        var provider = new MongoDBRAGProvider(collection, new RecordingEmbeddingGenerator(), 3, options);
        await PollUntilSearchableAsync(provider, "blue widgets", "chunk-1");
        return (provider, RetrievedText);
    }

    private static async Task PollUntilSearchableAsync(
        MongoDBRAGProvider provider,
        string query,
        string expectedId)
    {
        using var cts = new CancellationTokenSource(IndexReadyTimeout);
        try
        {
            while (true)
            {
                IReadOnlyList<MongoDBRAGResult> results = await provider.SearchAsync(query, cts.Token);
                if (results.Any(result => result.Id == expectedId))
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for '{expectedId}' to become searchable for query '{query}'.");
        }
    }

    /// <summary>
    /// Injects a single Tool-role context message carrying retrieved-chunk text, mirroring what
    /// <see cref="MongoDBRAGContextProvider"/> supplies but without the <see cref="MongoDBRAGResult"/> payload the
    /// history provider cannot serialize (see <see cref="HistoryDoesNotPersistRagContext"/>).
    /// </summary>
    private sealed class FakeRagContextProvider(string contextText) : AIContextProvider
    {
        public override IReadOnlyList<string> StateKeys => [];

        protected override ValueTask<AIContext> ProvideAIContextAsync(
            InvokingContext context,
            CancellationToken cancellationToken) =>
            new(new AIContext { Messages = [new ChatMessage(ChatRole.Tool, contextText)] });
    }
}
