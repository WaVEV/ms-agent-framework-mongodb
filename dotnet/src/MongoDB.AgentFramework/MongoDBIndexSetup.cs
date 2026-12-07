using MongoDB.Driver;

namespace MongoDB.AgentFramework;

/// <summary>
/// Optional one-call startup helpers that validate or provision every configured provider's indexes at once, so
/// an application can go from an empty database to a working agent without calling a separate setup method per
/// provider. Both methods are additive conveniences over each provider's own
/// <c>EnsureIndexesAsync</c>/<c>ValidateIndexesAsync</c>/<c>EnsureVectorSearchIndexAsync</c>/<c>Ensure*IndexAsync</c>
/// seams; pass only the providers the application actually uses (every parameter is optional).
/// </summary>
public static class MongoDBIndexSetup
{
    /// <summary>
    /// Provisions every configured provider's indexes in sequence, creating collections when they do not exist
    /// yet. Intended for development/first-run setup; least-privilege production deployments should instead grant
    /// a separate provisioner role and call each provider's explicit Ensure method (see
    /// docs/spec/features/index-management.md). Returns the names of the ensured indexes in provider order.
    /// </summary>
    /// <param name="history">An optional chat-history provider whose regular/TTL indexes are ensured.</param>
    /// <param name="sessions">An optional session store whose regular/TTL indexes are ensured.</param>
    /// <param name="checkpoints">An optional checkpoint store whose regular/TTL indexes are ensured.</param>
    /// <param name="memory">
    /// An optional Memory provider whose Vector Search index is ensured (<paramref name="waitForSearchIndexes"/>
    /// applies to it).
    /// </param>
    /// <param name="rag">
    /// An optional RAG index manager whose configured Vector Search and/or Search indexes are ensured
    /// (<paramref name="waitForSearchIndexes"/> applies to them).
    /// </param>
    /// <param name="waitForSearchIndexes">
    /// When <see langword="true"/>, Search/Vector Search indexes (Memory and RAG) are additionally polled until
    /// queryable before returning; regular indexes (History/Session/Checkpoint) are ready when created.
    /// </param>
    /// <param name="cancellationToken">A token used to cancel provisioning.</param>
    public static async Task<IReadOnlyList<string>> EnsureAllAsync(
        MongoDBChatHistoryProvider? history = null,
        MongoDBAgentSessionStore? sessions = null,
        MongoDBCheckpointStore? checkpoints = null,
        MongoDBMemoryProvider? memory = null,
        MongoDBRAGIndexManager? rag = null,
        bool waitForSearchIndexes = false,
        CancellationToken cancellationToken = default)
    {
        var ensured = new List<string>();
        if (history is not null)
        {
            ensured.AddRange(await history.EnsureIndexesAsync(cancellationToken).ConfigureAwait(false));
        }

        if (sessions is not null)
        {
            ensured.AddRange(await sessions.EnsureIndexesAsync(cancellationToken).ConfigureAwait(false));
        }

        if (checkpoints is not null)
        {
            ensured.AddRange(await checkpoints.EnsureIndexesAsync(cancellationToken).ConfigureAwait(false));
        }

        if (memory is not null)
        {
            ensured.Add(await memory.EnsureVectorSearchIndexAsync(waitForSearchIndexes, cancellationToken: cancellationToken)
                .ConfigureAwait(false));
        }

        if (rag is not null)
        {
            if (rag.VectorDefinition is not null && rag.SearchDefinition is not null)
            {
                await rag.EnsureHybridAsync(waitForSearchIndexes, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                ensured.Add(rag.VectorDefinition.IndexName);
                ensured.Add(rag.SearchDefinition.IndexName);
            }
            else if (rag.VectorDefinition is not null)
            {
                ensured.Add((await rag.EnsureVectorSearchIndexAsync(waitForSearchIndexes, cancellationToken: cancellationToken)
                    .ConfigureAwait(false)).Name);
            }
            else if (rag.SearchDefinition is not null)
            {
                ensured.Add((await rag.EnsureSearchIndexAsync(waitForSearchIndexes, cancellationToken: cancellationToken)
                    .ConfigureAwait(false)).Name);
            }
        }

        return ensured;
    }

    /// <summary>
    /// Validates every configured provider's indexes at once without mutating MongoDB, throwing on the first
    /// missing or mismatched index. Intended as an optional startup/health-check gate.
    /// </summary>
    /// <param name="history">An optional chat-history provider whose indexes are validated.</param>
    /// <param name="sessions">An optional session store whose indexes are validated.</param>
    /// <param name="checkpoints">An optional checkpoint store whose indexes are validated.</param>
    /// <param name="memory">An optional Memory provider whose Vector Search index is validated.</param>
    /// <param name="rag">
    /// An optional RAG index manager whose configured indexes are validated. When both definitions are present,
    /// both are validated (the combination <see cref="MongoDBSearchMode.HybridRrf"/> requires).
    /// </param>
    /// <param name="requireReady">When <see langword="true"/> (the default), also requires queryable status.</param>
    /// <param name="cancellationToken">A token used to cancel validation.</param>
    public static async Task ValidateAllAsync(
        MongoDBChatHistoryProvider? history = null,
        MongoDBAgentSessionStore? sessions = null,
        MongoDBCheckpointStore? checkpoints = null,
        MongoDBMemoryProvider? memory = null,
        MongoDBRAGIndexManager? rag = null,
        bool requireReady = true,
        CancellationToken cancellationToken = default)
    {
        if (history is not null)
        {
            await history.ValidateIndexesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (sessions is not null)
        {
            await sessions.ValidateIndexesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (checkpoints is not null)
        {
            await checkpoints.ValidateIndexesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (memory is not null)
        {
            await memory.ValidateVectorSearchIndexAsync(requireReady, cancellationToken).ConfigureAwait(false);
        }

        if (rag is not null)
        {
            if (rag.VectorDefinition is not null && rag.SearchDefinition is not null)
            {
                await rag.ValidateHybridAsync(requireReady, cancellationToken).ConfigureAwait(false);
            }
            else if (rag.VectorDefinition is not null)
            {
                await rag.ValidateVectorSearchIndexAsync(requireReady, cancellationToken).ConfigureAwait(false);
            }
            else if (rag.SearchDefinition is not null)
            {
                await rag.ValidateSearchIndexAsync(requireReady, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
