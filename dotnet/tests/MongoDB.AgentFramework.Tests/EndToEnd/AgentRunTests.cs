#pragma warning disable MAAI001 // AIContextProvider is an evaluation-purposes-only API in this package version.

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.RAG;
using MongoDB.Bson;
using MongoDB.Driver;
using MemoryEmbeddings = MongoDB.AgentFramework.Tests.Memory.RecordingEmbeddingGenerator;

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

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-history")]
    public async Task ToolCallAndResultReplayExactlyOnTheNextRun()
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(nameof(ToolCallAndResultReplayExactlyOnTheNextRun));
        IMongoCollection<BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("chat_history");
        await using var history = new MongoDBChatHistoryProvider(
            collection,
            new MongoDBChatHistoryProviderOptions
            {
                ApplicationId = "end-to-end",
                AgentId = "history-agent",
                SessionId = "session-tools",
            });
        await history.EnsureIndexesAsync();

        // Numbers the old BsonDocument.Parse path changed or rejected, carried in a tool call and its result.
        var call = new FunctionCallContent(
            "call-1",
            "lookup",
            new Dictionary<string, object?> { ["id"] = 9007199254740993L, ["price"] = 1.50m, ["limit"] = ulong.MaxValue });
        var result = new FunctionResultContent(
            "call-1",
            new Dictionary<string, object?> { ["total"] = 12345678901234567890.123456789m, ["delta"] = -0.0 });
        var script = new ChatResponse(
        [
            new ChatMessage(ChatRole.Assistant, [call]),
            new ChatMessage(ChatRole.Tool, [result]),
            new ChatMessage(ChatRole.Assistant, "done"),
        ]);
        var chatClient = new ScriptedChatClient(script, new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions { ChatHistoryProvider = history });
        AgentSession session = await agent.CreateSessionAsync();

        await agent.RunAsync("look it up", session);
        await agent.RunAsync("again", session);

        // Two requests, one per run, and the replayed content must be new instances read back from storage rather
        // than the scripted objects themselves (a function-invoking client could call the inner client twice in run 1).
        Assert.Equal(2, chatClient.Requests.Count);
        IReadOnlyList<ChatMessage> replayed = chatClient.Requests[1];
        FunctionCallContent replayedCall = Assert.IsType<FunctionCallContent>(
            Assert.Single(Assert.Single(replayed, m => m.Contents.OfType<FunctionCallContent>().Any()).Contents));
        FunctionResultContent replayedResult = Assert.IsType<FunctionResultContent>(
            Assert.Single(Assert.Single(replayed, m => m.Contents.OfType<FunctionResultContent>().Any()).Contents));
        Assert.NotSame(call, replayedCall);
        Assert.NotSame(result, replayedResult);
        Assert.Equal(call.CallId, replayedCall.CallId);
        Assert.Equal(result.CallId, replayedResult.CallId);
        Assert.Equal(Json(call), Json(replayedCall));
        Assert.Equal(Json(result), Json(replayedResult));
        Assert.True(
            IndexOfContent<FunctionCallContent>(replayed) < IndexOfContent<FunctionResultContent>(replayed),
            "The call must come before its result. Actual request: " + Describe(replayed));
    }

    private static string Json(AIContent content) =>
        System.Text.Json.JsonSerializer.Serialize(content, AgentAbstractionsJsonUtilities.DefaultOptions);

    private static int IndexOfContent<T>(IReadOnlyList<ChatMessage> messages)
        where T : AIContent
    {
        for (int i = 0; i < messages.Count; i++)
        {
            if (messages[i].Contents.OfType<T>().Any())
            {
                return i;
            }
        }

        return -1;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RagContextReachesTheModelAsUserContent()
    {
        (MongoDBRAGProvider ragProvider, string retrievedText, _) =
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
            ChatMessage context = Assert.Single(
                request,
                message => message.Text?.Contains(retrievedText, StringComparison.Ordinal) == true);
            Assert.Equal(ChatRole.User, context.Role);
            Assert.DoesNotContain(request, message => message.Role == ChatRole.Tool);
            TextContent chunk = Assert.IsType<TextContent>(Assert.Single(context.Contents));
            CitationAnnotation citation = Assert.IsType<CitationAnnotation>(Assert.Single(chunk.Annotations!));
            Assert.Equal("chunk-1", Assert.IsType<MongoDBRAGResult>(citation.RawRepresentation).Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task HistoryAndRagWorkTogetherOnOneAgent(bool streaming)
    {
        // R-027 and R-047: with both providers on one agent the run must not fail, the retrieved chunk must be
        // injected on every turn, and it must never be stored in, replayed from, or embedded as part of a later
        // query.
        (MongoDBRAGProvider ragProvider, string retrievedText, RecordingEmbeddingGenerator embeddings) =
            await SeedAndProvisionRagAsync(nameof(HistoryAndRagWorkTogetherOnOneAgent));
        await using (ragProvider)
        await using (MongoDBChatHistoryProvider history = await CreateHistoryProviderAsync())
        {
            var chatClient = new RecordingChatClient("first-reply", "second-reply");
            var agent = new ChatClientAgent(
                chatClient,
                new ChatClientAgentOptions
                {
                    ChatHistoryProvider = history,
                    AIContextProviders = [new MongoDBRAGContextProvider(ragProvider)],
                });
            AgentSession session = await agent.CreateSessionAsync();

            await RunAsync(agent, "blue widgets", session, streaming);
            await RunAsync(agent, "more blue widgets", session, streaming);

            AssertEachRequestCarries(chatClient, retrievedText);
            AssertSecondRequestReplaysTheFirstTurn(chatClient);
            await AssertOnlyTheConversationIsStoredAsync(history);

            // The query for the second turn is built from the conversation, never from the injected chunk.
            string[] queries = embeddings.Calls.SelectMany(call => call).ToArray();
            Assert.Contains(queries, query => query.Contains("more blue widgets", StringComparison.Ordinal));
            Assert.DoesNotContain(queries, query => query.Contains(retrievedText, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task HistoryKeepsMemoryAndRagContextOutOfTheTranscript(bool ragFirst)
    {
        // History, Memory and RAG on one agent, in either provider order: each turn injects the recalled memory
        // and the retrieved chunk once, and only the conversation itself is stored in history.
        (MongoDBRAGProvider ragProvider, string retrievedText, _) =
            await SeedAndProvisionRagAsync(nameof(HistoryKeepsMemoryAndRagContextOutOfTheTranscript));
        await using (ragProvider)
        {
            const string RememberedText = "Remember that the customer prefers blue.";
            var scope = new MongoDBMemoryScope("end-to-end", userId: "user-a");
            await using var memory = new MongoDBMemoryProvider(
                _client,
                _databaseName!,
                "memories",
                new MemoryEmbeddings(),
                3,
                _ => new MongoDBMemoryProvider.State(scope),
                new MongoDBMemoryProviderOptions { NumCandidates = 10 });
            await memory.StoreAsync([new ChatMessage(ChatRole.User, RememberedText)], scope);
            await memory.EnsureVectorSearchIndexAsync(waitUntilReady: true, timeout: IndexReadyTimeout);
            await PollUntilAsync(
                async () => (await memory.SearchAsync("blue", scope, maxResults: 5)).Count > 0,
                "the stored memory to become searchable");

            await using MongoDBChatHistoryProvider history = await CreateHistoryProviderAsync();
            var rag = new MongoDBRAGContextProvider(ragProvider);
            var chatClient = new RecordingChatClient("first-reply", "second-reply");
            var agent = new ChatClientAgent(
                chatClient,
                new ChatClientAgentOptions
                {
                    ChatHistoryProvider = history,
                    AIContextProviders = ragFirst ? [rag, memory] : [memory, rag],
                });
            AgentSession session = await agent.CreateSessionAsync();

            await agent.RunAsync("blue widgets", session);
            await agent.RunAsync("more blue widgets", session);

            AssertEachRequestCarries(chatClient, retrievedText, RememberedText);
            await AssertOnlyTheConversationIsStoredAsync(history);
        }
    }

    [Fact]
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

        // Any context provider's output is kept out of history, whatever its role. This one injects a Tool-role
        // message; HistoryAndRagWorkTogetherOnOneAgent covers the real RAG provider.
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

    private async Task<MongoDBChatHistoryProvider> CreateHistoryProviderAsync()
    {
        IMongoCollection<BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("chat_history");
        var history = new MongoDBChatHistoryProvider(collection, new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "end-to-end",
            AgentId = "history-agent",
            SessionId = "session-a",
        });
        await history.EnsureIndexesAsync();
        return history;
    }

    private static async Task RunAsync(ChatClientAgent agent, string text, AgentSession session, bool streaming)
    {
        if (!streaming)
        {
            await agent.RunAsync(text, session);
            return;
        }

        await foreach (AgentResponseUpdate _ in agent.RunStreamingAsync(text, session))
        {
        }
    }

    /// <summary>Each request must contain every text exactly once, so nothing is injected twice or replayed.</summary>
    private static void AssertEachRequestCarries(RecordingChatClient chatClient, params string[] contextTexts)
    {
        Assert.Equal(2, chatClient.Requests.Count);
        foreach (IReadOnlyList<ChatMessage> request in chatClient.Requests)
        {
            foreach (string text in contextTexts)
            {
                Assert.Single(request, message => message.Text?.Contains(text, StringComparison.Ordinal) == true);
            }

            Assert.DoesNotContain(request, message => message.Role == ChatRole.Tool);
        }
    }

    private static void AssertSecondRequestReplaysTheFirstTurn(RecordingChatClient chatClient)
    {
        IReadOnlyList<ChatMessage> secondRequest = chatClient.Requests[1];
        int firstUser = IndexOf(secondRequest, ChatRole.User, "blue widgets");
        int firstAssistant = IndexOf(secondRequest, ChatRole.Assistant, "first-reply");
        int secondUser = IndexOf(secondRequest, ChatRole.User, "more blue widgets");
        Assert.True(
            firstUser >= 0 && firstAssistant > firstUser && secondUser > firstAssistant,
            "The second request should replay the first turn in order before the new question. Actual request: " +
            Describe(secondRequest));
    }

    private static async Task AssertOnlyTheConversationIsStoredAsync(MongoDBChatHistoryProvider history)
    {
        IReadOnlyList<ChatMessage> stored = await history.GetMessagesAsync("session-a");
        Assert.Equal(
            ["blue widgets", "first-reply", "more blue widgets", "second-reply"],
            stored.Select(message => message.Text));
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
    private async Task<(MongoDBRAGProvider Provider, string RetrievedText, RecordingEmbeddingGenerator Embeddings)> SeedAndProvisionRagAsync(
        string testName)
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
        var embeddings = new RecordingEmbeddingGenerator();
        var provider = new MongoDBRAGProvider(collection, embeddings, 3, options);
        await PollUntilSearchableAsync(provider, "blue widgets", "chunk-1");
        return (provider, RetrievedText, embeddings);
    }

    private static async Task PollUntilAsync(Func<Task<bool>> condition, string description)
    {
        using var cts = new CancellationTokenSource(IndexReadyTimeout);
        try
        {
            while (!await condition())
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {description}.");
        }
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
    /// Injects a single Tool-role context message, to show that history keeps out injected context of any role
    /// (see <see cref="HistoryDoesNotPersistRagContext"/>).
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
