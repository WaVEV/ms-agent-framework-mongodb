using Microsoft.Extensions.AI;
using Microsoft.Agents.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

public sealed class MongoDBChatHistoryBehaviorTests
{
    [Fact]
    public async Task MessagesRoundTripLosslesslyInDeterministicOrder()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);
        var messages = new[]
        {
            new ChatMessage(
                ChatRole.User,
                [
                    new TextContent("show weather"),
                    new UriContent("https://example.invalid/radar.png", "image/png")
                    {
                        AdditionalProperties = new AdditionalPropertiesDictionary
                        {
                            ["content-extra"] = new Dictionary<string, object?> { ["nested"] = true },
                        },
                    },
                ])
            {
                AuthorName = "Ada",
                MessageId = "message-user",
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["trace"] = new Dictionary<string, object?> { ["attempt"] = 2 },
                    ["unknown_future_property"] = "preserve-me",
                },
            },
            new ChatMessage(
                ChatRole.Assistant,
                [new FunctionCallContent("call-1", "weather", new Dictionary<string, object?> { ["city"] = "London" })])
            {
                MessageId = "message-call",
            },
            new ChatMessage(
                ChatRole.Tool,
                [new FunctionResultContent("call-1", new Dictionary<string, object> { ["temperature"] = 19 })])
            {
                MessageId = "message-result",
            },
        };

        await provider.SaveMessagesAsync("session", messages);
        IReadOnlyList<ChatMessage> restored = await provider.GetMessagesAsync("session");

        Assert.Equal(["message-user", "message-call", "message-result"], restored.Select(m => m.MessageId));
        Assert.IsType<FunctionCallContent>(restored[1].Contents.Single());
        Assert.IsType<FunctionResultContent>(restored[2].Contents.Single());
        Assert.Equal(
            "preserve-me",
            restored[0].AdditionalProperties!["unknown_future_property"]?.ToString());
        Assert.Equal([1L, 2L, 3L], MessageDocuments(state).Select(d => d["sequence"].AsInt64));
        Assert.All(MessageDocuments(state), document =>
        {
            Assert.Equal(MongoDBChatHistoryProvider.SchemaVersion, document["schema_version"]);
            Assert.Equal(1, document["framework_version"]);
            Assert.IsType<BsonBinaryData>(document["message"]);
        });
    }

    [Fact]
    public async Task PublicFrameworkContentTypesRemainGroupedAndPolymorphic()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);
        var approvedCall = new FunctionCallContent("approval-call", "remove", null);
        AIContent[] contents =
        [
            new TextContent("text"),
            new TextReasoningContent("reasoning"),
            new DataContent("data:text/plain;base64,dGVzdA==", "text/plain"),
            new UriContent("https://example.invalid/file", "text/plain"),
            new ErrorContent("error"),
            new FunctionCallContent("call", "tool", null),
            new FunctionResultContent("call", new Dictionary<string, object?> { ["ok"] = true }),
            new UsageContent(),
            new HostedFileContent("file-id"),
            new HostedVectorStoreContent("store-id"),
            new CodeInterpreterToolCallContent("code-call"),
            new CodeInterpreterToolResultContent("code-call"),
            new ImageGenerationToolCallContent("image-call"),
            new ImageGenerationToolResultContent("image-call"),
            new McpServerToolCallContent("mcp-call", "server", "tool"),
            new McpServerToolResultContent("mcp-call"),
            new WebSearchToolCallContent("search-call"),
            new WebSearchToolResultContent("search-call"),
            new ToolApprovalRequestContent("approval", approvedCall),
            new ToolApprovalResponseContent("approval", true, approvedCall),
        ];
        var message = new ChatMessage(ChatRole.Assistant, contents)
        {
            MessageId = "all-content",
        };

        await provider.SaveMessagesAsync("session", [message]);
        ChatMessage restored = Assert.Single(await provider.GetMessagesAsync("session"));

        Assert.Equal(
            contents.Select(content => content.GetType()),
            restored.Contents.Select(content => content.GetType()));
        Assert.Equal(contents.Length, restored.Contents.Count);
    }

    [Fact]
    public async Task LatestNIsScopedInMongoThenReturnedChronologically()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state, ValidOptions() with { MaxMessages = 2 });
        await provider.SaveMessagesAsync(
            "session",
            Enumerable.Range(0, 3).Select(index =>
                new ChatMessage(ChatRole.User, index.ToString()) { MessageId = $"m-{index}" }));

        IReadOnlyList<ChatMessage> messages = await provider.GetMessagesAsync("session");

        Assert.Equal(["m-1", "m-2"], messages.Select(m => m.MessageId));
        Assert.Equal(-1, state.LastFindSort!["sequence"]);
        Assert.Equal(2, state.LastFindLimit);
        Assert.Equal("app", state.LastFindFilter!["application_id"]);
        Assert.Equal("agent", state.LastFindFilter["agent_id"]);
        Assert.Equal("session", state.LastFindFilter["session_id"]);
    }

    [Fact]
    public async Task TenantlessScopeCannotReadOrClearTenantScopedDocuments()
    {
        var state = new HistoryCollectionState();
        var tenantless = CreateProvider(state);
        var tenant = CreateProvider(
            state,
            ValidOptions() with { TenantId = "tenant-a" });
        await tenantless.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "tenantless") { MessageId = "tenantless" }]);
        await tenant.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "tenant") { MessageId = "tenant" }]);

        Assert.Equal(
            ["tenantless"],
            (await tenantless.GetMessagesAsync("session")).Select(message => message.MessageId));
        BsonDocument tenantlessDocument =
            MessageDocuments(state).Single(document => document["message_id"] == "tenantless");
        Assert.True(tenantlessDocument["tenant_id"].IsBsonNull);
        Assert.True(tenantlessDocument["user_id"].IsBsonNull);
        Assert.NotEqual(
            tenantlessDocument["scope_discriminator"],
            MessageDocuments(state).Single(document => document["message_id"] == "tenant")[
                "scope_discriminator"]);

        Assert.Equal(1, await tenantless.ClearMessagesAsync("session"));
        Assert.Equal(
            ["tenant"],
            (await tenant.GetMessagesAsync("session")).Select(message => message.MessageId));
    }

    [Fact]
    public async Task AgeAndRetentionAreAppliedServerSideAndToStoredEnvelope()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(
            state,
            ValidOptions() with
            {
                MaxAge = TimeSpan.FromDays(7),
                Retention = TimeSpan.FromDays(30),
            });
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "retained") { MessageId = "retained" }]);

        await provider.GetMessagesAsync("session");

        BsonDocument document = Assert.Single(MessageDocuments(state));
        Assert.True(document.Contains("expires_at"));
        Assert.True(state.LastFindFilter!["created_at"].AsBsonDocument.Contains("$gte"));
    }

    [Fact]
    public async Task StableBatchRetryIsIdempotent()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);
        ChatMessage[] messages =
        [
            new(ChatRole.User, "same") { MessageId = "stable-1" },
            new(ChatRole.Assistant, "response") { MessageId = "stable-2" },
        ];

        await provider.SaveMessagesAsync("session", messages);
        await provider.SaveMessagesAsync("session", messages);

        Assert.Equal(2, MessageDocuments(state).Count);
    }

    [Fact]
    public async Task DirectFallbackIdsAreReusedOnlyForFailedRetry()
    {
        var state = new HistoryCollectionState { InsertException = OfflineException() };
        var provider = CreateProvider(state);

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(
                "session",
                [new ChatMessage(ChatRole.User, "same")]));
        string failedId = state.InsertAttempts[0]["stable_message_id"].AsString;

        state.InsertException = null;
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "same")]);
        string retryId = state.InsertAttempts[1]["stable_message_id"].AsString;
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "same")]);
        string laterId = state.InsertAttempts[2]["stable_message_id"].AsString;

        Assert.Equal(failedId, retryId);
        Assert.NotEqual(retryId, laterId);
        Assert.Equal(2, MessageDocuments(state).Count);
    }

    [Fact]
    public async Task PartialRetryFillsReservedSequencesBeforeLaterBatch()
    {
        var state = new HistoryCollectionState();
        int inserts = 0;
        state.InsertHandler = (_, _) =>
            ++inserts == 2
                ? Task.FromException(OfflineException())
                : Task.CompletedTask;
        var provider = CreateProvider(state);
        ChatMessage[] firstBatch =
        [
            new(ChatRole.User, "a") { MessageId = "a" },
            new(ChatRole.Assistant, "b") { MessageId = "b" },
        ];

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", firstBatch));
        BsonDocument reservation =
            state.Documents.Single(document => document["_kind"] == "reservation");
        Assert.Equal(1L, reservation["first_sequence"].AsInt64);
        Assert.Equal(2, reservation["count"].AsInt32);
        Assert.True(reservation["tenant_id"].IsBsonNull);
        Assert.True(reservation["user_id"].IsBsonNull);
        Assert.True(reservation["scope_discriminator"].IsString);
        state.InsertHandler = null;
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "later") { MessageId = "later" }]);
        await provider.SaveMessagesAsync("session", firstBatch);

        Assert.Equal(
            new Dictionary<string, long>
            {
                ["a"] = 1,
                ["b"] = 2,
                ["later"] = 3,
            },
            MessageDocuments(state).ToDictionary(
                document => document["message_id"].AsString,
                document => document["sequence"].AsInt64));
        Assert.Equal(
            ["a", "b", "later"],
            (await provider.GetMessagesAsync("session")).Select(message => message.MessageId));
        Assert.DoesNotContain(
            state.Documents,
            document => document["_kind"] == "reservation");
    }

    [Fact]
    public async Task SeparateIdenticalSuccessfulTurnsReceiveDistinctIds()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);

        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "same")]);
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "same")]);

        Assert.Equal(2, state.InsertAttempts.Count);
        Assert.NotEqual(
            state.InsertAttempts[0]["stable_message_id"],
            state.InsertAttempts[1]["stable_message_id"]);
        Assert.Equal(2, MessageDocuments(state).Count);
    }

    [Fact]
    public async Task FrameworkRetrySurvivesSessionSerializationAndProviderRecreation()
    {
        var state = new HistoryCollectionState { InsertException = OfflineException() };
        MongoDBChatHistoryProvider firstProvider = CreateProvider(state);
        var session = new TestSession();
        session.StateBag.SetValue("unrelated", new { value = 42 });

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            async () => await firstProvider.InvokedAsync(
                Invoked(session, "retry me"),
                default));
        string failedId = state.InsertAttempts[0]["stable_message_id"].AsString;
        Assert.Single(firstProvider.StateKeys);

        var restored = new TestSession(
            AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));
        state.InsertException = null;
        MongoDBChatHistoryProvider recreatedProvider = CreateProvider(state);
        await recreatedProvider.InvokedAsync(Invoked(restored, "retry me"), default);

        Assert.Equal(failedId, state.InsertAttempts[1]["stable_message_id"].AsString);
        Assert.True(restored.StateBag.TryGetValue(
            "unrelated",
            out Dictionary<string, int>? unrelated));
        Assert.Equal(42, unrelated!["value"]);
        Assert.False(restored.StateBag.TryGetValue<Dictionary<string, object>>(
            recreatedProvider.StateKeys.Single(),
            out _));
        Assert.Equal(1, restored.StateBag.Count);
    }

    [Fact]
    public async Task InFlightFrameworkStateRecoversAfterProviderRecreation()
    {
        var state = new HistoryCollectionState();
        var firstStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int insertNumber = 0;
        state.InsertHandler = async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref insertNumber) == 1)
            {
                firstStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        };
        MongoDBChatHistoryProvider firstProvider = CreateProvider(state);
        var original = new TestSession();
        using var cancellation = new CancellationTokenSource();
        Task firstAttempt = firstProvider.InvokedAsync(
            Invoked(original, "retry me"),
            cancellation.Token).AsTask();
        await firstStarted.Task;
        string inFlightId = state.InsertAttempts[0]["stable_message_id"].AsString;

        var restored = new TestSession(
            AgentSessionStateBag.Deserialize(original.StateBag.Serialize()));
        MongoDBChatHistoryProvider recreatedProvider = CreateProvider(state);
        await recreatedProvider.InvokedAsync(Invoked(restored, "retry me"), default);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstAttempt);

        Assert.Equal(inFlightId, state.InsertAttempts[1]["stable_message_id"].AsString);
        Assert.False(restored.StateBag.TryGetValue<Dictionary<string, object>>(
            recreatedProvider.StateKeys.Single(),
            out _));
    }

    [Fact]
    public async Task CancelledFrameworkAttemptReusesThenRetiresFallbackId()
    {
        var state = new HistoryCollectionState();
        bool cancel = true;
        state.InsertHandler = (_, cancellationToken) =>
        {
            if (cancel)
            {
                cancel = false;
                return Task.FromException(new OperationCanceledException(cancellationToken));
            }

            return Task.CompletedTask;
        };
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        var session = new TestSession();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await provider.InvokedAsync(Invoked(session, "same"), default));
        string cancelledId = state.InsertAttempts[0]["stable_message_id"].AsString;
        await provider.InvokedAsync(Invoked(session, "same"), default);
        string retryId = state.InsertAttempts[1]["stable_message_id"].AsString;
        await provider.InvokedAsync(Invoked(session, "same"), default);
        string laterId = state.InsertAttempts[2]["stable_message_id"].AsString;

        Assert.Equal(cancelledId, retryId);
        Assert.NotEqual(retryId, laterId);
    }

    [Fact]
    public async Task ConcurrentIdenticalFrameworkAttemptsUseDistinctIds()
    {
        var state = new HistoryCollectionState();
        var bothStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        state.InsertHandler = async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref started) == 2)
            {
                bothStarted.SetResult();
            }

            await bothStarted.Task.WaitAsync(cancellationToken);
        };
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        var session = new TestSession();

        await Task.WhenAll(
            provider.InvokedAsync(Invoked(session, "same"), default).AsTask(),
            provider.InvokedAsync(Invoked(session, "same"), default).AsTask());

        Assert.Equal(2, state.InsertAttempts.Count);
        Assert.NotEqual(
            state.InsertAttempts[0]["stable_message_id"],
            state.InsertAttempts[1]["stable_message_id"]);
        Assert.False(session.StateBag.TryGetValue<Dictionary<string, object>>(
            provider.StateKeys.Single(),
            out _));
    }

    [Theory]
    [InlineData(99, false)]
    [InlineData(1, true)]
    public async Task FrameworkRejectsUnsupportedOrMalformedRetryState(
        int version,
        bool malformed)
    {
        MongoDBChatHistoryProvider provider = CreateProvider(new HistoryCollectionState());
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            malformed
                ? new { Version = version, Batches = new[] { "invalid" } }
                : (object)new { Version = version, Batches = new { } });
        session = new TestSession(
            AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        MongoDBConfigurationException exception =
            await Assert.ThrowsAsync<MongoDBConfigurationException>(
                async () => await provider.InvokedAsync(
                    Invoked(session, "retry me"),
                    default));

        Assert.Contains("migration", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, session.StateBag.Count);
    }

    [Fact]
    public async Task FrameworkRejectsAmbiguousVersionOneRetryState()
    {
        MongoDBChatHistoryProvider provider = CreateProvider(new HistoryCollectionState());
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            new
            {
                Version = 1,
                Batches = new Dictionary<string, object>(),
            });
        session = new TestSession(
            AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        MongoDBConfigurationException exception =
            await Assert.ThrowsAsync<MongoDBConfigurationException>(
                async () => await provider.InvokedAsync(
                    Invoked(session, "retry me"),
                    default));

        Assert.Contains("migration", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, session.StateBag.Count);
    }

    [Fact]
    public async Task CompatibleDuplicateKeyRaceConvergesAndRetiresFallbackId()
    {
        var state = new HistoryCollectionState();
        bool race = true;
        state.InsertHandler = (document, _) =>
        {
            if (race)
            {
                race = false;
                state.Documents.Add(document);
                return Task.FromException(DuplicateKeyException());
            }

            return Task.CompletedTask;
        };
        var provider = CreateProvider(state);

        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "same")]);
        string convergedId = state.InsertAttempts[0]["stable_message_id"].AsString;
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "same")]);

        Assert.NotEqual(convergedId, state.InsertAttempts[1]["stable_message_id"].AsString);
        Assert.Equal(2, MessageDocuments(state).Count);
    }

    [Fact]
    public async Task IncompatibleDuplicateKeyRaceFailsAndRetiresFallbackId()
    {
        var state = new HistoryCollectionState();
        state.InsertHandler = (document, _) =>
        {
            BsonDocument incompatible = document.DeepClone().AsBsonDocument;
            incompatible["message"] = new BsonBinaryData(
                System.Text.Encoding.UTF8.GetBytes("""{"role":"assistant"}"""),
                BsonBinarySubType.Binary);
            state.Documents.Add(incompatible);
            return Task.FromException(DuplicateKeyException());
        };
        var provider = CreateProvider(state);

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(
                "session",
                [new ChatMessage(ChatRole.User, "same")]));
        string incompatibleId = state.InsertAttempts[0]["stable_message_id"].AsString;

        state.InsertHandler = null;
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "same")]);

        Assert.NotEqual(incompatibleId, state.InsertAttempts[1]["stable_message_id"].AsString);
    }

    [Fact]
    public async Task UnauthorizedSessionIsRejectedBeforeMongoDbAccess()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);

        await Assert.ThrowsAsync<MongoDBConfigurationException>(
            () => provider.GetMessagesAsync("other"));
        await Assert.ThrowsAsync<MongoDBConfigurationException>(
            () => provider.SaveMessagesAsync("other", [new ChatMessage(ChatRole.User, "no")]));
        await Assert.ThrowsAsync<MongoDBConfigurationException>(
            () => provider.ClearMessagesAsync("other"));

        Assert.Equal(0, state.OperationCount);
    }

    [Fact]
    public async Task ClearDeletesOnlyAuthorizedMessagesAndSequence()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "delete") { MessageId = "delete-me" }]);
        state.Documents.Add(
            new BsonDocument
            {
                { "_id", "other" },
                { "_kind", "message" },
                { "application_id", "other-app" },
                { "agent_id", "agent" },
                { "session_id", "session" },
            });

        long count = await provider.ClearMessagesAsync("session");

        Assert.Equal(1, count);
        Assert.Single(state.Documents);
        Assert.Equal("other", state.Documents[0]["_id"]);
    }

    [Theory]
    [InlineData("schema_version")]
    [InlineData("framework_version")]
    public async Task UnknownVersionsFailWithMigrationGuidance(string versionField)
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "hello") { MessageId = "m-1" }]);
        MessageDocuments(state)[0][versionField] = 99;

        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync("session"));

        Assert.Contains("migration", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RegularIndexesAreProvisionedOnlyExplicitly()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(
            state,
            ValidOptions() with { Retention = TimeSpan.FromDays(30) });
        Assert.Empty(state.CreatedIndexes);

        IReadOnlyList<string> names = await provider.EnsureIndexesAsync();

        Assert.Equal(
            [
                "history_scoped_message_unique",
                "history_scoped_sequence",
                "history_expiration_ttl",
            ],
            names);
        Assert.True(state.CreatedIndexes[0].Options.Unique);
        Assert.Equal(TimeSpan.Zero, state.CreatedIndexes[2].Options.ExpireAfter);
        await provider.ValidateIndexesAsync();
    }

    [Fact]
    public async Task IndexValidationRejectsUniqueAndPartialFilterMismatches()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);
        await provider.EnsureIndexesAsync();
        CreateIndexModel<BsonDocument> original = state.CreatedIndexes[0];
        state.CreatedIndexes[0] = new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("wrong"),
            original.Options);
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());

        state.CreatedIndexes[0] = original;
        state.CreatedIndexes[0].Options.Unique = false;
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());

        state.CreatedIndexes[0].Options.Unique = true;
        state.CreatedIndexes[1].Options.PartialFilterExpression =
            new BsonDocument("_kind", "wrong");
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());
    }

    [Fact]
    public async Task IndexValidationRejectsCompleteTtlDefinitionMismatches()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(
            state,
            ValidOptions() with { Retention = TimeSpan.FromDays(1) });
        await provider.EnsureIndexesAsync();
        state.CreatedIndexes[2].Options.Unique = true;
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());

        state.CreatedIndexes[2].Options.Unique = false;
        state.CreatedIndexes[2].Options.PartialFilterExpression =
            new BsonDocument("_kind", "wrong");
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());

        state.CreatedIndexes[2].Options.PartialFilterExpression =
            new BsonDocument
            {
                { "_kind", "message" },
                { "scope_discriminator", new BsonDocument("$type", "string") },
            };
        state.CreatedIndexes[2].Options.ExpireAfter = TimeSpan.FromSeconds(1);
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());
    }

    [Fact]
    public async Task VersionOneDocumentsAreRejectedWithBreakingMigrationGuidance()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "legacy") { MessageId = "legacy" }]);
        MessageDocuments(state).Single()["schema_version"] = 1;

        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync("session"));

        Assert.Contains("breaking", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("migration", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LosslessFixturesReadBackExactly()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        ChatMessage[] messages = LosslessMessageFixtures.Create();

        await provider.SaveMessagesAsync("session", messages);
        IReadOnlyList<ChatMessage> restored = await provider.GetMessagesAsync("session");

        LosslessMessageFixtures.AssertExact(messages, restored);
    }

    [Theory]
    [InlineData("ulong-max")]
    [InlineData("decimal-max")]
    [InlineData("decimal-trailing-zero")]
    [InlineData("decimal-28-digits")]
    [InlineData("decimal-tiny")]
    [InlineData("negative-zero")]
    [InlineData("double-epsilon")]
    [InlineData("double-1e300")]
    [InlineData("long-beyond-double")]
    [InlineData("long-min")]
    [InlineData("nested-decimals")]
    [InlineData("emoji-and-nul")]
    public async Task EachNumberAndTextShapeReadsBackExactlyOnItsOwn(string shape)
    {
        // One value per case, so a regression in one shape names itself instead of hiding in a combined failure.
        object? value = shape switch
        {
            "ulong-max" => ulong.MaxValue,
            "decimal-max" => decimal.MaxValue,
            "decimal-trailing-zero" => 1.50m,
            "decimal-28-digits" => 12345678901234567890.123456789m,
            "decimal-tiny" => 0.0000000000000000000000000001m,
            "negative-zero" => -0.0,
            "double-epsilon" => double.Epsilon,
            "double-1e300" => 1e300,
            "long-beyond-double" => 9007199254740993L,
            "long-min" => long.MinValue,
            "nested-decimals" => new Dictionary<string, object?> { ["l"] = new object?[] { 2.0m, 3.10m } },
            "emoji-and-nul" => "héllo 🌍 😀 \u0000 \t\n\"\\",
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
        var message = new ChatMessage(ChatRole.User, "x")
        {
            MessageId = "m",
            AdditionalProperties = new AdditionalPropertiesDictionary { ["v"] = value },
        };
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await provider.SaveMessagesAsync("session", [message]);

        LosslessMessageFixtures.AssertExact([message], await provider.GetMessagesAsync("session"));
    }

    [Fact]
    public async Task StoredPayloadIsTheExactSerializerBytes()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        ChatMessage[] messages = LosslessMessageFixtures.Create();

        await provider.SaveMessagesAsync("session", messages);

        Dictionary<string, BsonValue> stored = MessageDocuments(state)
            .ToDictionary(d => d["stable_message_id"].AsString, d => d["message"]);
        foreach (ChatMessage message in messages)
        {
            BsonBinaryData payload = Assert.IsType<BsonBinaryData>(stored[message.MessageId!]);
            Assert.Equal(BsonBinarySubType.Binary, payload.SubType);
            Assert.Equal(LosslessMessageFixtures.ExpectedBytes(message), payload.Bytes);
        }
    }

    [Fact]
    public async Task RetryWithSeparateEqualMessageInstancesConverges()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await provider.SaveMessagesAsync("session", LosslessMessageFixtures.Create());
        await provider.SaveMessagesAsync("session", LosslessMessageFixtures.Create());

        Assert.Equal(LosslessMessageFixtures.Create().Length, MessageDocuments(state).Count);
    }

    [Fact]
    public async Task VersionTwoDocumentsAreRejectedWithBreakingMigrationGuidance()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "legacy") { MessageId = "legacy" }]);
        BsonDocument stored = MessageDocuments(state).Single();
        stored["schema_version"] = 2;
        stored["message"] = BsonDocument.Parse("""{"role":"user","contents":[{"$type":"text","text":"legacy"}]}""");

        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync("session"));

        Assert.Contains("Versions 1 and 2", exception.Message, StringComparison.Ordinal);
        Assert.Contains("migration", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NonBinaryPayloadInAVersionThreeDocumentIsRejected()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "text") { MessageId = "m-1" }]);
        MessageDocuments(state).Single()["message"] = BsonDocument.Parse("""{"role":"user"}""");

        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync("session"));

        Assert.Contains("invalid", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConcurrentBatchesReceiveUniqueMonotonicSequences()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);

        await Task.WhenAll(
            provider.SaveMessagesAsync(
                "session",
                [
                    new ChatMessage(ChatRole.User, "a") { MessageId = "a" },
                    new ChatMessage(ChatRole.Assistant, "b") { MessageId = "b" },
                ]),
            provider.SaveMessagesAsync(
                "session",
                [
                    new ChatMessage(ChatRole.User, "c") { MessageId = "c" },
                    new ChatMessage(ChatRole.Assistant, "d") { MessageId = "d" },
                ]));

        Assert.Equal([1L, 2L, 3L, 4L], MessageDocuments(state).Select(d => d["sequence"]).Select(v => v.AsInt64).Order());
    }

    [Fact]
    public async Task BaseProviderOwnsFilteringMergingAndSourceAttribution()
    {
        var state = new HistoryCollectionState();
        var provider = CreateProvider(state);
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "old") { MessageId = "old" }]);
        var session = new TestSession();
        var input = new ChatMessage(ChatRole.User, "new") { MessageId = "new" };

        ChatMessage[] request = (await provider.InvokingAsync(
            new ChatHistoryProvider.InvokingContext(new StubAgent(), session, [input]),
            default)).ToArray();

        Assert.Equal(["old", "new"], request.Select(message => message.MessageId));
        Assert.Equal(
            AgentRequestMessageSourceType.ChatHistory,
            request[0].GetAgentRequestMessageSourceType());

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                session,
                request,
                [new ChatMessage(ChatRole.Assistant, "answer") { MessageId = "answer" }]),
            default);

        Assert.Equal(["old", "new", "answer"], MessageDocuments(state).Select(d => d["message_id"].AsString));
    }

    [Fact]
    public async Task CancellationAndStableOperationalErrorsPropagate()
    {
        var state = new HistoryCollectionState
        {
            Failure = new MongoConnectionException(
                new ConnectionId(
                    new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
                "offline"),
        };
        var provider = CreateProvider(state);

        MongoDBRetrievalException retrieval = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => provider.GetMessagesAsync("session"));
        Assert.IsType<MongoConnectionException>(retrieval.InnerException);

        MongoDBPersistenceException persistence =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(
                () => provider.SaveMessagesAsync(
                    "session",
                    [new ChatMessage(ChatRole.User, "message")]));
        Assert.IsType<MongoConnectionException>(persistence.InnerException);

        state.Failure = new OperationCanceledException();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetMessagesAsync("session"));

        state.Failure = null;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetMessagesAsync("session", cancellation.Token));
    }

    [Fact]
    public async Task ConnectionStringClientIsOwnedAndInjectedCollectionIsNot()
    {
        var injected = CreateProvider(new HistoryCollectionState());
        var owned = new MongoDBChatHistoryProvider(
            "mongodb://localhost:27017",
            "history_test",
            "messages",
            ValidOptions());

        Assert.False(injected.OwnsClient);
        Assert.True(owned.OwnsClient);
        await injected.DisposeAsync();
        await owned.DisposeAsync();
        await owned.DisposeAsync();
    }

    [Fact]
    public async Task DefaultStoreFilterKeepsOnlyExternalRequestMessages()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                new TestSession(),
                [
                    new ChatMessage(ChatRole.User, "question"),
                    new ChatMessage(ChatRole.User, "injected context")
                        .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "rag"),
                    new ChatMessage(ChatRole.User, "replayed history")
                        .WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory, "history"),
                ],
                [new ChatMessage(ChatRole.Assistant, "answer")]),
            default);

        IReadOnlyList<ChatMessage> stored = await provider.GetMessagesAsync("session");
        Assert.Equal(["question", "answer"], stored.Select(message => message.Text));
    }

    [Fact]
    public async Task InjectedContextWithUnserializablePropertiesDoesNotFailTheStore()
    {
        // R-047: provider output can carry values System.Text.Json cannot write (a BsonDocument). The default
        // filter drops it before serialization, so the run does not fail.
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        var context = new ChatMessage(ChatRole.User, "injected context")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["raw"] = new BsonDocument("a", 1) },
        }.WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "rag");

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                new TestSession(),
                [new ChatMessage(ChatRole.User, "question"), context],
                [new ChatMessage(ChatRole.Assistant, "answer")]),
            default);

        Assert.Equal(2, MessageDocuments(state).Count);
    }

    [Fact]
    public async Task ExplicitStoreFilterReplacesTheDefault()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(
            state,
            ValidOptions() with { StoreInputRequestMessageFilter = static messages => messages });

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                new TestSession(),
                [
                    new ChatMessage(ChatRole.User, "question"),
                    new ChatMessage(ChatRole.User, "injected context")
                        .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "rag"),
                ],
                [new ChatMessage(ChatRole.Assistant, "answer")]),
            default);

        IReadOnlyList<ChatMessage> stored = await provider.GetMessagesAsync("session");
        Assert.Equal(["question", "injected context", "answer"], stored.Select(message => message.Text));
    }

    [Fact]
    public async Task UnserializableMessagesFailWithAMappingExceptionOnEveryStorePath()
    {
        // R-047: a value System.Text.Json cannot write must surface as the package's mapping exception, not as a raw
        // InvalidCastException, both for a direct save and when the default filter is opted out of.
        var unserializable = new ChatMessage(ChatRole.User, "question")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["raw"] = new BsonDocument("a", 1) },
        };
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.SaveMessagesAsync("session", [unserializable]));

        MongoDBChatHistoryProvider optedOut = CreateProvider(
            state,
            ValidOptions() with { StoreInputRequestMessageFilter = static messages => messages });
        await Assert.ThrowsAsync<MongoDBMappingException>(
            async () => await optedOut.InvokedAsync(
                new ChatHistoryProvider.InvokedContext(new StubAgent(), new TestSession(), [unserializable], []),
                default));
        Assert.Empty(MessageDocuments(state));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task NonFiniteNumbersFailWithAMappingException(double value)
    {
        // System.Text.Json refuses NaN and infinity with an ArgumentException, which must not escape raw.
        var message = new ChatMessage(ChatRole.User, "question")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["p"] = value },
        };
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.SaveMessagesAsync("session", [message]));

        Assert.Empty(MessageDocuments(state));
        Assert.Equal(0, state.OperationCount);
    }

    [Theory]
    [InlineData("""{"role":"user","contents":[{"$type":"data","uri":"data:bad"}]}""")]
    [InlineData("""{"role":"user","contents":[{"$type":"functionCall"}]}""")]
    [InlineData("""{"role":"","contents":[]}""")]
    public async Task CorruptStoredPayloadFailsWithAMappingException(string json)
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "text") { MessageId = "m-1" }]);
        MessageDocuments(state).Single()["message"] = new BsonBinaryData(
            System.Text.Encoding.UTF8.GetBytes(json),
            BsonBinarySubType.Binary);

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync("session"));
    }

    [Fact]
    public async Task SaveMessagesAsyncStoresInjectedMessagesVerbatim()
    {
        // The default filter applies to the framework's store path only. A direct save is the caller's explicit,
        // exact batch.
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await provider.SaveMessagesAsync(
            "session",
            [
                new ChatMessage(ChatRole.User, "injected context")
                    .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "rag"),
            ]);

        IReadOnlyList<ChatMessage> stored = await provider.GetMessagesAsync("session");
        Assert.Equal(["injected context"], stored.Select(message => message.Text));
    }

    [Fact]
    public async Task BatchOfOnlyInjectedMessagesStoresNothingAndLeavesSessionStateUntouched()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        var session = new TestSession();

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                session,
                [
                    new ChatMessage(ChatRole.User, "injected context")
                        .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "rag"),
                ],
                []),
            default);

        Assert.Empty(MessageDocuments(state));
        Assert.Empty(state.InsertAttempts);
        Assert.Equal(0, session.StateBag.Count);
    }

    [Fact]
    public async Task OnlyTheExternalSourceTypeIsStoredByDefault()
    {
        // Any other source type is excluded, including custom ones that third-party context providers stamp.
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                new TestSession(),
                [
                    new ChatMessage(ChatRole.User, "question"),
                    new ChatMessage(ChatRole.User, "custom")
                        .WithAgentRequestMessageSource(new AgentRequestMessageSourceType("MyCustomMemory"), "mine"),
                ],
                []),
            default);

        IReadOnlyList<ChatMessage> stored = await provider.GetMessagesAsync("session");
        Assert.Equal(["question"], stored.Select(message => message.Text));
    }

    private static MongoDBChatHistoryProvider CreateProvider(
        HistoryCollectionState state,
        MongoDBChatHistoryProviderOptions? options = null) =>
        new(HistoryCollectionProxy.Create(state), options ?? ValidOptions());

    private static MongoDBChatHistoryProviderOptions ValidOptions() =>
        new()
        {
            ApplicationId = "app",
            AgentId = "agent",
            SessionId = "session",
        };

    private static ChatHistoryProvider.InvokedContext Invoked(
        AgentSession session,
        string text) =>
        new(
            new StubAgent(),
            session,
            [new ChatMessage(ChatRole.User, text)],
            []);

    private static MongoConnectionException OfflineException() =>
        new(
            new ConnectionId(
                new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "offline");

    private static MongoCommandException DuplicateKeyException()
    {
        var connectionId = new ConnectionId(
            new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017)));
        return new MongoCommandException(
            connectionId,
            "insert",
            new BsonDocument(),
            new BsonDocument
            {
                { "ok", 0 },
                { "code", 11000 },
                { "errmsg", "duplicate" },
            });
    }

    private static List<BsonDocument> MessageDocuments(HistoryCollectionState state) =>
        state.Documents.Where(document => document["_kind"] == "message").ToList();

    private sealed class TestSession : AgentSession
    {
        public TestSession()
        {
        }

        public TestSession(AgentSessionStateBag stateBag)
            : base(stateBag)
        {
        }
    }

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
