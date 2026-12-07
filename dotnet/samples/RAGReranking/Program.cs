using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;

// Native reranking ($rerank) demo: runs the same knowledge base and the same query twice -- once with plain
// HybridRrf retrieval and once with EnableReranking -- and prints both orderings side by side so the answer
// quality difference is visible. Reranking puts the most relevant chunk first, which is the chunk the model
// reads first and weights most.
//
// Requirements (https://www.mongodb.com/docs/vector-search/query/aggregation-stages/rerank):
//   * MongoDB Atlas on MongoDB 9.0+ (native reranking is unavailable on self-managed/Atlas Local deployments).
//   * "Native Reranking" enabled in Atlas Project Settings.
//   * A dedicated (M10+) cluster for the rerank-3 model family; rerank-2.5 works on lower tiers.
//
// The sample seeds its own small knowledge base and provisions its own Vector Search and Search indexes, so it
// only needs MONGODB_URI and MONGODB_DATABASE. Set MONGODB_RERANK_MODEL to compare models.
string uri = Environment.GetEnvironmentVariable("MONGODB_URI")
    ?? throw new InvalidOperationException("Set MONGODB_URI.");
string databaseName = Environment.GetEnvironmentVariable("MONGODB_DATABASE")
    ?? throw new InvalidOperationException("Set MONGODB_DATABASE.");
string collectionName = Environment.GetEnvironmentVariable("MONGODB_RAG_COLLECTION")
    ?? "agent_framework_rerank_chunks";
string rerankModel = Environment.GetEnvironmentVariable("MONGODB_RERANK_MODEL")
    ?? MongoDBRAGProviderOptions.DefaultRerankModel;
const string Query = "How do I return a widget under warranty?";

using var client = new MongoClient(uri);
IMongoCollection<BsonDocument> collection = client
    .GetDatabase(databaseName)
    .GetCollection<BsonDocument>(collectionName);
IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator = new SampleEmbeddingGenerator();

Console.WriteLine($"Collection: {databaseName}.{collectionName}");
Console.WriteLine($"Query:      {Query}");
Console.WriteLine($"Reranker:   {rerankModel}");
Console.WriteLine();

await SeedKnowledgeAsync(collection);

var vectorDefinition = new MongoDBVectorSearchIndexDefinition(
    "agent_framework_rerank_vector", "embedding", vectorDimensions: 3, similarity: "cosine");
var searchDefinition = new MongoDBSearchIndexDefinition("agent_framework_rerank_search", ["text"]);
await using (var indexManager = new MongoDBRAGIndexManager(collection, vectorDefinition, searchDefinition))
{
    await indexManager.EnsureHybridAsync(waitUntilReady: true);
}

var baseOptions = new MongoDBRAGProviderOptions
{
    SearchMode = MongoDBSearchMode.HybridRrf,
    VectorIndexName = vectorDefinition.IndexName,
    SearchIndexName = searchDefinition.IndexName,
    SearchTextFieldNames = ["text"],
    TopK = 3,
};

IReadOnlyList<MongoDBRAGResult> baseline = await SearchWithPollingAsync(baseOptions);
Console.WriteLine("WITHOUT reranking (retrieval score order):");
Print(baseline);
Console.WriteLine();

var rerankOptions = new MongoDBRAGProviderOptions
{
    SearchMode = MongoDBSearchMode.HybridRrf,
    VectorIndexName = vectorDefinition.IndexName,
    SearchIndexName = searchDefinition.IndexName,
    SearchTextFieldNames = ["text"],
    TopK = 3,
    EnableReranking = true,
    RerankModel = rerankModel,
    // Over-fetch 6 candidates so the reranker re-sorts a real pool before the pipeline narrows to TopK.
    RerankCandidateCount = 6,
};

// Proactive capability check: a clear error (not a generic retrieval failure) when the deployment is older than
// MongoDB 9.0, self-managed/Atlas Local, or has Native Reranking disabled in Atlas Project Settings.
await using var rerankProvider = new MongoDBRAGProvider(
    client, databaseName, collectionName, embeddingGenerator, vectorDimensions: 3, rerankOptions);
await rerankProvider.ValidateRerankCapabilityAsync(refresh: true);

IReadOnlyList<MongoDBRAGResult> reranked = await SearchWithPollingAsync(rerankOptions);
Console.WriteLine("WITH native reranking (rerank score order):");
Print(reranked);
Console.WriteLine();

