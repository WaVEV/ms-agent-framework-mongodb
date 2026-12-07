using MongoDB.AgentFramework.Internal;
using MongoDB.Bson;

namespace MongoDB.AgentFramework;

/// <summary>
/// An immutable, normalized MongoDB RAG retrieval result that preserves the raw retrieved document for advanced
/// callers while giving the framework a stable, mode-independent shape to build attributed context or citations
/// from.
/// </summary>
public sealed record MongoDBRAGResult
{
    private readonly BsonDocument _rawDocument;
    private readonly BsonDocument? _scoreDetails;

    /// <summary>Initializes an immutable, normalized RAG result.</summary>
    /// <param name="id">The document identifier mapped from the configured ID field.</param>
    /// <param name="text">The retrieved chunk text mapped from the configured text field.</param>
    /// <param name="score">The MongoDB-native vector, search, or fused rank score.</param>
    /// <param name="sourceName">The optional attributed source title or name.</param>
    /// <param name="sourceUrl">The optional attributed source URL.</param>
    /// <param name="metadata">Optional, defensively deep-cloned metadata values.</param>
    /// <param name="rawDocument">
    /// The raw retrieved document. A defensive deep clone is stored so later mutation of the caller's document
    /// cannot change this instance after construction; <see cref="RawDocument"/> in turn returns a fresh deep-clone
    /// snapshot on every access so a caller mutating a previously returned document cannot change this instance or
    /// any subsequent read either.
    /// </param>
    /// <param name="scoreDetails">
    /// The optional, MongoDB-native <c>$rankFusion</c> <c>scoreDetails</c> diagnostic document (populated only for
    /// <see cref="MongoDBSearchMode.HybridRrf"/> when explicitly requested via
    /// <see cref="MongoDBRAGProviderOptions.IncludeScoreDetails"/>, or -- when
    /// <see cref="MongoDBRAGProviderOptions.EnableReranking"/> is set -- a document carrying the preserved
    /// retrieval score (<c>retrievalScore</c>), the rerank relevance score (<c>rerankScore</c>), and the rerank
    /// model (<c>rerankModel</c>), replacing <c>$rankFusion</c>'s raw <c>scoreDetails</c>, which is unavailable
    /// after <c>$rerank</c>). Its shape is not a MongoDB compatibility
    /// guarantee, so it is exposed purely as an optional diagnostic payload distinct from <see cref="Score"/>. A
    /// defensive deep clone is stored and a fresh deep-clone snapshot is returned on every <see cref="ScoreDetails"/>
    /// access, matching <see cref="RawDocument"/>'s immutability semantics.
    /// </param>
    /// <param name="rerankScore">
    /// The Voyage AI rerank relevance score from MongoDB's native <c>$rerank</c> stage, populated only when
    /// <see cref="MongoDBRAGProviderOptions.EnableReranking"/> is set; <see langword="null"/> otherwise. When
    /// present it equals <see cref="Score"/> (reranking makes the rerank score the result's ranking score) and is
    /// also recorded in <see cref="ScoreDetails"/>.
    /// </param>
    public MongoDBRAGResult(
        string id,
        string text,
        double score,
        string? sourceName = null,
        string? sourceUrl = null,
        IReadOnlyDictionary<string, BsonValue>? metadata = null,
        BsonDocument? rawDocument = null,
        BsonDocument? scoreDetails = null,
        double? rerankScore = null)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new MongoDBConfigurationException("id must not be empty.");
        }

        ArgumentNullException.ThrowIfNull(text);

        Id = id;
        Text = text;
        Score = score;
        SourceName = sourceName;
        SourceUrl = sourceUrl;
        Metadata = metadata is null ? ImmutableBsonMetadata.Empty : ImmutableBsonMetadata.CopyFrom(metadata);
        _rawDocument = rawDocument is null ? new BsonDocument() : (BsonDocument)rawDocument.DeepClone();
        _scoreDetails = scoreDetails is null ? null : (BsonDocument)scoreDetails.DeepClone();
        RerankScore = rerankScore;
    }

    /// <summary>Gets the document identifier.</summary>
    public string Id { get; }

    /// <summary>Gets the retrieved chunk text.</summary>
    public string Text { get; }

    /// <summary>Gets the MongoDB-native score; comparable only within the same mode and query.</summary>
    public double Score { get; }

    /// <summary>
    /// Gets the Voyage AI rerank relevance score from MongoDB's native <c>$rerank</c> stage, or
    /// <see langword="null"/> when reranking is not enabled. Comparable only within the same rerank model and
    /// query; it is not on the same scale as any retrieval score.
    /// </summary>
    public double? RerankScore { get; }

    /// <summary>Gets the optional attributed source title or name.</summary>
    public string? SourceName { get; }

    /// <summary>Gets the optional attributed source URL.</summary>
    public string? SourceUrl { get; }

    /// <summary>
    /// Gets optional normalized metadata values. Every read returns deep-cloned <see cref="BsonValue"/> instances,
    /// so a caller cannot mutate a nested <see cref="BsonDocument"/> or <see cref="BsonArray"/> value to affect this
    /// result or any other read.
    /// </summary>
    public IReadOnlyDictionary<string, BsonValue> Metadata { get; }

    /// <summary>
    /// Gets a fresh deep-clone snapshot of the raw retrieved document, preserved for advanced callers. Each access
    /// returns an independent copy, so mutating a previously returned document has no effect on this result or on
    /// any subsequently returned snapshot.
    /// </summary>
    public BsonDocument RawDocument => (BsonDocument)_rawDocument.DeepClone();

    /// <summary>
    /// Gets a fresh deep-clone snapshot of the optional MongoDB-native <c>$rankFusion</c> <c>scoreDetails</c>
    /// diagnostic document, or <see langword="null"/> when not requested or not applicable. Each access returns an
    /// independent copy, matching <see cref="RawDocument"/>'s immutability semantics.
    /// </summary>
    public BsonDocument? ScoreDetails => (BsonDocument?)_scoreDetails?.DeepClone();
}
