namespace MongoDB.AgentFramework;

/// <summary>Configuration for MongoDB RAG direct search, with mode-specific defaults and validation.</summary>
public sealed class MongoDBRAGProviderOptions
{
    /// <summary>The maximum accepted final result count.</summary>
    public const int MaxTopK = 1000;

    /// <summary>The maximum accepted ANN candidate count.</summary>
    public const int MaxNumCandidates = 10_000;

    /// <summary>The maximum number of full-text search field paths.</summary>
    public const int MaxSearchTextFieldNames = 20;

    /// <summary>The maximum number of metadata field paths.</summary>
    public const int MaxMetadataFieldNames = 50;

    /// <summary>
    /// The maximum number of documents MongoDB's native <c>$rerank</c> stage accepts per query
    /// (<c>numDocsToRerank</c>), per the documented Atlas Native Reranking limit.
    /// </summary>
    public const int MaxRerankCandidates = 1000;

    /// <summary>
    /// The Voyage AI reranking model used when <see cref="EnableReranking"/> is set and
    /// <see cref="RerankModel"/> is left unset. <c>rerank-2.5</c> is a generalist reranker available on every
    /// Atlas Native Reranking tier; unlike <c>rerank-3</c>/<c>rerank-3-lite</c> it does not require a dedicated
    /// (M10+) cluster, so it is the safest default.
    /// </summary>
    public const string DefaultRerankModel = "rerank-2.5";

    /// <summary>Gets or sets the retrieval strategy.</summary>
    public required MongoDBSearchMode SearchMode { get; set; }

    /// <summary>Gets or sets the Vector Search index name used by vector and hybrid modes.</summary>
    public string VectorIndexName { get; set; } = "agent_framework_rag_vector";

    /// <summary>Gets or sets the Search index name used by full-text and hybrid modes.</summary>
    public string SearchIndexName { get; set; } = "agent_framework_rag_search";

    /// <summary>Gets or sets the embedding field path used by vector and hybrid modes.</summary>
    public string VectorFieldName { get; set; } = "embedding";

    /// <summary>Gets or sets the text field paths queried by full-text and hybrid modes.</summary>
    public IReadOnlyList<string> SearchTextFieldNames { get; set; } = ["text"];

    /// <summary>Gets or sets the document identifier field path.</summary>
    public string IdFieldName { get; set; } = "_id";

    /// <summary>Gets or sets the chunk text field path mapped to <see cref="MongoDBRAGResult.Text"/>.</summary>
    public string ChunkTextFieldName { get; set; } = "text";

    /// <summary>Gets or sets the optional source title/name field path.</summary>
    public string? SourceNameFieldName { get; set; } = "source.name";

    /// <summary>Gets or sets the optional source URL field path.</summary>
    public string? SourceUrlFieldName { get; set; } = "source.url";

    /// <summary>Gets or sets optional metadata field paths mapped into <see cref="MongoDBRAGResult.Metadata"/>.</summary>
    public IReadOnlyList<string>? MetadataFieldNames { get; set; }

    /// <summary>Gets or sets the final result limit, from 1 through <see cref="MaxTopK"/>.</summary>
    public int TopK { get; set; } = 5;

    /// <summary>
    /// Gets or sets ANN candidates for <see cref="MongoDBSearchMode.VectorAnn"/> and the vector input of
    /// <see cref="MongoDBSearchMode.HybridRrf"/>. Must be null for <see cref="MongoDBSearchMode.VectorEnn"/> and
    /// <see cref="MongoDBSearchMode.FullText"/>.
    /// </summary>
    public int? NumCandidates { get; set; }

    /// <summary>Gets or sets the hybrid vector-input fusion weight. Defaults to 1.0.</summary>
    public double VectorWeight { get; set; } = 1.0;

    /// <summary>Gets or sets the hybrid text-input fusion weight. Defaults to 1.0.</summary>
    public double TextWeight { get; set; } = 1.0;

    /// <summary>
    /// Gets or sets the <see cref="MongoDBSearchMode.HybridRrf"/> vector-input candidate limit: the
    /// <c>$vectorSearch</c> stage's own <c>limit</c> inside the rank-fusion vector pipeline, bounding candidates
    /// handed to <c>$rankFusion</c> and distinct from the final <see cref="TopK"/>. Defaults using the same
    /// over-fetch heuristic as <see cref="NumCandidates"/> when unset. Must be null for every mode other than
    /// <see cref="MongoDBSearchMode.HybridRrf"/>.
    /// </summary>
    public int? VectorCandidateLimit { get; set; }

