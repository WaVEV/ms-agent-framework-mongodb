using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.RAG;

public sealed class MongoDBRAGContextProviderTests
{
    [Fact]
    public async Task SuppliesOneUserMessageWithOneContentPerChunk()
    {
        var state = new RAGCollectionState
        {
            Results =
            [
                new BsonDocument
                {
                    { "_id", "chunk-1" },
                    { "text", "Widgets ship in blue." },
                    { "_ragScore", 0.9 },
                    { "source", new BsonDocument { { "name", "Catalog" }, { "url", "https://example.test/c" } } },
                },
                new BsonDocument
                {
                    { "_id", "chunk-2" },
                    { "text", "Gadgets ship in red." },
                    { "_ragScore", 0.5 },
                    { "source", new BsonDocument { { "name", "Manual" } } },
                },
            ],
        };
        MongoDBRAGProvider provider = CreateProvider(state);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await InvokeAsync(contextProvider, "what color are widgets");

        ChatMessage message = RagMessage(context);
        Assert.Equal(ChatRole.User, message.Role);
        Assert.Equal(2, message.Contents.Count);
        TextContent first = Assert.IsType<TextContent>(message.Contents[0]);
        TextContent second = Assert.IsType<TextContent>(message.Contents[1]);
        Assert.Equal("Widgets ship in blue.", first.Text);
        Assert.Equal("Gadgets ship in red.", second.Text);
        Assert.Equal("chunk-1", first.AdditionalProperties!["_rag_id"]);
        Assert.Equal(0.9, first.AdditionalProperties["_rag_score"]);
        Assert.Equal("Catalog", first.AdditionalProperties["_rag_source_name"]);
        Assert.Equal("https://example.test/c", first.AdditionalProperties["_rag_source_url"]);
        Assert.Equal("chunk-2", second.AdditionalProperties!["_rag_id"]);
        Assert.Equal(0.5, second.AdditionalProperties["_rag_score"]);
        Assert.NotNull(context.Instructions);
        Assert.DoesNotContain("Widgets ship in blue.", context.Instructions);
    }

