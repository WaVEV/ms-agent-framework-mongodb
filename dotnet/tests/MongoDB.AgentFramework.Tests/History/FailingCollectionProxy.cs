using MongoDB.Bson;
using MongoDB.Driver;
using System.Reflection;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Forwards every call to a real collection, but fails the Nth insert of a message document. Unlike
/// <c>HistoryCollectionProxy</c> the data goes through a real server, so BSON encoding and unique indexes are real.
/// </summary>
internal class FailingCollectionProxy : DispatchProxy
{
    private IMongoCollection<BsonDocument> _inner = null!;
    private int _failOnMessageInsert;
    private int _messageInserts;

    public static IMongoCollection<BsonDocument> Create(
        IMongoCollection<BsonDocument> inner,
        int failOnMessageInsert)
    {
        IMongoCollection<BsonDocument> proxy =
            DispatchProxy.Create<IMongoCollection<BsonDocument>, FailingCollectionProxy>();
        var self = (FailingCollectionProxy)(object)proxy;
        self._inner = inner;
        self._failOnMessageInsert = failOnMessageInsert;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == "InsertOneAsync" &&
            args![0] is BsonDocument document &&
            document.GetValue("_kind", "") == "message" &&
            Interlocked.Increment(ref _messageInserts) == _failOnMessageInsert)
        {
            return Task.FromException(new MongoClientException("injected network failure"));
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
            throw;
        }
    }
}