    /// <summary>
    /// Gets or sets the <see cref="MongoDBSearchMode.HybridRrf"/> text-input candidate limit: the <c>$limit</c>
    /// stage after <c>$search</c> inside the rank-fusion text pipeline, bounding candidates handed to
    /// <c>$rankFusion</c> and distinct from the final <see cref="TopK"/>. Defaults using the same over-fetch
    /// heuristic as <see cref="VectorCandidateLimit"/> when unset. Must be null for every mode other than
    /// <see cref="MongoDBSearchMode.HybridRrf"/>.
    /// </summary>
    public int? TextCandidateLimit { get; set; }

    /// <summary>
    /// Gets or sets whether a native <c>$rerank</c> stage is appended after the retrieval stage, reordering the
    /// retrieved candidates with a Voyage AI reranking model so the most relevant chunks come first. Reranking
    /// makes <see cref="MongoDBRAGResult.Score"/> the rerank relevance score and surfaces it again, alongside the
    /// preserved retrieval score, in <see cref="MongoDBRAGResult.ScoreDetails"/>. Defaults to
    /// <see langword="false"/>. Requires MongoDB Atlas on MongoDB 9.0+ with Native Reranking enabled in Project
    /// Settings; it is not available on self-managed or Atlas Local deployments, and is supported for every
    /// search mode except <see cref="MongoDBSearchMode.VectorEnn"/>, whose exact-scan contract cannot over-fetch
    /// the candidates a reranker needs.
    /// </summary>
    public bool EnableReranking { get; set; }

    /// <summary>
    /// Gets or sets the Voyage AI reranking model name passed to <c>$rerank</c> (for example
    /// <c>"rerank-2.5"</c>, <c>"rerank-3"</c>, or a lite variant). Defaults to <see cref="DefaultRerankModel"/>
    /// when reranking is enabled; must be null or whitespace-free when reranking is disabled, and must not be
    /// empty when reranking is enabled. <c>rerank-3</c> and <c>rerank-3-lite</c> additionally require a dedicated
    /// (M10+) Atlas cluster.
    /// </summary>
    public string? RerankModel { get; set; }

    /// <summary>
    /// Gets or sets the number of retrieved candidates handed to <c>$rerank</c> (<c>numDocsToRerank</c>): the
    /// candidate count before reranking, which the retrieval stage over-fetches to before <c>$rerank</c> returns
    /// them re-sorted, after which the pipeline narrows to <see cref="TopK"/>. Defaults to
    /// <see cref="TopK"/> (over-fetch retrieval inputs instead so the reranker still sees
    /// <see cref="DefaultNumCandidates"/>-scale candidate pools in Hybrid RRF); when set explicitly it must be
    /// between <see cref="TopK"/> and <see cref="MaxRerankCandidates"/>. Must be null when
    /// <see cref="EnableReranking"/> is <see langword="false"/>.
    /// </summary>
    public int? RerankCandidateCount { get; set; }

    /// <summary>
    /// Gets or sets whether <see cref="MongoDBSearchMode.HybridRrf"/> requests <c>$rankFusion</c>'s
    /// <c>scoreDetails</c> diagnostic metadata. Defaults to <see langword="false"/>, since MongoDB does not
    /// guarantee <c>scoreDetails</c>' internal shape (rag.md: "not a compatibility guarantee"). Must be
    /// <see langword="false"/> for every mode other than <see cref="MongoDBSearchMode.HybridRrf"/>. When
    /// <see cref="EnableReranking"/> is set, <c>$rankFusion</c>'s raw <c>scoreDetails</c> metadata keyword is
    /// unavailable after <c>$rerank</c>, so the captured details document instead carries the preserved retrieval
    /// and rerank scores regardless of this setting.
    /// </summary>
    public bool IncludeScoreDetails { get; set; }

    /// <summary>
    /// Gets or sets the caller-configured mandatory filter translated into every active retrieval branch. This is
    /// the sole supported mechanism for tenant and authorization constraints; it must never be derived from raw
    /// BSON or model output.
    /// </summary>
    public MongoDBRAGFilter? MandatoryFilter { get; set; }

    /// <summary>Gets or sets an optional complete retrieval deadline.</summary>
    public TimeSpan? RetrievalTimeout { get; set; }

