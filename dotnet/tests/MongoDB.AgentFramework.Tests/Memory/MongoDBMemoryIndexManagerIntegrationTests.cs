using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Credential-gated integration coverage for <see cref="MongoDBMemoryIndexManager"/> against a real MongoDB
/// deployment: the explicit provisioner role (<c>EnsureIndexAsync</c>/<c>WaitUntilReadyAsync</c>/<c>DropIndexAsync</c>)
/// followed by the read-only runtime role (<c>ValidateIndexAsync</c>) a <see cref="MongoDBMemoryProvider"/> would
/// play in production, demonstrating the least-privilege separation docs/spec/features/index-management.md and
/// ADR 0006 describe. Runs against the per-process Atlas-local container, or <c>MONGODB_URI</c> when set.
/// </summary>
public sealed class MongoDBMemoryIndexManagerIntegrationTests : IAsyncLifetime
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
    public async Task ProvisionerRoleCreatesAndRuntimeRoleValidatesWithoutMutating()
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(nameof(ProvisionerRoleCreatesAndRuntimeRoleValidatesWithoutMutating));
        const string collectionName = "memories";
        var definition = new MongoDBVectorSearchIndexDefinition(
            indexName: "agent_framework_memory",
            vectorFieldName: "content_embedding",
            vectorDimensions: 3,
            filterFieldPaths: ["application_id", "agent_id", "user_id", "session_id"]);

        // The "provisioner" facade: a distinct instance, standing in for tooling that runs under a more
        // privileged, deployment-time identity than the runtime provider connects with.
        await using var provisioner = new MongoDBMemoryIndexManager(_client, _databaseName, collectionName, definition);

        // The "runtime" facade: read-only validation only, standing in for what a running MongoDBMemoryProvider
        // would do on every query path -- it must never create, update, or drop the index.
        await using var runtime = new MongoDBMemoryIndexManager(_client, _databaseName, collectionName, definition);

        try
        {
            await _client.GetDatabase(_databaseName).CreateCollectionAsync(collectionName);
            Assert.Null(await provisioner.GetIndexAsync());

            MongoDBIndexInfo created = await provisioner.EnsureIndexAsync(
                waitUntilReady: true,
                timeout: TimeSpan.FromMinutes(2));
            Assert.Equal(MongoDBIndexStatus.Ready, created.Status);
            Assert.True(created.Queryable);

            MongoDBIndexComparison comparison = await runtime.ValidateIndexAsync();
            Assert.True(comparison.IsCompatible);

            IReadOnlyList<MongoDBIndexInfo> indexes = await runtime.ListIndexesAsync();
            Assert.Contains(indexes, index => index.Name == "agent_framework_memory");

            // Idempotent Ensure: calling again with the index already present must not fail or attempt to
            // recreate it.
            MongoDBIndexInfo reEnsured = await provisioner.EnsureIndexAsync();
            Assert.Equal(MongoDBIndexStatus.Ready, reEnsured.Status);
        }
        finally
        {
            await provisioner.DropIndexAsync();
        }
    }
}
