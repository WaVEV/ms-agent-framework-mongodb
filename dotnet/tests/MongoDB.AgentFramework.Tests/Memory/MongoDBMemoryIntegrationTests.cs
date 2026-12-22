using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

public sealed class MongoDBMemoryIntegrationTests : IAsyncLifetime
{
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
    [Trait("Category", "integration-memory")]
    [Trait("Category", "Integration")]
    public async Task StoreSearchAndScopedCleanupOnConfiguredDeployment()
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(nameof(StoreSearchAndScopedCleanupOnConfiguredDeployment));
        const string collectionName = "memories";
        var provider = new MongoDBMemoryProvider(
            _client,
            _databaseName,
            collectionName,
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(
                new MongoDBMemoryScope("integration-memory", userId: "user-a")),
            new MongoDBMemoryProviderOptions { NumCandidates = 10 });
        var other = new MongoDBMemoryProvider(
            _client,
            _databaseName,
            collectionName,
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(
                new MongoDBMemoryScope("integration-memory", userId: "user-b")),
            new MongoDBMemoryProviderOptions { NumCandidates = 10 });
        try
        {
            await provider.StoreAsync(
                [new ChatMessage(ChatRole.User, "Remember that blue is preferred.")],
                new MongoDBMemoryScope(
                    "integration-memory",
                    userId: "user-a",
                    sessionId: "session-a"));
            await other.StoreAsync(
                [new ChatMessage(ChatRole.User, "Cross-tenant blue must not be returned.")],
                new MongoDBMemoryScope(
                    "integration-memory",
                    userId: "user-b",
                    sessionId: "session-b"));
            await provider.EnsureVectorSearchIndexAsync(
                waitUntilReady: true,
                timeout: TimeSpan.FromMinutes(2));

            IReadOnlyList<MongoDBMemorySearchResult> results =
                await provider.SearchAsync(
                    "blue",
                    new MongoDBMemoryScope("integration-memory", userId: "user-a"),
                    maxResults: 10,
                    exact: true);

            Assert.Single(results);
            Assert.Equal(
                "Remember that blue is preferred.",
                results[0].Message.Text);
            Assert.Equal(
                1,
                await provider.ClearSessionAsync(
                    "session-a",
                    new MongoDBMemoryScope("integration-memory", userId: "user-a")));
        }

        finally
        {
            await provider.DisposeAsync();
            await other.DisposeAsync();
        }
    }
}