    /// <summary>
    /// Gets or sets whether the provider creates its RAG collection (when missing) and the Vector Search and/or
    /// Search indexes its configured <see cref="SearchMode"/> requires automatically on first
    /// <see cref="MongoDBRAGProvider.SearchAsync"/>, for development. Defaults to <see langword="false"/>:
    /// production deployments should keep index provisioning an explicit, separately privileged operation (see
    /// docs/spec/features/index-management.md's least-privilege roles) via <see cref="MongoDBRAGIndexManager"/>.
    /// When disabled and a required index is missing, a search that would otherwise silently return no chunks
    /// raises a clear <see cref="MongoDBIndexMissingException"/> instead. Index definitions are derived from the
    /// configured index/field names, the embedding dimensions, and the mandatory-filter fields; a mode that does
    /// not use an index kind (for example <see cref="MongoDBSearchMode.FullText"/> and the Vector Search index)
    /// never creates it.
    /// </summary>
    public bool AutoCreateIndexes { get; set; }

    /// <summary>Validates all options without contacting MongoDB.</summary>
    public void Validate()
    {
        Internal.FieldPath.Validate(IdFieldName, nameof(IdFieldName));
        Internal.FieldPath.Validate(ChunkTextFieldName, nameof(ChunkTextFieldName));
        if (SourceNameFieldName is not null)
        {
            Internal.FieldPath.Validate(SourceNameFieldName, nameof(SourceNameFieldName));
        }

        if (SourceUrlFieldName is not null)
        {
            Internal.FieldPath.Validate(SourceUrlFieldName, nameof(SourceUrlFieldName));
        }

        ValidateMetadataFieldNames();

        if (TopK is < 1 or > MaxTopK)
        {
            throw new MongoDBConfigurationException($"TopK must be between 1 and {MaxTopK}.");
        }

        ValidateRerankConfiguration();

        // Only validate the vector/search configuration a mode actually reads, per the search-mode option contract
        // in docs/spec/features/rag.md: vector-only modes must not require search index/field configuration, and
        // FullText must not require vector index/field configuration. Hybrid RRF is the only mode that reads both.
        switch (SearchMode)
        {
            case MongoDBSearchMode.VectorAnn:
                ValidateVectorConfiguration();
                ValidateNumCandidates();
                RequireHybridOnlyOptionsUnset();
                break;
            case MongoDBSearchMode.VectorEnn:
                ValidateVectorConfiguration();
                if (NumCandidates is not null)
                {
                    throw new MongoDBConfigurationException(
                        "NumCandidates must not be set for VectorEnn (exact) search.");
                }

                RequireHybridOnlyOptionsUnset();
                break;
            case MongoDBSearchMode.FullText:
                ValidateSearchConfiguration();
                if (NumCandidates is not null)
                {
                    throw new MongoDBConfigurationException(
                        "NumCandidates is not used with FullText search.");
                }

                RequireHybridOnlyOptionsUnset();
                break;
            case MongoDBSearchMode.HybridRrf:
                ValidateVectorConfiguration();
                ValidateSearchConfiguration();
                ValidateNumCandidates();
                ValidateCandidateLimit(VectorCandidateLimit, nameof(VectorCandidateLimit));
                ValidateCandidateLimit(TextCandidateLimit, nameof(TextCandidateLimit));
                ValidateVectorCandidateRelationship();
                if (VectorWeight <= 0 && TextWeight <= 0)
                {
                    throw new MongoDBConfigurationException(
                        "At least one of VectorWeight or TextWeight must be greater than zero.");
                }

                break;
            default:
                throw new MongoDBConfigurationException($"Unsupported search mode '{SearchMode}'.");
        }

        ValidateWeight(VectorWeight, nameof(VectorWeight));
        ValidateWeight(TextWeight, nameof(TextWeight));

        if (RetrievalTimeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new MongoDBConfigurationException("RetrievalTimeout must be positive when configured.");
        }
    }

    /// <summary>Validates this instance and returns an independent, immutable snapshot copy.</summary>
    internal MongoDBRAGProviderOptions Copy()
    {
        Validate();
        return new MongoDBRAGProviderOptions
        {
            SearchMode = SearchMode,
            VectorIndexName = VectorIndexName,
            SearchIndexName = SearchIndexName,
            VectorFieldName = VectorFieldName,
            SearchTextFieldNames = [.. SearchTextFieldNames],
            IdFieldName = IdFieldName,
            ChunkTextFieldName = ChunkTextFieldName,
            SourceNameFieldName = SourceNameFieldName,
            SourceUrlFieldName = SourceUrlFieldName,
            MetadataFieldNames = MetadataFieldNames is null ? null : [.. MetadataFieldNames],
            TopK = TopK,
            NumCandidates = NumCandidates,
            VectorWeight = VectorWeight,
            TextWeight = TextWeight,
            VectorCandidateLimit = VectorCandidateLimit,
            TextCandidateLimit = TextCandidateLimit,
            EnableReranking = EnableReranking,
            RerankModel = RerankModel,
            RerankCandidateCount = RerankCandidateCount,
            IncludeScoreDetails = IncludeScoreDetails,
            MandatoryFilter = MandatoryFilter,
            RetrievalTimeout = RetrievalTimeout,
            AutoCreateIndexes = AutoCreateIndexes,
        };
    }

