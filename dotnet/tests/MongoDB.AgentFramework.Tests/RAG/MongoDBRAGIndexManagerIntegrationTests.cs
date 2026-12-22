using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Credential-gated integration coverage for <see cref="MongoDBRAGIndexManager"/> against a real MongoDB
/// deployment: the explicit provisioner role (<c>EnsureHybridAsync</c>/<c>WaitUntilVectorSearchIndexReadyAsync</c>/
/// <c>DropVectorSearchIndexAsync</c>/<c>DropSearchIndexAsync</c>) followed by the read-only runtime role
/// (<c>ValidateHybridAsync</c>) a <see cref="MongoDBRAGProvider"/> configured for
/// <see cref="MongoDBSearchMode.HybridRrf"/> would play in production, demonstrating the least-privilege
/// separation docs/spec/features/index-management.md and ADR 0006 describe. Runs against the per-process
/// Atlas-local container, or <c>MONGODB_URI</c> when set.
/// </summary>
public sealed class MongoDBRAGIndexManagerIntegrationTests : IAsyncLifetime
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
    [Trait("Category", "integration-index-management")]
    [Trait("Category", "Integration")]
    public async Task ProvisionerRoleCreatesBothIndexesAndRuntimeRoleValidatesWithoutMutating()
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(nameof(ProvisionerRoleCreatesBothIndexesAndRuntimeRoleValidatesWithoutMutating));
        const string collectionName = "rag_chunks";
        var vectorDefinition = new MongoDBVectorSearchIndexDefinition(
            indexName: "agent_framework_rag_vector",
            vectorFieldName: "embedding",
            vectorDimensions: 3,
            filterFieldPaths: ["tenant_id"]);
        var searchDefinition = new MongoDBSearchIndexDefinition(
            indexName: "agent_framework_rag_search",
            textFieldNames: ["text"],
            mandatoryFilter: MongoDBRAGFilter.Equal("tenant_id", "tenant-a"));

        // The "provisioner" facade: standing in for deployment-time tooling running under a more privileged
        // identity than the runtime provider connects with.
        await using var provisioner = new MongoDBRAGIndexManager(
            _client, _databaseName, collectionName, vectorDefinition, searchDefinition);

        // The "runtime" facade: read-only validation only, standing in for what a running
        // MongoDBRAGProvider configured for HybridRrf would do on every query path.
        await using var runtime = new MongoDBRAGIndexManager(
            _client, _databaseName, collectionName, vectorDefinition, searchDefinition);

        try
        {
            await _client.GetDatabase(_databaseName).CreateCollectionAsync(collectionName);
            Assert.Null(await provisioner.GetVectorSearchIndexAsync());
            Assert.Null(await provisioner.GetSearchIndexAsync());

            await provisioner.EnsureHybridAsync(waitUntilReady: true, timeout: TimeSpan.FromMinutes(2));

            await runtime.ValidateHybridAsync();

            IReadOnlyList<MongoDBIndexInfo> indexes = await runtime.ListIndexesAsync();
            Assert.Contains(indexes, index => index.Name == "agent_framework_rag_vector");
            Assert.Contains(indexes, index => index.Name == "agent_framework_rag_search");

            // Idempotent Ensure: calling again with both indexes already present must not fail.
            await provisioner.EnsureHybridAsync();
        }
        finally
        {
            await provisioner.DropVectorSearchIndexAsync();
            await provisioner.DropSearchIndexAsync();
        }
    }
}
