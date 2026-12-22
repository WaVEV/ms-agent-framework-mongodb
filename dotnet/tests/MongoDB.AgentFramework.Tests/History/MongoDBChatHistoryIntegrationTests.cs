using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

public sealed class MongoDBChatHistoryIntegrationTests : IAsyncLifetime
{
    private MongoClient _client = null!;
    private string? _databaseName;
    private readonly List<string> _extraDatabases = [];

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

        foreach (string database in _extraDatabases)
        {
            await _client.DropDatabaseAsync(database);
        }

        _client?.Dispose();
    }

    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ExactReloadRetryIsolationAndAuthorizedCleanup()
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(nameof(ExactReloadRetryIsolationAndAuthorizedCleanup));
        IMongoCollection<MongoDB.Bson.BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<MongoDB.Bson.BsonDocument>("chat_history");

        static MongoDBChatHistoryProviderOptions Options(string tenantId) =>
            new()
            {
                TenantId = tenantId,
                ApplicationId = "integration-history",
                AgentId = "history-agent",
                SessionId = "session-a",
                MaxMessages = 3,
                Retention = TimeSpan.FromDays(1),
            };

        var provider = new MongoDBChatHistoryProvider(collection, Options("tenant-a"));
        var reloaded = new MongoDBChatHistoryProvider(collection, Options("tenant-a"));
        var otherTenant = new MongoDBChatHistoryProvider(collection, Options("tenant-b"));
        try
        {
            await provider.EnsureIndexesAsync();
            await provider.ValidateIndexesAsync();
            ChatMessage[] firstBatch =
            [
                new(
                    ChatRole.User,
                    [
                        new TextContent("weather"),
                        new UriContent("https://example.invalid/radar.png", "image/png"),
                    ])
                {
                    MessageId = "input-1",
                    AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        ["fixture"] = new Dictionary<string, object?> { ["lossless"] = true },
                    },
                },
                new(
                    ChatRole.Assistant,
                    [new FunctionCallContent(
                        "weather-1",
                        "weather",
                        new Dictionary<string, object?> { ["city"] = "London" })])
                {
                    MessageId = "call-1",
                },
                new(
                    ChatRole.Tool,
                    [new FunctionResultContent(
                        "weather-1",
                        new Dictionary<string, object?> { ["temperature"] = 19 })])
                {
                    MessageId = "result-1",
                },
            ];
            await provider.SaveMessagesAsync("session-a", firstBatch);
            await provider.SaveMessagesAsync("session-a", firstBatch);
            await otherTenant.SaveMessagesAsync(
                "session-a",
                [new ChatMessage(ChatRole.User, "isolated") { MessageId = "other-1" }]);
            await reloaded.SaveMessagesAsync(
                "session-a",
                [new ChatMessage(ChatRole.Assistant, "It is 19 C.") { MessageId = "answer-1" }]);

            IReadOnlyList<ChatMessage> restored = await reloaded.GetMessagesAsync("session-a");

            Assert.Equal(["call-1", "result-1", "answer-1"], restored.Select(m => m.MessageId));
            Assert.IsType<FunctionCallContent>(restored[0].Contents.Single());
            Assert.IsType<FunctionResultContent>(restored[1].Contents.Single());
            Assert.Equal(4, await reloaded.ClearMessagesAsync("session-a"));
            Assert.Equal(
                ["other-1"],
                (await otherTenant.GetMessagesAsync("session-a")).Select(m => m.MessageId));
            Assert.Equal(1, await otherTenant.ClearMessagesAsync("session-a"));
        }
        finally
        {
            await provider.DisposeAsync();
            await reloaded.DisposeAsync();
            await otherTenant.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task NumbersAndTextReadBackExactlyFromARealServer()
    {
        _databaseName = MongoTestEnvironment.CreateDatabaseName(nameof(NumbersAndTextReadBackExactlyFromARealServer));
        IMongoCollection<MongoDB.Bson.BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<MongoDB.Bson.BsonDocument>("chat_history");
        var options = new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "integration-history",
            AgentId = "history-agent",
            SessionId = "session-exact",
            MaxMessages = 50,
            Retention = TimeSpan.FromDays(1),
        };
        var writer = new MongoDBChatHistoryProvider(collection, options);
        var reader = new MongoDBChatHistoryProvider(collection, options);
        try
        {
            await writer.EnsureIndexesAsync();
            ChatMessage[] messages = LosslessMessageFixtures.Create();
            await writer.SaveMessagesAsync("session-exact", messages);
            await writer.SaveMessagesAsync("session-exact", LosslessMessageFixtures.Create());

            IReadOnlyList<ChatMessage> restored = await reader.GetMessagesAsync("session-exact");

            LosslessMessageFixtures.AssertExact(messages, restored);
            List<MongoDB.Bson.BsonDocument> stored = await collection
                .Find(MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_kind", "message"))
                .ToListAsync();
            Assert.Equal(messages.Length, stored.Count);
            // The bytes survive a real BSON round trip untouched; the in-memory double never encodes them.
            foreach (ChatMessage message in messages)
            {
                MongoDB.Bson.BsonDocument document = stored.Single(d => d["stable_message_id"] == message.MessageId);
                MongoDB.Bson.BsonBinaryData payload = Assert.IsType<MongoDB.Bson.BsonBinaryData>(document["message"]);
                Assert.Equal(MongoDB.Bson.BsonBinarySubType.Binary, payload.SubType);
                Assert.Equal(LosslessMessageFixtures.ExpectedBytes(message), payload.Bytes);
            }

            Assert.Equal([1L, 2, 3, 4, 5], stored.Select(d => d["sequence"].ToInt64()).Order());
            Assert.Equal(0, await collection.CountDocumentsAsync(
                MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_kind", "reservation")));
        }
        finally
        {
            await writer.DisposeAsync();
            await reader.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task LatestWindowOfBinaryPayloadsIsReturnedChronologically()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection =
            NewCollection(nameof(LatestWindowOfBinaryPayloadsIsReturnedChronologically));
        await using var writer = new MongoDBChatHistoryProvider(collection, RealOptions("window", maxMessages: 50));
        await using var reader = new MongoDBChatHistoryProvider(collection, RealOptions("window", maxMessages: 2));
        await writer.EnsureIndexesAsync();
        ChatMessage[] messages = LosslessMessageFixtures.Create();
        await writer.SaveMessagesAsync("window", messages);

        IReadOnlyList<ChatMessage> restored = await reader.GetMessagesAsync("window");

        LosslessMessageFixtures.AssertExact(messages.Skip(messages.Length - 2).ToArray(), restored);
    }

    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task PartialWriteRetriedByANewProviderInstanceConverges()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> real =
            NewCollection(nameof(PartialWriteRetriedByANewProviderInstanceConverges));
        IMongoCollection<MongoDB.Bson.BsonDocument> faulty = FailingCollectionProxy.Create(real, failOnMessageInsert: 2);
        await using var first = new MongoDBChatHistoryProvider(faulty, RealOptions("retry"));
        await first.EnsureIndexesAsync();

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => first.SaveMessagesAsync("retry", LosslessMessageFixtures.Create()));

        Assert.Equal(1, await CountAsync(real, "message"));
        Assert.Equal(1, await CountAsync(real, "reservation"));

        // A different instance has no in-memory retry state: it must find the reservation through the batch
        // fingerprint and reuse the stored first message by comparing its Binary payload on the real server.
        await using var second = new MongoDBChatHistoryProvider(real, RealOptions("retry"));
        await second.SaveMessagesAsync("retry", LosslessMessageFixtures.Create());

        LosslessMessageFixtures.AssertExact(LosslessMessageFixtures.Create(), await second.GetMessagesAsync("retry"));
        List<MongoDB.Bson.BsonDocument> stored = await real
            .Find(MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_kind", "message"))
            .Sort(MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Sort.Ascending("sequence"))
            .ToListAsync();
        Assert.Equal([1L, 2, 3, 4, 5], stored.Select(d => d["sequence"].ToInt64()));
        Assert.Equal(0, await CountAsync(real, "reservation"));
    }

    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task VersionTwoDocumentsInARealCollectionAreRejectedAndClearable()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection =
            NewCollection(nameof(VersionTwoDocumentsInARealCollectionAreRejectedAndClearable));
        await using var provider = new MongoDBChatHistoryProvider(collection, RealOptions("legacy", maxMessages: 2));
        await provider.EnsureIndexesAsync();
        var legacy = new ChatMessage(ChatRole.User, "legacy") { MessageId = "legacy" };
        await provider.SaveMessagesAsync("legacy", [legacy]);
        // Rewrite it the way schema version 2 stored it: a BSON document payload.
        await collection.UpdateOneAsync(
            new MongoDB.Bson.BsonDocument("stable_message_id", "legacy"),
            new MongoDB.Bson.BsonDocument("$set", new MongoDB.Bson.BsonDocument
            {
                { "schema_version", 2 },
                { "message", MongoDB.Bson.BsonDocument.Parse("""{"role":"user","contents":[{"$type":"text","text":"legacy"}]}""") },
            }));

        MongoDBMappingException read = await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync("legacy"));
        Assert.Contains("migration", read.Message, StringComparison.OrdinalIgnoreCase);
        MongoDBPersistenceException duplicate = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("legacy", [legacy]));
        Assert.Contains("incompatible stored data", duplicate.Message, StringComparison.Ordinal);

        Assert.Equal(1, await provider.ClearMessagesAsync("legacy"));
        await provider.SaveMessagesAsync("legacy", [new ChatMessage(ChatRole.User, "fresh") { MessageId = "fresh" }]);

        Assert.Equal(["fresh"], (await provider.GetMessagesAsync("legacy")).Select(m => m.Text));
        MongoDB.Bson.BsonDocument stored = await collection
            .Find(new MongoDB.Bson.BsonDocument("stable_message_id", "fresh")).SingleAsync();
        Assert.Equal(1L, stored["sequence"].ToInt64());
        Assert.IsType<MongoDB.Bson.BsonBinaryData>(stored["message"]);
    }

    [Theory]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    [InlineData("document")]
    [InlineData("truncated-bytes")]
    public async Task CorruptVersionThreePayloadInARealCollectionIsAMappingFailure(string shape)
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection =
            NewCollection(nameof(CorruptVersionThreePayloadInARealCollectionIsAMappingFailure) + shape);
        await using var provider = new MongoDBChatHistoryProvider(collection, RealOptions("corrupt"));
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync("corrupt", [new ChatMessage(ChatRole.User, "x") { MessageId = "m" }]);
        MongoDB.Bson.BsonValue payload = shape switch
        {
            "document" => new MongoDB.Bson.BsonDocument("role", "user"),
            "truncated-bytes" => new MongoDB.Bson.BsonBinaryData(
                "{\"role\":"u8.ToArray(),
                MongoDB.Bson.BsonBinarySubType.Binary),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
        await collection.UpdateOneAsync(
            new MongoDB.Bson.BsonDocument("stable_message_id", "m"),
            new MongoDB.Bson.BsonDocument("$set", new MongoDB.Bson.BsonDocument("message", payload)));

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync("corrupt"));
    }

    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task MessageNearTheDocumentSizeLimitRoundTripsAndResavesIdempotently()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection =
            NewCollection(nameof(MessageNearTheDocumentSizeLimitRoundTripsAndResavesIdempotently));
        await using var provider = new MongoDBChatHistoryProvider(collection, RealOptions("big"));
        await provider.EnsureIndexesAsync();
        var message = new ChatMessage(ChatRole.User, new string('a', 16 * 1024 * 1024 - 4096)) { MessageId = "big" };

        await provider.SaveMessagesAsync("big", [message]);
        await provider.SaveMessagesAsync("big", [message]);

        Assert.Equal(1, await CountAsync(collection, "message"));
        Assert.Equal(message.Text, Assert.Single(await provider.GetMessagesAsync("big")).Text);
    }

    private IMongoCollection<MongoDB.Bson.BsonDocument> NewCollection(string name)
    {
        string database = MongoTestEnvironment.CreateDatabaseName(name);
        _extraDatabases.Add(database);
        return _client.GetDatabase(database).GetCollection<MongoDB.Bson.BsonDocument>("chat_history");
    }

    private static MongoDBChatHistoryProviderOptions RealOptions(string sessionId, int maxMessages = 50) =>
        new()
        {
            ApplicationId = "integration-history",
            AgentId = "history-agent",
            SessionId = sessionId,
            MaxMessages = maxMessages,
            Retention = TimeSpan.FromDays(1),
        };

    private static Task<long> CountAsync(IMongoCollection<MongoDB.Bson.BsonDocument> collection, string kind) =>
        collection.CountDocumentsAsync(MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_kind", kind));
}
