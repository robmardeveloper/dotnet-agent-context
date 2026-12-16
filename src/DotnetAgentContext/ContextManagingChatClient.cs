using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>
/// Sits in the <see cref="IChatClient"/> pipeline and manages the conversation context before each call.
/// When the history grows past <see cref="ContextManagementOptions.MaxContextTokens"/>, old tool results are replaced
/// with short summaries and their full text goes to the <see cref="ContextManagementOptions.Store"/>. The caller's
/// history is never modified. Every response's usage teaches the <see cref="ContextManagementOptions.TokenCounter"/>.
/// </summary>
/// <remarks>Put it after <c>UseFunctionInvocation</c> in the builder, so it sees every round of the tool loop.</remarks>
public sealed class ContextManagingChatClient : DelegatingChatClient
{
    private readonly ContextManagementOptions options;
    private readonly ToolResultCompressor compressor;

    /// <summary>Wraps <paramref name="innerClient"/>.</summary>
    public ContextManagingChatClient(IChatClient innerClient, ContextManagementOptions? options = null)
        : base(innerClient)
    {
        this.options = options ?? new ContextManagementOptions();
        this.options.Validate();
        compressor = new ToolResultCompressor(this.options);
        conversationCompressor = this.options.CompressOldMessages ? new ConversationCompressor(this.options) : null;
    }

    private readonly ConversationCompressor? conversationCompressor;

    /// <summary>The counter in use, already corrected by the responses seen so far.</summary>
    public ITokenCounter TokenCounter => options.TokenCounter;

    /// <summary>Where the full text of compressed tool results is kept.</summary>
    public IContextStore Store => options.Store;

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        (var history, options) = await PrepareAsync(messages, options, cancellationToken).ConfigureAwait(false);
        var response = await base.GetResponseAsync(history, options, cancellationToken).ConfigureAwait(false);
        Learn(history, options, response.Usage);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        (var history, options) = await PrepareAsync(messages, options, cancellationToken).ConfigureAwait(false);
        UsageDetails? usage = null;
        await foreach (var update in base.GetStreamingResponseAsync(history, options, cancellationToken).ConfigureAwait(false))
        {
            // Usage usually comes in the last update. Keep the latest one seen.
            foreach (var content in update.Contents)
            {
                if (content is UsageContent usageContent)
                {
                    usage = usageContent.Details;
                }
            }

            yield return update;
        }

        Learn(history, options, usage);
    }

    private async Task<(IReadOnlyList<ChatMessage> History, ChatOptions? Options)> PrepareAsync(
        IEnumerable<ChatMessage> history, ChatOptions? chatOptions, CancellationToken cancellationToken)
    {
        chatOptions = WithContextTools(chatOptions);
        var compaction = compressor.Compact(Materialize(history), chatOptions);
        if (conversationCompressor is not null)
        {
            // Tool results first: they are usually the biggest items and the cheapest to read back.
            var conversation = await conversationCompressor
                .CompactAsync(compaction.Messages, chatOptions, cancellationToken).ConfigureAwait(false);
            compaction = new Compaction(conversation.Messages, compaction.TokensBefore, conversation.TokensAfter,
                compaction.NewlyCompressed + conversation.NewlyCompressed, compaction.Reused + conversation.Reused);
        }

        if (compaction.TokensAfter > this.options.MaxContextTokens)
        {
            // Still over after the old results and messages: the recent results give way too, except the newest.
            var recent = compressor.CompactRecent(compaction.Messages, chatOptions);
            compaction = new Compaction(recent.Messages, compaction.TokensBefore, recent.TokensAfter,
                compaction.NewlyCompressed + recent.NewlyCompressed, compaction.Reused);
        }

        this.options.Metrics.Compacted(compaction);
        var messages = Recall.Add(this.options, compaction.Messages, chatOptions, compaction.TokensAfter);
        return (messages, chatOptions);
    }

    // The caller's options are copied, never changed. Tools already there are not added twice.
    private ChatOptions? WithContextTools(ChatOptions? chatOptions)
    {
        if (!this.options.InjectTools)
        {
            return chatOptions;
        }

        var existing = chatOptions?.Tools ?? [];
        var missing = this.options.Tools.Where(tool => !existing.Any(e => e.Name == tool.Name)).ToList();
        if (missing.Count == 0)
        {
            return chatOptions;
        }

        var copy = chatOptions?.Clone() ?? new ChatOptions();
        copy.Tools = [.. existing, .. missing];
        return copy;
    }

    private void Learn(IReadOnlyList<ChatMessage> history, ChatOptions? chatOptions, UsageDetails? usage)
    {
        if (usage?.InputTokenCount is long input)
        {
            this.options.TokenCounter.Observe(history, chatOptions, input);
        }
    }

    // The history is read more than once, so a lazy sequence must not be enumerated twice.
    private static IReadOnlyList<ChatMessage> Materialize(IEnumerable<ChatMessage> messages) =>
        messages as IReadOnlyList<ChatMessage> ?? [.. messages];
}