// The quality comparison: which chunk lands first. The warranty-return policy is the chunk that actually answers
// the query; the others merely mention widgets or returns in passing.
string baselineTop = baseline.Count > 0 ? baseline[0].Id : "(no results)";
string rerankedTop = reranked.Count > 0 ? reranked[0].Id : "(no results)";
Console.WriteLine(rerankedTop == "rerank-chunk-1"
    ? $"Top chunk improved: '{baselineTop}' without reranking vs. '{rerankedTop}' with reranking -- the " +
      "warranty-return policy is the chunk that answers the query, so the model now sees it first."
    : $"Top chunk: '{baselineTop}' without reranking vs. '{rerankedTop}' with reranking. " +
      "Inspect the orderings above; reranking is a relevance re-ordering, not a content change.");

void Print(IReadOnlyList<MongoDBRAGResult> results)
{
    foreach (MongoDBRAGResult result in results)
    {
        string details = result.RerankScore is { } rerankScore &&
            result.ScoreDetails is { } scoreDetails
                ? $"rerank {rerankScore:F3} (retrieval {scoreDetails["retrievalScore"].ToDouble():F3}, model {scoreDetails["rerankModel"].AsString})"
                : $"score {result.Score:F3}";
        Console.WriteLine($"  [{details}] {result.Text}");
    }
}

// Atlas Search indexes newly seeded documents asynchronously, so an immediate query can race the index and miss
// chunks even though seeding already completed. Poll boundedly until the full knowledge base is searchable so
// the side-by-side comparison is deterministic; production SearchAsync never polls.
async Task<IReadOnlyList<MongoDBRAGResult>> SearchWithPollingAsync(MongoDBRAGProviderOptions options)
{
    await using var provider = new MongoDBRAGProvider(
        client, databaseName, collectionName, embeddingGenerator, vectorDimensions: 3, options);
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    while (true)
    {
        IReadOnlyList<MongoDBRAGResult> results = await provider.SearchAsync(Query, cts.Token);
        if (results.Count >= 3 || cts.IsCancellationRequested)
        {
            return results;
        }

        await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);
    }
}

// The knowledge base: one chunk that answers the query directly, and three distractors that retrieval scores
// rank competitively -- one shares "widget"/"return" vocabulary without answering the question, which is exactly
// the ordering mistake a reranker fixes.
static async Task SeedKnowledgeAsync(IMongoCollection<BsonDocument> collection)
{
    var documents = new[]
    {
        Doc("rerank-chunk-1",
            "Warranty returns: contact support within 30 days of delivery with your order number; we ship a " +
            "prepaid return label and refund the widget price on receipt.",
            [1.0, 0.2, 0.0]),
        Doc("rerank-chunk-2",
            "Widgets ship in blue by default; gadgets ship in red. Orders over $50 ship free.",
            [0.95, 0.05, 0.3]),
        Doc("rerank-chunk-3",
            "A widget's warranty covers manufacturing defects for one year; accidental damage is excluded.",
            [0.9, 0.4, 0.1]),
        Doc("rerank-chunk-4",
            "To return a gadget purchased in a bundle, every bundle item must be returned together.",
            [0.2, 1.0, 0.0]),
    };
    foreach (BsonDocument document in documents)
    {
        await collection.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", document["_id"]),
            document,
            new ReplaceOptions { IsUpsert = true });
    }

    static BsonDocument Doc(string id, string text, double[] embedding) =>
        new()
        {
            { "_id", id },
            { "text", text },
            { "embedding", new BsonArray(embedding) },
            { "source", new BsonDocument { { "name", "Support KB" }, { "url", "https://example.test/kb" } } },
        };
}

// A deterministic stand-in embedder (3 dimensions, like RAGQuickstart's) so the sample runs without an
// embedding service: retrieval ranks the distractors competitively, and the reranker -- a real Voyage AI
// cross-encoder running natively in Atlas -- supplies the semantic ordering the demo is about.
sealed class SampleEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
            values.Select(static value => new Embedding<float>(
                value.Contains("return", StringComparison.OrdinalIgnoreCase)
                    ? new float[] { 1, 0.2f, 0 }
                    : new float[] { 0.2f, 1, 0 }))));
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
