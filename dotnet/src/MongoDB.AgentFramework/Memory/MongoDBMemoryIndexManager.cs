using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Search;

namespace MongoDB.AgentFramework;

/// <summary>
/// An explicit, feature-specific facade over Memory's Vector Search index (docs/spec/features/index-management.md's
/// index-management interface, kept in the runtime package per ADR 0016), independently constructible from a
/// collection and a <see cref="MongoDBVectorSearchIndexDefinition"/> without requiring a full
/// <see cref="MongoDBMemoryProvider"/> or an embedding generator -- demonstrating the "provisioner" role a
/// least-privilege deployment keeps separate from the "runtime" role <see cref="MongoDBMemoryProvider"/> plays (ADR
/// 0006). Every retrieval method (<see cref="GetIndexAsync"/>, <see cref="ListIndexesAsync"/>,
/// <see cref="ValidateIndexAsync"/>) never mutates MongoDB; only <see cref="EnsureIndexAsync"/>,
/// <see cref="UpdateIndexAsync"/>, and <see cref="DropIndexAsync"/> do, and only when explicitly called.
/// </summary>
public sealed class MongoDBMemoryIndexManager : IAsyncDisposable
{
    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly OwnedResource<IMongoClient>? _client;
    private readonly ILogger<MongoDBMemoryIndexManager> _logger;

    /// <summary>Creates a manager over an injected database, which remains caller-owned.</summary>
    /// <remarks>
    /// This overload's exact parameter signature (no <see cref="ILogger{TCategoryName}"/> parameter) is a binary
    /// compatibility surface: it must never gain a new parameter, including an optional one, because a caller
    /// already compiled against it resolves default argument values at its own compile time, not this callee's.
    /// Use the sibling overload accepting an explicit <see cref="ILogger{TCategoryName}"/> for structured
    /// operation telemetry. See docs/development/observability-security/dotnet-telemetry.md.
    /// </remarks>
    public MongoDBMemoryIndexManager(
        IMongoDatabase database,
        string collectionName,
        MongoDBVectorSearchIndexDefinition definition)
        : this(database, collectionName, definition, logger: null)
    {
    }

    /// <summary>
    /// Creates a manager over an injected database, which remains caller-owned, with an explicit logger for
    /// structured operation telemetry.
    /// </summary>
    public MongoDBMemoryIndexManager(
        IMongoDatabase database,
        string collectionName,
        MongoDBVectorSearchIndexDefinition definition,
        ILogger<MongoDBMemoryIndexManager>? logger)
        : this(
            (database ?? throw new ArgumentNullException(nameof(database)))
                .GetCollection<BsonDocument>(RequireText(collectionName, nameof(collectionName))),
            definition,
            logger)
    {
    }

    /// <summary>Creates a manager over an injected collection, which remains caller-owned.</summary>
    /// <remarks>See the database constructor's remarks on why this overload's signature must stay exact.</remarks>
    public MongoDBMemoryIndexManager(
        IMongoCollection<BsonDocument> collection,
        MongoDBVectorSearchIndexDefinition definition)
        : this(collection, definition, logger: null)
    {
    }

    /// <summary>
    /// Creates a manager over an injected collection, which remains caller-owned, with an explicit logger for
    /// structured operation telemetry.
    /// </summary>
    public MongoDBMemoryIndexManager(
        IMongoCollection<BsonDocument> collection,
        MongoDBVectorSearchIndexDefinition definition,
        ILogger<MongoDBMemoryIndexManager>? logger)
    {
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        Definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _logger = logger ?? NullLogger<MongoDBMemoryIndexManager>.Instance;
    }

    /// <summary>Creates a manager over an injected client, which remains caller-owned.</summary>
    /// <remarks>See the database constructor's remarks on why this overload's signature must stay exact.</remarks>
    public MongoDBMemoryIndexManager(
        IMongoClient client,
        string databaseName,
        string collectionName,
        MongoDBVectorSearchIndexDefinition definition)
        : this(client, databaseName, collectionName, definition, logger: null)
    {
    }

