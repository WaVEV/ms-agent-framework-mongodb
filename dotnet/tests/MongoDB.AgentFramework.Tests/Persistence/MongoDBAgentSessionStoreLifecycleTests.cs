using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// Adversarial constructor/lifecycle tests for <see cref="MongoDBAgentSessionStore"/>: proves it constructs against the
/// resolved Agent Framework assembly, and that every constructor argument is validated entirely before an owned client
/// is created -- including that an owned client created just before a later validation/connection step fails is still
/// disposed even though no <see cref="MongoDBAgentSessionStore"/> instance is ever returned to the caller (mirrors
/// <c>MongoDBMemoryIndexManagerLifecycleTests</c>/<c>MongoDBRAGIndexManagerLifecycleTests</c>).
/// </summary>
public sealed class MongoDBAgentSessionStoreLifecycleTests
{
    private static MongoDBAgentSessionStoreOptions ValidOptions => new()
    {
        ApplicationId = "app",
        AgentId = "agent",
    };

    [Fact]
    public void ConstructorAcceptsTheResolvedAgentFrameworkAssembly()
    {
        // No runtime Agent Framework version gate (D4): the store constructs against whatever
        // Microsoft.Agents.AI.Abstractions version the app resolves -- here the 1.28 floor.
        Version? resolved = typeof(Microsoft.Agents.AI.AIAgent).Assembly.GetName().Version;
        Assert.True(resolved >= new Version(1, 28, 0, 0), $"Resolved Microsoft.Agents.AI.Abstractions {resolved}");
        var state = new SessionCollectionState();

        MongoDBAgentSessionStore store = new(SessionCollectionProxy.Create(state), ValidOptions);

        Assert.False(store.OwnsClient);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesOptionsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBAgentSessionStore(
            "mongodb://localhost:27017",
            "database",
            "sessions",
            new MongoDBAgentSessionStoreOptions { ApplicationId = "   ", AgentId = "agent" },
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return SessionFakeMongoClientProxy.Create(new SessionFakeMongoClientState());
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesTheDatabaseNameBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBAgentSessionStore(
            "mongodb://localhost:27017",
            databaseName: "   ",
            "sessions",
            ValidOptions,
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return SessionFakeMongoClientProxy.Create(new SessionFakeMongoClientState());
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorDisposesTheOwnedClientWhenLaterValidationFails()
    {
        var clientState = new SessionFakeMongoClientState
        {
            GetDatabaseException = new InvalidOperationException("boom"),
        };

        Assert.Throws<InvalidOperationException>(() => new MongoDBAgentSessionStore(
            "mongodb://localhost:27017",
            "database",
            "sessions",
            ValidOptions,
            clientFactory: _ => SessionFakeMongoClientProxy.Create(clientState)));

        // The client was created by the factory before GetDatabase failed; since no MongoDBAgentSessionStore
        // instance is ever returned to the caller, the constructor itself must dispose it or it would leak.
        Assert.Equal(1, clientState.DisposeCount);
    }

    [Fact]
    public async Task ConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoDBAgentSessionStore store = new(
            "mongodb://localhost:27017",
            "database",
            "sessions",
            ValidOptions);

        Assert.True(store.OwnsClient);
        await store.DisposeAsync();
        await store.DisposeAsync();
    }
}
