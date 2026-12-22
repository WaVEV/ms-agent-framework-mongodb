using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MongoDB.AgentFramework;

/// <summary>
/// A before-invoke Agent Framework context adapter that composes a <see cref="MongoDBRAGProvider"/> to supply
/// retrieved chunks as one attributed <see cref="ChatRole.User"/> context message.
/// </summary>
/// <remarks>
/// <para>
/// The message has one <see cref="TextContent"/> per chunk, each with a <see cref="CitationAnnotation"/> for the
/// chunk's source. The chunk's id, score and source are in the content's
/// <see cref="AIContent.AdditionalProperties"/>, and the complete <see cref="MongoDBRAGResult"/> is the citation's
/// <see cref="AIAnnotation.RawRepresentation"/>. Nothing the framework serializes carries a
/// <see cref="MongoDBRAGResult"/> or BSON value. <see cref="ChatMessage.Text"/> joins the chunk texts without a
/// separator, so read <see cref="ChatMessage.Contents"/> to get individual chunks.
/// </para>
/// <para>
/// Agent Framework tags the message as coming from an <see cref="AIContextProvider"/>.
/// <see cref="MongoDBChatHistoryProvider"/> leaves such messages out of stored history by default. Agent
/// Framework's own <c>InMemoryChatHistoryProvider</c> stores them, which replays retrieved chunks next to a fresh
/// injection from the second turn on; set its <c>StorageInputRequestMessageFilter</c> to keep only messages whose
/// <c>GetAgentRequestMessageSourceType()</c> is <c>External</c>.
/// </para>
/// </remarks>
public sealed class MongoDBRAGContextProvider : AIContextProvider
{
    /// <summary>
    /// The <see cref="ChatMessage.AdditionalProperties"/> key used to mark a message this adapter generated, so a
    /// later turn's query-building step can exclude it even if it gets merged back into
    /// <c>context.AIContext.Messages</c> — otherwise a retrieved chunk could be re-embedded and re-retrieved on a
    /// subsequent turn, a self-retrieval feedback loop.
    /// </summary>
    internal const string GeneratedTagKey = "_rag_generated";

    private readonly MongoDBRAGProvider _provider;
    private readonly MongoDBRAGContextProviderOptions _options;
    private readonly ILogger<MongoDBRAGContextProvider> _logger;

    /// <summary>
    /// Creates an adapter that composes <paramref name="provider"/>. The adapter does not own or dispose the
    /// composed provider; the caller that constructed it retains that responsibility.
    /// </summary>
    public MongoDBRAGContextProvider(
        MongoDBRAGProvider provider,
        MongoDBRAGContextProviderOptions? options = null,
        ILogger<MongoDBRAGContextProvider>? logger = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = (options ?? new MongoDBRAGContextProviderOptions()).Copy();
        _logger = logger ?? NullLogger<MongoDBRAGContextProvider>.Instance;
    }

    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => [];

    /// <inheritdoc />
    protected override async ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context,
        CancellationToken cancellationToken)
    {
        // Only non-empty User/Assistant messages become part of the search query: System/Tool messages are framing
        // or prior retrieved context, not conversational intent, and any message this adapter generated itself
        // (tagged with GeneratedTagKey, regardless of its role) is excluded so a retrieved chunk can never feed
        // back into its own retrieval query on a later turn. MaxRecentMessages windows only after this filtering,
        // so the window always reflects the most recent real conversation turns rather than raw message positions
        // that might land on framing/generated messages.
        IEnumerable<ChatMessage> messages = (context.AIContext.Messages ?? [])
            .Where(static message =>
                (message.Role == ChatRole.User || message.Role == ChatRole.Assistant) &&
                !string.IsNullOrWhiteSpace(message.Text) &&
                message.AdditionalProperties?.ContainsKey(GeneratedTagKey) != true);
        if (_options.MaxRecentMessages is { } window)
        {
            messages = messages.TakeLast(window);
        }

        string query = string.Join(" ", messages.Select(static message => message.Text));
        if (string.IsNullOrWhiteSpace(query))
        {
            return new AIContext();
        }

        try
        {
            IReadOnlyList<MongoDBRAGResult> results = await _provider.SearchAsync(
                query,
                cancellationToken).ConfigureAwait(false);
            if (results.Count == 0)
            {
                return new AIContext();
            }

            return new AIContext
            {
                Instructions = _options.Instructions,
                Messages = [MapContextMessage(results)],
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MongoDBRetrievalException)
        {
            _logger.LogWarning("MongoDB RAG adapter retrieval failed.");
            return new AIContext();
        }
        catch (MongoDBEmbeddingException)
        {
            _logger.LogWarning("MongoDB RAG adapter retrieval failed.");
            return new AIContext();
        }
        catch (MongoDBTimeoutException)
        {
            _logger.LogWarning("MongoDB RAG adapter retrieval failed.");
            return new AIContext();
        }
    }

    private static ChatMessage MapContextMessage(IReadOnlyList<MongoDBRAGResult> results)
    {
        List<AIContent> contents = [.. results.Select(MapContent)];
        return new ChatMessage(ChatRole.User, contents)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [GeneratedTagKey] = true },
        };
    }

    private static TextContent MapContent(MongoDBRAGResult result)
    {
        // Source name and link travel as the standard citation annotation. The complete result stays reachable as
        // the citation's RawRepresentation, which serializers ignore.
        var citation = new CitationAnnotation
        {
            Title = result.SourceName,
            Url = TryCreateAbsoluteUri(result.SourceUrl),
            RawRepresentation = result,
        };

        return new TextContent(result.Text)
        {
            Annotations = [citation],
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["_rag_id"] = result.Id,
                ["_rag_score"] = result.Score,
                ["_rag_source_name"] = result.SourceName,
                ["_rag_source_url"] = result.SourceUrl,
            },
        };
    }

    private static Uri? TryCreateAbsoluteUri(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ? uri : null;
}
