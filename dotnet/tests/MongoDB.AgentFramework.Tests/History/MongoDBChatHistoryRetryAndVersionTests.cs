using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Retry, duplicate and version-gate behavior that depends on the stored payload being exact bytes (R-029): the
/// duplicate check compares bytes, the batch fingerprint covers them, and documents from older schemas are
/// rejected instead of being read or overwritten.
/// </summary>
public sealed class MongoDBChatHistoryRetryAndVersionTests
{
    [Fact]
    public async Task ExplicitIdBatchRetriedFromANewProviderReusesItsReservation()
    {
        var state = new HistoryCollectionState();
        int inserts = 0;
        state.InsertHandler = (_, _) => ++inserts == 2 ? Task.FromException(Offline()) : Task.CompletedTask;
        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => Create(state).SaveMessagesAsync("session", LosslessMessageFixtures.Create()));
        state.InsertHandler = null;

        // A new instance has no in-memory retry state; the explicit-id token is derived from the batch fingerprint,
        // so it only finds the reservation if the fingerprint is the same across instances.
        MongoDBChatHistoryProvider recreated = Create(state);
        await recreated.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "later") { MessageId = "later" }]);
        await recreated.SaveMessagesAsync("session", LosslessMessageFixtures.Create());

        Assert.Equal(
            ["numbers", "text", "call", "result", "empty", "later"],
            Messages(state).OrderBy(d => d["sequence"].AsInt64).Select(d => d["message_id"].AsString));
        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], Messages(state).Select(d => d["sequence"].AsInt64).Order());
        Assert.DoesNotContain(state.Documents, d => d["_kind"] == "reservation");
    }

    [Theory]
    [InlineData("text")]
    [InlineData("number-spelling")]
    public async Task DifferentContentUnderAnExistingMessageIdIsRejected(string variant)
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = Create(state);
        ChatMessage first = variant == "text"
            ? new ChatMessage(ChatRole.User, "A") { MessageId = "m" }
            : new ChatMessage(ChatRole.User, "x")
            {
                MessageId = "m",
                AdditionalProperties = new AdditionalPropertiesDictionary { ["n"] = 1.50m },
            };
        ChatMessage second = variant == "text"
            ? new ChatMessage(ChatRole.User, "B") { MessageId = "m" }
            : new ChatMessage(ChatRole.User, "x")
            {
                MessageId = "m",
                AdditionalProperties = new AdditionalPropertiesDictionary { ["n"] = 1.5m },
            };
        await provider.SaveMessagesAsync("session", [first]);
        byte[] before = Messages(state).Single()["message"].AsBsonBinaryData.Bytes.ToArray();

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", [second]));

        Assert.Contains("incompatible stored data", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, Messages(state).Single()["message"].AsBsonBinaryData.Bytes);
    }

    [Fact]
    public async Task FallbackIdsAreReusedOnlyForTheByteIdenticalBatch()
    {
        var state = new HistoryCollectionState { InsertException = Offline() };
        MongoDBChatHistoryProvider provider = Create(state);
        static ChatMessage Message(decimal n) => new(ChatRole.User, "same")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["n"] = n },
        };
        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", [Message(1.50m)]));
        string failedId = state.InsertAttempts[0]["stable_message_id"].AsString;
        state.InsertException = null;

        await provider.SaveMessagesAsync("session", [Message(1.5m)]);
        await provider.SaveMessagesAsync("session", [Message(1.50m)]);

        // Same text, different number spelling: a different batch, so it must not take over the failed batch's id.
        Assert.NotEqual(failedId, state.InsertAttempts[1]["stable_message_id"].AsString);
        Assert.Equal(failedId, state.InsertAttempts[2]["stable_message_id"].AsString);
    }

    [Fact]
    public async Task JsonNullPayloadIsAMappingFailure()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = Create(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "t") { MessageId = "m" }]);
        Messages(state).Single()["message"] = new BsonBinaryData("null"u8.ToArray(), BsonBinarySubType.Binary);

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync("session"));
    }

    [Fact]
    public async Task SavingOverAVersionTwoDocumentWithTheSameIdIsRejected()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = Create(state);
        var message = new ChatMessage(ChatRole.User, "t") { MessageId = "m" };
        await provider.SaveMessagesAsync("session", [message]);
        Messages(state).Single()["schema_version"] = 2;

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", [message]));

        Assert.Contains("incompatible stored data", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReservationFromAnOlderSchemaIsRejected()
    {
        var state = new HistoryCollectionState();
        int inserts = 0;
        state.InsertHandler = (_, _) => ++inserts == 2 ? Task.FromException(Offline()) : Task.CompletedTask;
        ChatMessage[] batch =
        [
            new(ChatRole.User, "a") { MessageId = "a" },
            new(ChatRole.User, "b") { MessageId = "b" },
        ];
        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => Create(state).SaveMessagesAsync("session", batch));
        state.InsertHandler = null;
        state.Documents.Single(d => d["_kind"] == "reservation")["schema_version"] = 2;

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => Create(state).SaveMessagesAsync("session", batch));

        Assert.Contains("reservation is incompatible", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("intptr")]
    [InlineData("stream")]
    public async Task UnserializableValuesAreMappingFailuresBeforeAnyWrite(string kind)
    {
        object value = kind switch
        {
            "type" => typeof(string),
            "intptr" => new IntPtr(1),
            "stream" => new MemoryStream(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        var state = new HistoryCollectionState();

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => Create(state).SaveMessagesAsync(
                "session",
                [new ChatMessage(ChatRole.User, "t")
                {
                    AdditionalProperties = new AdditionalPropertiesDictionary { ["p"] = value },
                }]));

        Assert.Equal(0, state.OperationCount);
    }

    [Fact]
    public async Task NullMessageInADirectBatchIsAMappingFailureBeforeAnyWrite()
    {
        var state = new HistoryCollectionState();

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => Create(state).SaveMessagesAsync(
                "session",
                [new ChatMessage(ChatRole.User, "ok") { MessageId = "ok" }, null!]));

        Assert.Equal(0, state.OperationCount);
        Assert.Empty(Messages(state));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    public async Task NonObjectOrTruncatedPayloadIsAMappingFailure(string json)
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = Create(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "t") { MessageId = "m" }]);
        Messages(state).Single()["message"] = new BsonBinaryData(
            System.Text.Encoding.UTF8.GetBytes(json),
            BsonBinarySubType.Binary);

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync("session"));
    }

    [Fact]
    public async Task InvalidUtf8PayloadIsAMappingFailure()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = Create(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "t") { MessageId = "m" }]);
        Messages(state).Single()["message"] = new BsonBinaryData(
            [.. "{\"role\":\"user\",\"contents\":[{\"$type\":\"text\",\"text\":\""u8, 0xFF, 0xFE, .. "\"}]}"u8],
            BsonBinarySubType.Binary);

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync("session"));
    }

    [Fact]
    public async Task LoadedMessagesCanBeSavedAgainWithTheSameIdsWithoutConflict()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = Create(state);
        await provider.SaveMessagesAsync("session", LosslessMessageFixtures.Create());

        IReadOnlyList<ChatMessage> loaded = await provider.GetMessagesAsync("session");
        await provider.SaveMessagesAsync("session", loaded);

        Assert.Equal(loaded.Count, Messages(state).Count);
        LosslessMessageFixtures.AssertExact(loaded, await provider.GetMessagesAsync("session"));
    }

    [Fact]
    public async Task ClearRemovesVersionTwoDocumentsAndTheSessionWorksAgain()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = Create(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "old") { MessageId = "old" }]);
        BsonDocument legacy = Messages(state).Single();
        legacy["schema_version"] = 2;
        legacy["message"] = BsonDocument.Parse("""{"role":"user","contents":[{"$type":"text","text":"old"}]}""");
        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync("session"));

        await provider.ClearMessagesAsync("session");
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "new") { MessageId = "new" }]);

        Assert.Equal(["new"], (await provider.GetMessagesAsync("session")).Select(m => m.Text));
        Assert.Equal(1L, Messages(state).Single()["sequence"].AsInt64);
        Assert.IsType<BsonBinaryData>(Messages(state).Single()["message"]);
    }

    private static MongoDBChatHistoryProvider Create(HistoryCollectionState state) =>
        new(
            HistoryCollectionProxy.Create(state),
            new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent", SessionId = "session" });

    private static List<BsonDocument> Messages(HistoryCollectionState state) =>
        state.Documents.Where(d => d["_kind"] == "message").ToList();

    private static MongoConnectionException Offline() =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "offline");
}