    private void ValidateVectorConfiguration()
    {
        Internal.IndexName.Validate(VectorIndexName, nameof(VectorIndexName));
        Internal.FieldPath.Validate(VectorFieldName, nameof(VectorFieldName));
    }

    private void ValidateSearchConfiguration()
    {
        Internal.IndexName.Validate(SearchIndexName, nameof(SearchIndexName));
        ValidateSearchTextFieldNames();
    }

    private void ValidateNumCandidates()
    {
        if (NumCandidates is not { } candidates)
        {
            return;
        }

        if (candidates is < 1 or > MaxNumCandidates)
        {
            throw new MongoDBConfigurationException(
                $"NumCandidates must be between 1 and {MaxNumCandidates}.");
        }

        if (candidates < TopK)
        {
            throw new MongoDBConfigurationException("NumCandidates must be at least TopK.");
        }
    }

    /// <summary>
    /// Guards <see cref="VectorCandidateLimit"/>/<see cref="TextCandidateLimit"/>/<see cref="IncludeScoreDetails"/>
    /// for every mode other than <see cref="MongoDBSearchMode.HybridRrf"/>: they configure only the
    /// <c>$rankFusion</c> pipeline, so a caller-configured value would be silently unusable in every other mode.
    /// </summary>
    private void RequireHybridOnlyOptionsUnset()
    {
        if (VectorCandidateLimit is not null)
        {
            throw new MongoDBConfigurationException(
                $"{nameof(VectorCandidateLimit)} is only used with {MongoDBSearchMode.HybridRrf}.");
        }

        if (TextCandidateLimit is not null)
        {
            throw new MongoDBConfigurationException(
                $"{nameof(TextCandidateLimit)} is only used with {MongoDBSearchMode.HybridRrf}.");
        }

        if (IncludeScoreDetails)
        {
            throw new MongoDBConfigurationException(
                $"{nameof(IncludeScoreDetails)} is only used with {MongoDBSearchMode.HybridRrf}.");
        }
    }

    private static void ValidateCandidateLimit(int? limit, string name)
    {
        if (limit is not { } value)
        {
            return;
        }

        if (value is < 1 or > MaxNumCandidates)
        {
            throw new MongoDBConfigurationException($"{name} must be between 1 and {MaxNumCandidates}.");
        }
    }

    /// <summary>
    /// Guards the reranking options for every search mode. When reranking is disabled, a caller-configured
    /// <see cref="RerankModel"/>/<see cref="RerankCandidateCount"/> would be silently unusable, so both must be
    /// unset -- the same fail-fast contract <see cref="RequireHybridOnlyOptionsUnset"/> applies to the
    /// Hybrid-only options. <see cref="MongoDBSearchMode.VectorEnn"/> cannot rerank at all: exact search is a
    /// full scan whose contract returns exactly <c>limit</c> results, so the pipeline cannot over-fetch the
    /// candidate pool a reranker needs, and configuring it would silently rerank only a <see cref="TopK"/>-sized
    /// window.
    /// </summary>
    private void ValidateRerankConfiguration()
    {
        if (!EnableReranking)
        {
            if (RerankModel is not null)
            {
                throw new MongoDBConfigurationException(
                    $"{nameof(RerankModel)} is only used when {nameof(EnableReranking)} is true.");
            }

            if (RerankCandidateCount is not null)
            {
                throw new MongoDBConfigurationException(
                    $"{nameof(RerankCandidateCount)} is only used when {nameof(EnableReranking)} is true.");
            }

            return;
        }

        if (SearchMode == MongoDBSearchMode.VectorEnn)
        {
            throw new MongoDBConfigurationException(
                $"{nameof(EnableReranking)} is not supported with {MongoDBSearchMode.VectorEnn}: exact search " +
                "cannot over-fetch the candidate pool a reranker needs. Use VectorAnn, FullText, or HybridRrf.");
        }

        if (RerankModel is not null && string.IsNullOrWhiteSpace(RerankModel))
        {
            throw new MongoDBConfigurationException($"{nameof(RerankModel)} must not be empty.");
        }

        if (RerankCandidateCount is { } candidates)
        {
            if (candidates is < 1 or > MaxRerankCandidates)
            {
                throw new MongoDBConfigurationException(
                    $"{nameof(RerankCandidateCount)} must be between 1 and {MaxRerankCandidates}.");
            }

            if (candidates < TopK)
            {
                // $rerank never expands the set it is handed, so a smaller candidate count would silently cap
                // the final result count below the configured TopK.
                throw new MongoDBConfigurationException(
                    $"{nameof(RerankCandidateCount)} must be at least TopK.");
            }
        }
    }

