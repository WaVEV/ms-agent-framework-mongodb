using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Internal.IndexManagement;

/// <summary>
/// Shared mechanics for ensuring a collection exists before index provisioning. Search index creation
/// (<c>$listSearchIndexes</c>/<c>createSearchIndexes</c>) fails on a collection that does not exist yet -- the
/// normal state of a brand-new database -- so every opt-in "create indexes automatically" path routes through
/// here first rather than each provider duplicating the same create-and-tolerate-race logic.
/// </summary>
internal static class MongoDBCollectionProvisioner
{
    /// <summary>
    /// Creates the collection backing <paramref name="collection"/> when it does not exist yet, treating a
    /// concurrent creator having already created it (server error code 48/"NamespaceExists") as a successful
    /// no-op -- the desired end state was already achieved. Listing existing collections first would add a
    /// round trip on every call and could not close the create race anyway, so this creates unconditionally and
    /// relies on the server's idempotency signal.
    /// </summary>
    public static async Task EnsureCollectionExistsAsync(
        IMongoCollection<BsonDocument> collection,
        Func<MongoException, Exception> mapException,
        CancellationToken cancellationToken)
    {
        try
        {
            await collection.Database
                .CreateCollectionAsync(collection.CollectionNamespace.CollectionName, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MongoException exception) when (IsNamespaceExists(exception))
        {
            // Already present (the common case after first use, or a concurrent provisioner); no-op.
        }
        catch (MongoException exception)
        {
            throw mapException(exception);
        }
    }

    /// <summary>
    /// Detects a server failure indicating the collection (namespace) does not exist -- for example
    /// <c>$listSearchIndexes</c> against a never-created collection. Kept distinct from the deterministic
    /// missing-index detection the providers perform via <c>FindAsync</c>: an empty result set followed by a
    /// confirmed-absent index is the reliable signal, rather than sniffing vendor-specific error text.
    /// </summary>
    public static bool IsNamespaceMissing(Exception exception) =>
        exception is MongoCommandException command &&
        (command.Code == 26 || // NamespaceNotFound
         (command.ErrorMessage is { } message &&
          message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Detects a server failure indicating the collection already exists (server error code
    /// 48/"NamespaceExists", or an equivalent error message), used to make collection creation idempotent under
    /// concurrent provisioners.
    /// </summary>
    private static bool IsNamespaceExists(Exception exception) =>
        exception is MongoCommandException command &&
        (command.Code == 48 ||
         string.Equals(command.CodeName, "NamespaceExists", StringComparison.OrdinalIgnoreCase) ||
         (command.ErrorMessage is { } message &&
          message.Contains("already exists", StringComparison.OrdinalIgnoreCase)));
}