    /// <summary>
    /// Creates a manager over an injected client, which remains caller-owned, with an explicit logger for
    /// structured operation telemetry.
    /// </summary>
    public MongoDBMemoryIndexManager(
        IMongoClient client,
        string databaseName,
        string collectionName,
        MongoDBVectorSearchIndexDefinition definition,
        ILogger<MongoDBMemoryIndexManager>? logger)
        : this(
            (client ?? throw new ArgumentNullException(nameof(client)))
                .GetDatabase(RequireText(databaseName, nameof(databaseName))),
            collectionName,
            definition,
            logger)
    {
    }

    /// <summary>
    /// Creates a manager-owned client from a connection string, for standalone provisioning tooling (for example
    /// a deployment pipeline step) that runs under a distinct, more privileged identity than the runtime
    /// <see cref="MongoDBMemoryProvider"/> connects with (docs/spec/features/index-management.md's least-privilege
    /// table).
    /// </summary>
    /// <remarks>See the database constructor's remarks on why this overload's signature must stay exact.</remarks>
    public MongoDBMemoryIndexManager(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBVectorSearchIndexDefinition definition)
        : this(connectionString, databaseName, collectionName, definition, logger: null)
    {
    }

    /// <summary>
    /// Creates a manager-owned client from a connection string, with an explicit logger for structured operation
    /// telemetry. See the collection constructor's remarks on the least-privilege rationale.
    /// </summary>
    public MongoDBMemoryIndexManager(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBVectorSearchIndexDefinition definition,
        ILogger<MongoDBMemoryIndexManager>? logger)
        : this(connectionString, databaseName, collectionName, definition, clientFactory: null, logger: logger)
    {
    }

    /// <summary>
    /// Test-only seam mirroring <see cref="MongoClientFactory.FromConnectionString"/>'s existing
    /// <c>clientFactory</c> override. It exists solely so tests can substitute the underlying
    /// <see cref="IMongoClient"/> and prove that a construction failure occurring after the owned client is
    /// created (for example resolving the database/collection) still disposes it; it is internal because it is
    /// not part of the public surface.
    /// </summary>
    internal MongoDBMemoryIndexManager(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBVectorSearchIndexDefinition definition,
        Func<string, IMongoClient>? clientFactory,
        ILogger<MongoDBMemoryIndexManager>? logger = null)
        : this(Connect(connectionString, databaseName, collectionName, definition, clientFactory), logger)
    {
    }

    private MongoDBMemoryIndexManager(
        (OwnedResource<IMongoClient> Client, IMongoCollection<BsonDocument> Collection, MongoDBVectorSearchIndexDefinition Definition) connected,
        ILogger<MongoDBMemoryIndexManager>? logger)
        : this(connected.Collection, connected.Definition, logger)
    {
        _client = connected.Client;
    }

    /// <summary>Gets whether the manager owns its MongoDB client.</summary>
    public bool OwnsClient => _client?.OwnsValue is true;

    /// <summary>Gets the expected Vector Search index definition this manager validates/ensures against.</summary>
    public MongoDBVectorSearchIndexDefinition Definition { get; }

    /// <summary>Lists every Search/Vector Search index on the collection, never mutating MongoDB.</summary>
    public Task<IReadOnlyList<MongoDBIndexInfo>> ListIndexesAsync(
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.List,
            mode: null,
            () => ListIndexesCoreAsync(cancellationToken),
            static indexes => new MongoDBTelemetryResult(
                indexes.Count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                indexes.Count,
                CandidateBucket: null),
            cancellationToken);

