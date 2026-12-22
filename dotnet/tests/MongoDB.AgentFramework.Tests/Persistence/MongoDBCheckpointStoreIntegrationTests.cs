using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Persistence;

public sealed class MongoDBCheckpointStoreIntegrationTests : IAsyncLifetime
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
    [Trait("Category", "integration-persistence")]
    [Trait("Category", "Integration")]
    public async Task ExactRoundTripLineagePaginationTtlAndAuthorizedCleanup()
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(nameof(ExactRoundTripLineagePaginationTtlAndAuthorizedCleanup));
        IMongoCollection<MongoDB.Bson.BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<MongoDB.Bson.BsonDocument>("checkpoints");

        static MongoDBCheckpointStoreOptions Options(string tenantId) =>
            new()
            {
                TenantId = tenantId,
                WorkflowId = "integration-persistence-workflow",
                DefaultExpiration = TimeSpan.FromDays(1),
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            };

        var store = new MongoDBCheckpointStore(collection, Options("tenant-a"));
        var otherTenant = new MongoDBCheckpointStore(collection, Options("tenant-b"));
        try
        {
            await store.EnsureIndexesAsync();
            await store.ValidateIndexesAsync();

            JsonElement payload = JsonDocument.Parse("""{"resume_state":"running","step":1}""").RootElement;
            MongoDBCheckpointRecord root = await store.SaveCheckpointAsync("run-a", "root", payload);
            MongoDBCheckpointRecord child = await store.SaveCheckpointAsync(
                "run-a", "child", payload, parentCheckpointId: "root");

            MongoDBCheckpointRecord? crossTenant = await otherTenant.LoadCheckpointAsync("run-a", "root");
            Assert.Null(crossTenant);

            // Retrying an identical save after real elapsed time should converge (not conflict) on the
            // originally persisted default expiry, without extending it.
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            MongoDBCheckpointRecord rootRetried = await store.SaveCheckpointAsync("run-a", "root", payload);
            Assert.Equal(root.Sequence, rootRetried.Sequence);
            Assert.Equal(root.ExpiresAt, rootRetried.ExpiresAt);

            MongoDBCheckpointRecord? latest = await store.GetLatestCheckpointAsync("run-a");
            Assert.NotNull(latest);
            Assert.Equal(child.CheckpointId, latest!.CheckpointId);

            MongoDBCheckpointPage page = await store.ListCheckpointsAsync("run-a", limit: 1);
            Assert.Single(page.Items);
            Assert.NotNull(page.ContinuationToken);
            MongoDBCheckpointPage secondPage =
                await store.ListCheckpointsAsync("run-a", limit: 1, page.ContinuationToken);
            Assert.Single(secondPage.Items);
            Assert.Null(secondPage.ContinuationToken);

            MongoDBCheckpointRecord? reloaded = await store.LoadCheckpointAsync("run-a", "root");
            Assert.NotNull(reloaded);
            Assert.Equal("running", reloaded!.Payload.GetProperty("resume_state").GetString());
            Assert.NotNull(reloaded.ExpiresAt);

            Assert.True(await store.DeleteCheckpointAsync("run-a", "child"));
            Assert.Null(await store.LoadCheckpointAsync("run-a", "child"));
        }
        finally
        {
            await store.DisposeAsync();
            await otherTenant.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "integration-persistence")]
    [Trait("Category", "Integration")]
    public async Task ConcurrentSaveCheckpointAsyncCallsAgainstARealDeploymentAllocateGaplessDistinctSequences()
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(nameof(ConcurrentSaveCheckpointAsyncCallsAgainstARealDeploymentAllocateGaplessDistinctSequences));
        IMongoCollection<MongoDB.Bson.BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<MongoDB.Bson.BsonDocument>("checkpoints");

        var store = new MongoDBCheckpointStore(
            collection,
            new MongoDBCheckpointStoreOptions
            {
                TenantId = "tenant-concurrency",
                WorkflowId = "integration-persistence-workflow",
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            });
        try
        {
            const int writerCount = 10;
            JsonElement payload = JsonDocument.Parse("""{"resume_state":"running"}""").RootElement;

            // A real replica-set/mongos transaction serializes the shared per-session sequence-counter
            // increment; genuinely concurrent writers must still converge on a gapless, duplicate-free
            // sequence assignment, proving the transactional allocation is actually atomic under real
            // cross-process-shaped concurrency, not merely in the deterministic in-memory fake.
            MongoDBCheckpointRecord[] records = await Task.WhenAll(
                Enumerable.Range(0, writerCount)
                    .Select(i => store.SaveCheckpointAsync("run-concurrent", $"writer-{i}", payload)));

            long[] sequences = records.Select(record => record.Sequence).Order().ToArray();
            Assert.Equal(Enumerable.Range(1, writerCount).Select(i => (long)i), sequences);

            MongoDBCheckpointPage page = await store.ListCheckpointsAsync("run-concurrent", limit: writerCount + 1);
            Assert.Equal(writerCount, page.Items.Count);
            Assert.Null(page.ContinuationToken);
            Assert.Equal(sequences, page.Items.Select(item => item.Sequence).ToArray());
        }
        finally
        {
            await store.DisposeAsync();
        }
    }
}