    [Fact]
    public async Task ContextMessageSerializesWithoutBsonPayload()
    {
        // R-047: a context message that reaches a serializing consumer (a chat history store, a session
        // serializer) must not carry a BsonDocument that System.Text.Json cannot write.
        var state = new RAGCollectionState
        {
            Results =
            [
                new BsonDocument
                {
                    { "_id", "chunk-1" },
                    { "text", "Widgets ship in blue." },
                    { "_ragScore", 0.9 },
                    { "source", new BsonDocument { { "name", "Catalog" }, { "url", "https://example.test/c" } } },
                    { "category", "docs" },
                },
            ],
        };
        MongoDBRAGProvider provider = CreateProvider(
            state,
            options: new MongoDBRAGProviderOptions
            {
                SearchMode = MongoDBSearchMode.VectorAnn,
                MetadataFieldNames = ["category"],
            });
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await InvokeAsync(contextProvider, "what color are widgets");

        ChatMessage message = RagMessage(context);
        string json = JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions);
        Assert.Contains("Widgets ship in blue.", json);
        // The category metadata and raw document live on the result only; none of it may leak into the message JSON.
        Assert.DoesNotContain("docs", json);
        Assert.DoesNotContain("category", json);
        Assert.DoesNotContain(
            message.AdditionalProperties!.Values,
            value => value is MongoDBRAGResult or BsonValue or BsonDocument);
    }

    [Fact]
    public async Task ContextMessageIsTaggedAsGeneratedAndNotAsFrameworkExternalInput()
    {
        var state = new RAGCollectionState
        {
            Results = [new BsonDocument { { "_id", "chunk-1" }, { "text", "Widgets ship in blue." }, { "_ragScore", 0.9 } }],
        };
        var contextProvider = new MongoDBRAGContextProvider(CreateProvider(state));

        AIContext context = await InvokeAsync(contextProvider, "what color are widgets");

        ChatMessage message = RagMessage(context);
        Assert.True((bool)message.AdditionalProperties![MongoDBRAGContextProvider.GeneratedTagKey]!);
        // The framework stamps provider output so stores can tell it from the caller's own messages.
        Assert.Equal(AgentRequestMessageSourceType.AIContextProvider, message.GetAgentRequestMessageSourceType());
    }

    [Fact]
    public async Task EmptyQueryShortCircuitsWithoutSearching()
    {
        var state = new RAGCollectionState();
        MongoDBRAGProvider provider = CreateProvider(state);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "   ")] }),
            default);

        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
        Assert.Null(context.Instructions);
        Assert.Empty(state.AggregateStages);
    }

    [Fact]
    public async Task EmptyResultsProduceAnEmptyContextWithoutInstructions()
    {
        var state = new RAGCollectionState { Results = [] };
        MongoDBRAGProvider provider = CreateProvider(state);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "query")] }),
            default);

        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
        Assert.Null(context.Instructions);
    }

    [Theory]
    [InlineData(typeof(MongoConnectionException))]
    public async Task RetrievalFailuresFailOpenToAnEmptyContext(Type _)
    {
        var state = new RAGCollectionState
        {
            AggregateException = new MongoConnectionException(
                new ConnectionId(
                    new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
                "offline"),
        };
        MongoDBRAGProvider provider = CreateProvider(state);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "query")] }),
            default);

        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
    }

    [Fact]
    public async Task EmbeddingFailuresFailOpenToAnEmptyContext()
    {
        var embeddings = new RecordingEmbeddingGenerator { Dimensions = 2 };
        MongoDBRAGProvider provider = CreateProvider(new RAGCollectionState(), embeddings);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "query")] }),
            default);

        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
    }

    [Fact]
    public async Task TimeoutFailuresFailOpenToAnEmptyContext()
    {
        var embeddings = new RecordingEmbeddingGenerator { Delay = TimeSpan.FromSeconds(5) };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            RetrievalTimeout = TimeSpan.FromMilliseconds(20),
        };
        MongoDBRAGProvider provider = CreateProvider(new RAGCollectionState(), embeddings, options);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "query")] }),
            default);

        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
    }

    [Fact]
    public async Task CancellationPropagatesRatherThanFailingOpen()
    {
        var embeddings = new RecordingEmbeddingGenerator { Delay = TimeSpan.FromSeconds(5) };
        MongoDBRAGProvider provider = CreateProvider(new RAGCollectionState(), embeddings);
        var contextProvider = new MongoDBRAGContextProvider(provider);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "query")] }),
            cancellation.Token).AsTask());
    }

    [Fact]
    public async Task RecentMessageWindowLimitsQueryConstruction()
    {
        var state = new RAGCollectionState();
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBRAGProvider provider = CreateProvider(state, embeddings);
        var contextProvider = new MongoDBRAGContextProvider(
            provider,
            new MongoDBRAGContextProviderOptions { MaxRecentMessages = 1 });

        await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext
                {
                    Messages =
                    [
                        new ChatMessage(ChatRole.User, "first"),
                        new ChatMessage(ChatRole.User, "second"),
                    ],
                }),
            default);

        Assert.Equal(["second"], Assert.Single(embeddings.Calls));
    }

    [Fact]
    public async Task QuerySelectionOnlyIncludesNonEmptyUserAndAssistantMessages()
    {
        var state = new RAGCollectionState();
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBRAGProvider provider = CreateProvider(state, embeddings);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext
                {
                    Messages =
                    [
                        new ChatMessage(ChatRole.System, "system prompt"),
                        new ChatMessage(ChatRole.User, "  "),
                        new ChatMessage(ChatRole.User, "what color are widgets"),
                        new ChatMessage(ChatRole.Tool, "unrelated tool output"),
                        new ChatMessage(ChatRole.Assistant, "widgets ship in blue"),
                    ],
                }),
            default);

        string query = Assert.Single(embeddings.Calls)[0];
        Assert.Contains("what color are widgets", query);
        Assert.Contains("widgets ship in blue", query);
        Assert.DoesNotContain("system prompt", query);
        Assert.DoesNotContain("unrelated tool output", query);
    }

    [Fact]
    public async Task QuerySelectionExcludesProviderGeneratedRagContextPreventingSelfRetrieval()
    {
        var state = new RAGCollectionState();
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBRAGProvider provider = CreateProvider(state, embeddings);
        var contextProvider = new MongoDBRAGContextProvider(provider);
        var generatedMessage = new ChatMessage(ChatRole.Assistant, "Widgets ship in blue by default.")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [MongoDBRAGContextProvider.GeneratedTagKey] = true,
            },
        };

        await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext
                {
                    Messages =
                    [
                        new ChatMessage(ChatRole.User, "what color are widgets"),
                        generatedMessage,
                    ],
                }),
            default);

        // The generated message carries the deterministic tag even though its role is Assistant, so role
        // filtering alone would not have excluded it; only tag-based exclusion prevents this self-retrieval
        // feedback loop.
        string query = Assert.Single(embeddings.Calls)[0];
        Assert.Contains("what color are widgets", query);
        Assert.DoesNotContain("Widgets ship in blue by default.", query);
    }

    [Fact]
    public async Task MaxRecentMessagesWindowAppliesAfterFilteringNotBeforeIt()
    {
        var state = new RAGCollectionState();
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBRAGProvider provider = CreateProvider(state, embeddings);
        var contextProvider = new MongoDBRAGContextProvider(
            provider,
            new MongoDBRAGContextProviderOptions { MaxRecentMessages = 1 });
        var generatedMessage = new ChatMessage(ChatRole.User, "stale generated context")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [MongoDBRAGContextProvider.GeneratedTagKey] = true,
            },
        };

        await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext
                {
                    Messages =
                    [
                        new ChatMessage(ChatRole.User, "first"),
                        new ChatMessage(ChatRole.Assistant, "second"),
                        generatedMessage,
                    ],
                }),
            default);

        // If MaxRecentMessages windowed the raw messages before role/tag filtering, the trailing generated User
        // message would be the only one kept by the window and then filtered away entirely, producing an empty
        // query and no embedding call at all. Filtering first proves "second" -- the most recent real
        // conversation message -- is what gets embedded.
        Assert.Equal(["second"], Assert.Single(embeddings.Calls));
    }

    [Fact]
    public async Task ContextMessagesKeepTheCompleteResultOnTheCitation()
    {
        var state = new RAGCollectionState
        {
            Results =
            [
                new BsonDocument
                {
                    { "_id", "chunk-1" },
                    { "text", "Widgets ship in blue." },
                    { "_ragScore", 0.9 },
                    { "source", new BsonDocument { { "name", "Catalog" }, { "url", "https://example.test/c" } } },
                    { "category", "docs" },
                },
            ],
        };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            MetadataFieldNames = ["category"],
        };
        MongoDBRAGProvider provider = CreateProvider(state, options: options);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "what color are widgets")] }),
            default);

        ChatMessage message = Assert.Single(
            context.Messages!,
            candidate => candidate.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
        TextContent content = Assert.IsType<TextContent>(Assert.Single(message.Contents));
        CitationAnnotation citation = Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!));
        var result = Assert.IsType<MongoDBRAGResult>(citation.RawRepresentation);
        Assert.Equal("chunk-1", result.Id);
        Assert.Equal(0.9, result.Score);
        Assert.Equal("docs", result.Metadata["category"].AsString);
        Assert.Equal("docs", result.RawDocument["category"].AsString);
    }

    [Fact]
    public async Task ContextMessagesCarryStandardCitationAnnotationsWithSourceNameAndUrl()
    {
        var state = new RAGCollectionState
        {
            Results =
            [
                new BsonDocument
                {
                    { "_id", "chunk-1" },
                    { "text", "Widgets ship in blue." },
                    { "_ragScore", 0.9 },
                    { "source", new BsonDocument { { "name", "Catalog" }, { "url", "https://example.test/c" } } },
                },
            ],
        };
        MongoDBRAGProvider provider = CreateProvider(state);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "what color are widgets")] }),
            default);

        ChatMessage message = Assert.Single(
            context.Messages!,
            candidate => candidate.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
        TextContent content = Assert.IsType<TextContent>(Assert.Single(message.Contents));
        CitationAnnotation citation = Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!));
        // Source name/link must be visible to the model through the framework's standard citation annotation
        // shape, matching TextSearchProvider's citation semantics per rag.md 364-373.
        Assert.Equal("Catalog", citation.Title);
        Assert.Equal(new Uri("https://example.test/c"), citation.Url);
        // The complete MongoDBRAGResult (score, metadata, raw BSON) must still be reachable, not reduced to the
        // narrower citation shape, per rag.md 369-372.
        var raw = Assert.IsType<MongoDBRAGResult>(citation.RawRepresentation);
        Assert.Equal("chunk-1", raw.Id);
        Assert.Equal(0.9, raw.Score);
    }

    [Fact]
    public async Task EachChunkContentCarriesItsOwnCitation()
    {
        var state = new RAGCollectionState
        {
            Results =
            [
                new BsonDocument
                {
                    { "_id", "chunk-1" }, { "text", "Widgets ship in blue." }, { "_ragScore", 0.9 },
                    { "source", new BsonDocument { { "name", "Catalog" }, { "url", "https://example.test/c" } } },
                },
                new BsonDocument
                {
                    { "_id", "chunk-2" }, { "text", "Gadgets ship in red." }, { "_ragScore", 0.5 },
                    { "source", new BsonDocument { { "name", "Manual" }, { "url", "https://example.test/m" } } },
                },
            ],
        };
        var contextProvider = new MongoDBRAGContextProvider(CreateProvider(state));

        AIContext context = await InvokeAsync(contextProvider, "what color are widgets");

        ChatMessage message = RagMessage(context);
        CitationAnnotation[] citations = message.Contents
            .Cast<TextContent>()
            .Select(content => Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!)))
            .ToArray();
        Assert.Equal(["Catalog", "Manual"], citations.Select(citation => citation.Title));
        Assert.Equal(
            [new Uri("https://example.test/c"), new Uri("https://example.test/m")],
            citations.Select(citation => citation.Url));
        Assert.Equal(
            ["chunk-1", "chunk-2"],
            citations.Select(citation => Assert.IsType<MongoDBRAGResult>(citation.RawRepresentation).Id));
    }

    [Fact]
    public async Task ChunkWithoutASourceHasNoCitationTitleOrUrlButKeepsItsText()
    {
        var state = new RAGCollectionState
        {
            Results = [new BsonDocument { { "_id", "chunk-1" }, { "text", "Widgets ship in blue." }, { "_ragScore", 0.9 } }],
        };
        var contextProvider = new MongoDBRAGContextProvider(CreateProvider(state));

        AIContext context = await InvokeAsync(contextProvider, "what color are widgets");

        TextContent content = Assert.IsType<TextContent>(Assert.Single(RagMessage(context).Contents));
        Assert.Equal("Widgets ship in blue.", content.Text);
        CitationAnnotation citation = Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!));
        Assert.Null(citation.Title);
        Assert.Null(citation.Url);
        Assert.Equal("chunk-1", content.AdditionalProperties!["_rag_id"]);
    }

    [Fact]
    public async Task ContextMessagesOmitCitationUrlWhenSourceUrlIsMissingOrInvalid()
    {
        var state = new RAGCollectionState
        {
            Results =
            [
                new BsonDocument
                {
                    { "_id", "chunk-1" },
                    { "text", "Widgets ship in blue." },
                    { "_ragScore", 0.9 },
                    { "source", new BsonDocument { { "name", "Catalog" } } },
                },
            ],
        };
        MongoDBRAGProvider provider = CreateProvider(state);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "what color are widgets")] }),
            default);

        ChatMessage message = Assert.Single(
            context.Messages!,
            candidate => candidate.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
        TextContent content = Assert.IsType<TextContent>(Assert.Single(message.Contents));
        CitationAnnotation citation = Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!));
        Assert.Equal("Catalog", citation.Title);
        Assert.Null(citation.Url);
    }

    [Fact]
    public async Task HybridSearchWorksTransparentlyThroughTheContextAdapter()
    {
        var state = new RAGCollectionState
        {
            Results =
            [
                new BsonDocument
                {
                    { "_id", "chunk-1" },
                    { "text", "Widgets ship in blue." },
                    { "_ragScore", 0.031 },
                    { "source", new BsonDocument { { "name", "Catalog" }, { "url", "https://example.test/c" } } },
                },
            ],
            SearchIndexes = [RAGIndexFixtures.ValidVectorIndex(), RAGIndexFixtures.ValidSearchIndex()],
        };
        var options = new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.HybridRrf };
        MongoDBRAGProvider provider = CreateProvider(state, options: options);
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "what color are widgets")] }),
            default);

        ChatMessage message = Assert.Single(
            context.Messages!,
            candidate => candidate.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
        TextContent content = Assert.IsType<TextContent>(Assert.Single(message.Contents));
        Assert.Equal("chunk-1", content.AdditionalProperties!["_rag_id"]);
        Assert.Equal(0.031, content.AdditionalProperties["_rag_score"]);
        BsonDocument rankFusionStage = state.AggregateStages[0]["$rankFusion"].AsBsonDocument;
        Assert.True(rankFusionStage.Contains("input"));
    }

    private static ChatMessage RagMessage(AIContext context) =>
        Assert.Single(
            context.Messages!,
            candidate => candidate.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);

    private static ValueTask<AIContext> InvokeAsync(MongoDBRAGContextProvider contextProvider, string userText) =>
        contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, userText)] }),
            default);

    private static MongoDBRAGProvider CreateProvider(
        RAGCollectionState state,
        RecordingEmbeddingGenerator? embeddings = null,
        MongoDBRAGProviderOptions? options = null) =>
        new(
            RAGCollectionProxy.Create(state),
            embeddings ?? new RecordingEmbeddingGenerator(),
            3,
            options ?? new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });

    private sealed class StubAgent : AIAgent
    {
        protected override ValueTask<AgentSession> CreateSessionCoreAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedSession,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session,
            AgentRunOptions? options,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session,
            AgentRunOptions? options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
