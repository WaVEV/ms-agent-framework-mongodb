using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// Adversarial constructor/lifecycle tests for <see cref="MongoDBCheckpointStore"/>: proves it constructs against the
/// resolved Agent Framework assembly, and that every constructor argument is validated entirely before an owned client
/// is created -- including that an owned client created just before a later validation/connection step fails is still
/// disposed even though no <see cref="MongoDBCheckpointStore"/> instance is ever returned to the caller (mirrors
/// <c>MongoDBAgentSessionStoreLifecycleTests</c>).
/// </summary>
public sealed class MongoDBCheckpointStoreLifecycleTests
{
    private static MongoDBCheckpointStoreOptions ValidOptions => new()
    {
        WorkflowId = "workflow",
        ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
    };

    [Fact]
    public void ConstructorAcceptsTheResolvedAgentFrameworkAssembly()
    {
        // No runtime Agent Framework version gate (D4): the store constructs against whatever
        // Microsoft.Agents.AI.Workflows version the app resolves -- here the 1.28 floor.
        Version? resolved = typeof(JsonCheckpointStore).Assembly.GetName().Version;
        Assert.True(resolved >= new Version(1, 28, 0, 0), $"Resolved Microsoft.Agents.AI.Workflows {resolved}");
        var state = new CheckpointCollectionState();

        MongoDBCheckpointStore store = new(CheckpointCollectionProxy.Create(state), ValidOptions);

        Assert.False(store.OwnsClient);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesOptionsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBCheckpointStore(
            "mongodb://localhost:27017",
            "database",
            "checkpoints",
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "   ",
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            },
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return CheckpointFakeMongoClientProxy.Create(new CheckpointFakeMongoClientState());
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesTheDatabaseNameBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBCheckpointStore(
            "mongodb://localhost:27017",
            databaseName: "   ",
            "checkpoints",
            ValidOptions,
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return CheckpointFakeMongoClientProxy.Create(new CheckpointFakeMongoClientState());
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorDisposesTheOwnedClientWhenLaterValidationFails()
    {
        var clientState = new CheckpointFakeMongoClientState
        {
            GetDatabaseException = new InvalidOperationException("boom"),
        };

        Assert.Throws<InvalidOperationException>(() => new MongoDBCheckpointStore(
            "mongodb://localhost:27017",
            "database",
            "checkpoints",
            ValidOptions,
            clientFactory: _ => CheckpointFakeMongoClientProxy.Create(clientState)));

        // The client was created by the factory before GetDatabase failed; since no MongoDBCheckpointStore
        // instance is ever returned to the caller, the constructor itself must dispose it or it would leak.
        Assert.Equal(1, clientState.DisposeCount);
    }

    [Fact]
    public async Task ConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoDBCheckpointStore store = new(
            "mongodb://localhost:27017",
            "database",
            "checkpoints",
            ValidOptions);

        Assert.True(store.OwnsClient);
        await store.DisposeAsync();
        await store.DisposeAsync();
    }
}