    private async Task<IReadOnlyList<MongoDBIndexInfo>> ListIndexesCoreAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<BsonDocument> indexes = await MongoDBSearchIndexes.ListAllAsync(
            _collection.SearchIndexes,
            MapInspectionException,
            cancellationToken).ConfigureAwait(false);
        return [.. indexes.Select(ToIndexInfo)];
    }

    /// <summary>Inspects the configured index, returning <see langword="null"/> if it does not exist.</summary>
    public Task<MongoDBIndexInfo?> GetIndexAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.List,
            mode: null,
            () => GetIndexCoreAsync(cancellationToken),
            static index => new MongoDBTelemetryResult(
                index is not null ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                index is not null ? 1 : 0,
                CandidateBucket: null),
            cancellationToken);

    private async Task<MongoDBIndexInfo?> GetIndexCoreAsync(CancellationToken cancellationToken)
    {
        BsonDocument? index = await FindAsync(cancellationToken).ConfigureAwait(false);
        return index is null ? null : ToIndexInfo(index);
    }

    /// <summary>
    /// Validates the configured index against <see cref="Definition"/> without ever mutating MongoDB. Comparison
    /// is semantic and order-insensitive (docs/spec/features/index-management.md).
    /// </summary>
    /// <param name="requireReady">When <see langword="true"/> (the default), also requires <c>READY</c>/queryable status.</param>
    /// <param name="cancellationToken">A token used to cancel the check.</param>
    /// <exception cref="MongoDBIndexMissingException">The configured index does not exist.</exception>
    /// <exception cref="MongoDBIndexMismatchException">The index does not match <see cref="Definition"/>.</exception>
    /// <exception cref="MongoDBIndexNotReadyException"><paramref name="requireReady"/> is <see langword="true"/> and the index is not queryable.</exception>
    public Task<MongoDBIndexComparison> ValidateIndexAsync(
        bool requireReady = true,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            () => ValidateIndexCoreAsync(requireReady, cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task<MongoDBIndexComparison> ValidateIndexCoreAsync(
        bool requireReady, CancellationToken cancellationToken) =>
        (await ValidateSnapshotAsync(requireReady, cancellationToken).ConfigureAwait(false)).Comparison;

    /// <summary>
    /// Creates the configured index. Fails immediately if it already exists (docs/spec/features/index-management.md
    /// lists <c>create index</c> as distinct from <c>ensure expected definition</c>): unlike
    /// <see cref="EnsureIndexAsync"/>, a caller that explicitly asked to create-only is told when there was
    /// already something there instead of silently proceeding. After creation (including if a concurrent creator
    /// won a race to create the same index first), this re-inspects the index and validates it actually matches
    /// <see cref="Definition"/> before returning.
    /// </summary>
    /// <param name="cancellationToken">A token used to cancel creation.</param>
    /// <exception cref="MongoDBIndexAlreadyExistsException">The configured index already exists.</exception>
    /// <exception cref="MongoDBIndexMismatchException">The created index does not match <see cref="Definition"/>.</exception>
    /// <exception cref="MongoDBIndexFailedException">The created index reports a terminal build failure.</exception>
    /// <exception cref="MongoDBIndexPrivilegeException">The connected identity lacks index-creation privileges.</exception>
    public Task<MongoDBIndexInfo> CreateIndexAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            () => CreateIndexCoreAsync(cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task<MongoDBIndexInfo> CreateIndexCoreAsync(CancellationToken cancellationToken)
    {
        await MongoDBCollectionProvisioner.EnsureCollectionExistsAsync(
            _collection, MapCreateException, cancellationToken).ConfigureAwait(false);
        BsonDocument index = await MongoDBSearchIndexes.CreateOnlyAsync(
            _collection.SearchIndexes,
            Definition.IndexName,
            SearchIndexType.VectorSearch,
            VectorSearchIndexEquivalence.BuildDefinition(Definition),
            index => Validate(index, requireReady: false),
            MapAlreadyExistsException,
            MapCreateException,
            MapInspectionException,
            cancellationToken).ConfigureAwait(false);
        return ToIndexInfo(index);
    }

    /// <summary>
    /// Creates the configured index if missing, or updates it if an existing index does not match
    /// <see cref="Definition"/> (docs/spec/features/index-management.md's <c>ensure expected definition</c>
    /// operation: explicit create/update plus optional bounded polling), then optionally waits for it to become
    /// queryable. A concurrent caller's create racing this one to the same end state is a successful no-op. This
    /// never treats a terminal <c>Failed</c> build, or an index of the wrong type, as something to automatically
    /// repair -- neither is inspected against <see cref="Definition"/> to decide whether an update is needed, both
    /// are always left untouched, and both are always surfaced as an actionable, explicit-repair-required error
    /// (see <see cref="MongoDBIndexFailedException"/>/<see cref="MongoDBIndexMismatchException"/>) rather than a
    /// silent automatic update attempt. Regardless of <paramref name="waitUntilReady"/>, this always re-inspects
    /// and validates the index's final state after any create/update attempt (including a create that raced a
    /// concurrent caller to an "already exists" no-op, and including leaving a Failed/wrong-type index
    /// untouched), so a rival concurrent caller having created an incompatible definition is still caught rather
    /// than silently accepted. When <paramref name="waitUntilReady"/> is <see langword="true"/>, the internal wait
    /// runs uninstrumented so this whole ensure-then-wait sequence still records exactly one telemetry
    /// activity/log, not a duplicate nested one for the wait.
    /// </summary>
    /// <param name="waitUntilReady">When <see langword="true"/>, polls with bounded exponential backoff until queryable.</param>
    /// <param name="timeout">The bounded polling deadline. Defaults to 60 seconds.</param>
    /// <param name="pollInterval">The initial polling interval, doubling up to a 30-second cap. Defaults to 1 second.</param>
    /// <param name="cancellationToken">A token used to cancel creation, update, and polling.</param>
    /// <exception cref="MongoDBIndexMismatchException">The final index still does not match <see cref="Definition"/>.</exception>
    /// <exception cref="MongoDBIndexFailedException">The index reports a terminal build failure.</exception>
    /// <exception cref="MongoDBIndexPrivilegeException">The connected identity lacks index-creation/update privileges.</exception>
    /// <exception cref="MongoDBTimeoutException"><paramref name="waitUntilReady"/> is <see langword="true"/> and the deadline elapsed before the index became queryable.</exception>
    public Task<MongoDBIndexInfo> EnsureIndexAsync(
        bool waitUntilReady = false,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            () => EnsureIndexCoreAsync(waitUntilReady, timeout, pollInterval, cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task<MongoDBIndexInfo> EnsureIndexCoreAsync(
        bool waitUntilReady,
        TimeSpan? timeout,
        TimeSpan? pollInterval,
        CancellationToken cancellationToken)
    {
        await MongoDBCollectionProvisioner.EnsureCollectionExistsAsync(
            _collection, MapCreateException, cancellationToken).ConfigureAwait(false);
        BsonDocument index = await MongoDBSearchIndexes.EnsureAsync(
            _collection.SearchIndexes,
            Definition.IndexName,
            SearchIndexType.VectorSearch,
            VectorSearchIndexEquivalence.BuildDefinition(Definition),
            index => MongoDBSearchIndexes.CanReconcile(index, VectorSearchIndexEquivalence.CheckIndexType),
            index => VectorSearchIndexEquivalence.Compare(MongoDBSearchIndexes.GetDefinition(index), Definition).IsCompatible,
            index => Validate(index, requireReady: false),
            MapCreateException,
            MapUpdateException,
            MapInspectionException,
            cancellationToken).ConfigureAwait(false);

        return waitUntilReady
            ? await WaitUntilReadyCoreAsync(timeout, pollInterval, cancellationToken).ConfigureAwait(false)
            : ToIndexInfo(index);
    }

    /// <summary>
    /// Replaces the configured index's definition in place (the state machine's explicit <c>Ready -&gt; Building</c>
    /// transition). The index must already exist; this never creates one.
    /// </summary>
    /// <exception cref="MongoDBIndexMissingException">The configured index does not exist.</exception>
    /// <exception cref="MongoDBIndexPrivilegeException">The connected identity lacks index-update privileges.</exception>
    public Task UpdateIndexAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            () => UpdateIndexCoreAsync(cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task UpdateIndexCoreAsync(CancellationToken cancellationToken)
    {
        await RequireIndexAsync(cancellationToken).ConfigureAwait(false);
        await MongoDBSearchIndexes.UpdateAsync(
            _collection.SearchIndexes,
            Definition.IndexName,
            VectorSearchIndexEquivalence.BuildDefinition(Definition),
            MapUpdateException,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Polls with bounded exponential backoff (docs/spec/features/index-management.md's polling requirements)
    /// until the configured index reports <c>READY</c>/queryable, returning its final inspected snapshot.
    /// </summary>
    /// <param name="timeout">The bounded polling deadline. Defaults to 60 seconds.</param>
    /// <param name="pollInterval">The initial polling interval, doubling up to a 30-second cap. Defaults to 1 second.</param>
    /// <param name="cancellationToken">A token checked before every attempt and delay.</param>
    /// <exception cref="MongoDBTimeoutException">The deadline elapsed before the index became queryable.</exception>
    public Task<MongoDBIndexInfo> WaitUntilReadyAsync(
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            () => WaitUntilReadyCoreAsync(timeout, pollInterval, cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <summary>
    /// The uninstrumented polling core, called both by the public <see cref="WaitUntilReadyAsync"/> (which wraps
    /// it in its own telemetry) and internally by <see cref="EnsureIndexCoreAsync"/> when
    /// <c>waitUntilReady</c> is requested -- so <see cref="EnsureIndexAsync"/> calling into a wait never produces
    /// a second, nested telemetry activity/log for the same outer operation.
    /// </summary>
    private Task<MongoDBIndexInfo> WaitUntilReadyCoreAsync(
        TimeSpan? timeout,
        TimeSpan? pollInterval,
        CancellationToken cancellationToken) =>
        BoundedExponentialPolling.RunAsync(
            async token =>
            {
                // ValidateSnapshotAsync both validates and returns the exact BsonDocument it validated, so this
                // attempt makes exactly one inspection: there is no second, separate re-fetch here to build the
                // returned MongoDBIndexInfo from. A second, independent fetch would let a concurrent mutation
                // land between the two calls, so the info this method returns would silently no longer be the
                // snapshot that was actually proven ready/compatible -- an atomicity gap this single-fetch shape
                // closes entirely.
                (BsonDocument index, _) = await ValidateSnapshotAsync(requireReady: true, token).ConfigureAwait(false);
                return ToIndexInfo(index);
            },
            static exception => exception is MongoDBIndexNotReadyException or MongoDBIndexMissingException,
            exception => new MongoDBTimeoutException(
                $"Vector Search index '{Definition.IndexName}' was not ready before timeout.",
                exception),
            timeout ?? TimeSpan.FromSeconds(60),
            pollInterval ?? TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(30),
            cancellationToken);

    /// <summary>
    /// Drops the configured index. Already being absent (never created, or a concurrent drop) is a successful
    /// no-op.
    /// </summary>
    /// <exception cref="MongoDBIndexPrivilegeException">The connected identity lacks index-drop privileges.</exception>
    public Task DropIndexAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            () => MongoDBSearchIndexes.DropAsync(
                _collection.SearchIndexes,
                Definition.IndexName,
                MapDropException,
                cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<BsonDocument> RequireIndexAsync(CancellationToken cancellationToken)
    {
        BsonDocument? index = await FindAsync(cancellationToken).ConfigureAwait(false);
        return index ?? throw new MongoDBIndexMissingException(
            $"Vector Search index '{Definition.IndexName}' does not exist; create it explicitly.");
    }

    private Task<BsonDocument?> FindAsync(CancellationToken cancellationToken) =>
        MongoDBSearchIndexes.FindAsync(
            _collection.SearchIndexes,
            Definition.IndexName,
            MapInspectionException,
            cancellationToken);

    /// <summary>
    /// Fetches the configured index exactly once and validates it, returning both the exact inspected snapshot
    /// and the comparison -- so a caller that also needs the snapshot (for example
    /// <see cref="WaitUntilReadyAsync"/>) never performs a second, separate re-fetch just to build a return
    /// value, which would otherwise let a concurrent mutation land between the validation and that second fetch.
    /// </summary>
    private async Task<(BsonDocument Index, MongoDBIndexComparison Comparison)> ValidateSnapshotAsync(
        bool requireReady, CancellationToken cancellationToken)
    {
        BsonDocument index = await RequireIndexAsync(cancellationToken).ConfigureAwait(false);
        return (index, Validate(index, requireReady));
    }

    private MongoDBIndexComparison Validate(BsonDocument index, bool requireReady) =>
        VectorSearchIndexEquivalence.Validate(index, Definition, requireReady);

    private MongoDBIndexInfo ToIndexInfo(BsonDocument index) =>
        new(
            index.GetValue("name", Definition.IndexName).AsString,
            index.GetValue("type", "vectorSearch").AsString,
            MongoDBSearchIndexes.Classify(index),
            index.GetValue("queryable", false).ToBoolean(),
            index.GetValue("status", "").AsString,
            MongoDBSearchIndexes.GetDefinition(index));

    private Exception MapInspectionException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException(
                $"Not authorized to inspect Vector Search index '{Definition.IndexName}'.", exception)
            : new MongoDBRetrievalException("MongoDB Memory index inspection failed.", exception);

    private Exception MapCreateException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException(
                $"Not authorized to create Vector Search index '{Definition.IndexName}'.", exception)
            : new MongoDBPersistenceException("MongoDB Memory index creation failed.", exception);

    private Exception MapAlreadyExistsException(Exception? raceException) =>
        raceException is null
            ? new MongoDBIndexAlreadyExistsException(
                $"Vector Search index '{Definition.IndexName}' already exists; use UpdateIndexAsync or " +
                "EnsureIndexAsync instead.")
            : new MongoDBIndexAlreadyExistsException(
                $"Vector Search index '{Definition.IndexName}' already exists; use UpdateIndexAsync or " +
                "EnsureIndexAsync instead.",
                raceException);

    private Exception MapUpdateException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException(
                $"Not authorized to update Vector Search index '{Definition.IndexName}'.", exception)
            : new MongoDBPersistenceException("MongoDB Memory index update failed.", exception);

    private Exception MapDropException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException(
                $"Not authorized to drop Vector Search index '{Definition.IndexName}'.", exception)
            : new MongoDBPersistenceException("MongoDB Memory index drop failed.", exception);

    private static (OwnedResource<IMongoClient> Client, IMongoCollection<BsonDocument> Collection) ConnectClient(
        string connectionString,
        string databaseName,
        string collectionName,
        Func<string, IMongoClient>? clientFactory)
    {
        string validDatabaseName = RequireText(databaseName, nameof(databaseName));
        string validCollectionName = RequireText(collectionName, nameof(collectionName));
        OwnedResource<IMongoClient> client = MongoClientFactory.FromConnectionString(connectionString, clientFactory);
        try
        {
            IMongoCollection<BsonDocument> collection = client.Value
                .GetDatabase(validDatabaseName)
                .GetCollection<BsonDocument>(validCollectionName);
            return (client, collection);
        }
        catch
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>
    /// Validates every constructor argument that does not require a MongoDB client -- including
    /// <paramref name="definition"/> -- entirely before creating an owned client. If this validated first and a
    /// chained constructor validated <paramref name="definition"/> afterward instead, a null/invalid
    /// <paramref name="definition"/> would throw only after <see cref="MongoClientFactory.FromConnectionString"/>
    /// had already created a client, and since no <see cref="MongoDBMemoryIndexManager"/> instance would ever
    /// exist to dispose it, that client would leak. Resolving the database/collection can still throw after the
    /// client exists (a real network-dependent step); <see cref="ConnectClient"/> disposes the client itself in
    /// that case, since it runs before any instance exists either.
    /// </summary>
    private static (OwnedResource<IMongoClient> Client, IMongoCollection<BsonDocument> Collection, MongoDBVectorSearchIndexDefinition Definition) Connect(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBVectorSearchIndexDefinition definition,
        Func<string, IMongoClient>? clientFactory)
    {
        MongoDBVectorSearchIndexDefinition validDefinition =
            definition ?? throw new ArgumentNullException(nameof(definition));
        (OwnedResource<IMongoClient> client, IMongoCollection<BsonDocument> collection) =
            ConnectClient(connectionString, databaseName, collectionName, clientFactory);
        return (client, collection, validDefinition);
    }

    private static string RequireText(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new MongoDBConfigurationException($"{name} must not be empty.");
        }

        return value;
    }
}