    /// <summary>
    /// <c>$vectorSearch</c> requires its ANN candidate pool (<c>numCandidates</c>) to be at least its own result
    /// <c>limit</c>. For Hybrid, that limit is <see cref="VectorCandidateLimit"/> -- the vector input's own
    /// <c>$vectorSearch.limit</c> fed into <c>$rankFusion</c> -- not the final <see cref="TopK"/>, so this checks
    /// the effective (explicit-or-default) values of both in addition to (not instead of)
    /// <see cref="ValidateNumCandidates"/>'s separate <see cref="NumCandidates"/> &gt;= <see cref="TopK"/> check.
    /// </summary>
    private void ValidateVectorCandidateRelationship()
    {
        int effectiveNumCandidates = NumCandidates ?? DefaultNumCandidates(TopK);
        int effectiveVectorCandidateLimit = VectorCandidateLimit ?? DefaultNumCandidates(TopK);
        if (effectiveNumCandidates < effectiveVectorCandidateLimit)
        {
            throw new MongoDBConfigurationException(
                $"NumCandidates ({effectiveNumCandidates}) must be at least VectorCandidateLimit " +
                $"({effectiveVectorCandidateLimit}).");
        }
    }

    /// <summary>
    /// The same ANN over-fetch heuristic used for <see cref="NumCandidates"/>, <see cref="VectorCandidateLimit"/>,
    /// and <see cref="TextCandidateLimit"/> defaults; shared with <c>MongoDBRAGProvider</c> so the heuristic is
    /// defined exactly once.
    /// </summary>
    internal static int DefaultNumCandidates(int topK) =>
        Math.Min(MaxNumCandidates, Math.Max(topK * 10, 100));

    /// <summary>
    /// The effective candidate count handed to <c>$rerank</c> (<c>numDocsToRerank</c>): the configured
    /// <see cref="RerankCandidateCount"/>, or <see cref="TopK"/> when unset. <see cref="TopK"/> suffices without
    /// an explicit value because the retrieval stage still over-fetches its own inputs (Hybrid's per-branch
    /// candidate limits), so the reranker re-sorts a pool at least this large even though the retrieval
    /// stage's own output limit stays <see cref="TopK"/>.
    /// </summary>
    internal int EffectiveRerankCandidateCount() => RerankCandidateCount ?? TopK;

    private void ValidateSearchTextFieldNames()
    {
        if (SearchTextFieldNames is null || SearchTextFieldNames.Count == 0)
        {
            throw new MongoDBConfigurationException(
                "SearchTextFieldNames must contain at least one field path.");
        }

        if (SearchTextFieldNames.Count > MaxSearchTextFieldNames)
        {
            throw new MongoDBConfigurationException(
                $"SearchTextFieldNames must not exceed {MaxSearchTextFieldNames} entries.");
        }

        foreach (string field in SearchTextFieldNames)
        {
            Internal.FieldPath.Validate(field, nameof(SearchTextFieldNames));
        }
    }

    private void ValidateMetadataFieldNames()
    {
        if (MetadataFieldNames is null)
        {
            return;
        }

        if (MetadataFieldNames.Count > MaxMetadataFieldNames)
        {
            throw new MongoDBConfigurationException(
                $"MetadataFieldNames must not exceed {MaxMetadataFieldNames} entries.");
        }

        foreach (string field in MetadataFieldNames)
        {
            Internal.FieldPath.Validate(field, nameof(MetadataFieldNames));
        }
    }

    private static void ValidateWeight(double weight, string name)
    {
        if (double.IsNaN(weight) || double.IsInfinity(weight))
        {
            throw new MongoDBConfigurationException($"{name} must be finite.");
        }

        if (weight < 0)
        {
            throw new MongoDBConfigurationException($"{name} must not be negative.");
        }
    }

    /// <summary>Requires a non-empty, non-whitespace string, used to validate constructor arguments.</summary>
    internal static string RequireText(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new MongoDBConfigurationException($"{name} must not be empty.");
        }

        return value;
    }
}
