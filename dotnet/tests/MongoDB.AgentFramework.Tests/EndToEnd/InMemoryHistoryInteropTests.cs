#pragma warning disable MAAI001 // AIContextProvider is an evaluation-purposes-only API in this package version.

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.RAG;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.EndToEnd;

/// <summary>
/// The framework's own <see cref="InMemoryChatHistoryProvider"/> stores context-provider messages by default, which
/// replays retrieved chunks next to a fresh injection from the second turn on. These tests pin the supported fix:
/// an external-only store filter on that provider.
/// </summary>
public sealed class InMemoryHistoryInteropTests
{
    private const string RetrievedText = "Widgets ship in blue for tenant A.";

    [Fact]
    public async Task ExternalOnlyStoreFilterKeepsRagContextOutOfInMemoryHistory()
    {
        var state = new RAGCollectionState { Results = [ChunkDocument()] };
        var ragProvider = new MongoDBRAGProvider(
            RAGCollectionProxy.Create(state),
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });
        var chatClient = new RecordingChatClient("first-reply", "second-reply");
        var agent = new ChatClientAgent(
            chatClient,
            new ChatClientAgentOptions
            {
                ChatHistoryProvider = new InMemoryChatHistoryProvider(
                    new InMemoryChatHistoryProviderOptions
                    {
                        StorageInputRequestMessageFilter = static messages => messages.Where(
                            static message =>
                                message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External),
                    }),
                AIContextProviders = [new MongoDBRAGContextProvider(ragProvider)],
            });
        AgentSession session = await agent.CreateSessionAsync();

        await agent.RunAsync("blue widgets", session);
        state.Results = [ChunkDocument()]; // The test double's mapping consumes the document it returns.
        await agent.RunAsync("more blue widgets", session);

        Assert.Equal(2, chatClient.Requests.Count);
        foreach (IReadOnlyList<ChatMessage> request in chatClient.Requests)
        {
            Assert.Single(
                request,
                message => message.Text?.Contains(RetrievedText, StringComparison.Ordinal) == true);
        }
    }

    private static BsonDocument ChunkDocument() =>
        new() { { "_id", "chunk-1" }, { "text", RetrievedText }, { "_ragScore", 0.9 } };
}
