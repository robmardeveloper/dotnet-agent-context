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
    /// <exception cref="ArgumentException">
    /// <paramref name="innerClient"/> holds a tool loop (<see cref="FunctionInvokingChatClient"/>), so the results it
    /// adds would never be compressed. The tool loop goes outside: <c>UseFunctionInvocation</c> before
    /// <c>UseContextManagement</c>.
    /// </exception>
    public ContextManagingChatClient(IChatClient innerClient, ContextManagementOptions? options = null)
        : base(innerClient)
    {
        this.options = options ?? new ContextManagementOptions();
        this.options.Validate();
        if (innerClient.GetService(typeof(FunctionInvokingChatClient)) is not null)
        {
            // Inside it, this client would see only the first request of each tool loop, and the results the loop
            // adds would never be compressed.
            throw new ArgumentException(
                "The tool loop (FunctionInvokingChatClient) is inside the context client, so the results it adds would never be compressed. Call UseFunctionInvocation before UseContextManagement in the builder, so the context client sits inside the loop.",
                nameof(innerClient));
        }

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

        // Still over after the old results and messages: the last resort, in order, until it fits. The recent results
        // other than the newest, then the recent messages up to the user's last one, then the newest result (unless
        // it is a part read back with context_restore, already as small as the tool makes it), then every result but
        // the newest down to one line, and at the very end the oldest rounds of tool work down to one note.
        if (compaction.TokensAfter > this.options.MaxContextTokens)
        {
            compaction = Then(compaction, compressor.CompactRecent(compaction.Messages, chatOptions, includeNewest: false));
        }

        if (compaction.TokensAfter > this.options.MaxContextTokens && conversationCompressor is not null)
        {
            compaction = Then(compaction, await conversationCompressor
                .CompactLastResortAsync(compaction.Messages, chatOptions, cancellationToken: cancellationToken).ConfigureAwait(false));
        }

        if (compaction.TokensAfter > this.options.MaxContextTokens)
        {
            compaction = Then(compaction, compressor.CompactRecent(compaction.Messages, chatOptions));
        }

        if (compaction.TokensAfter > this.options.MaxContextTokens)
        {
            compaction = Then(compaction, compressor.CompactToNotes(compaction.Messages, chatOptions));
        }

        // The notes are plain text, so the summaries of earlier messages and the notes between them now make longer
        // blocks than the tool rounds allowed before. One more pass over the conversation compresses those blocks
        // together. Each new stub keeps the ids of what it holds, so everything can still be read back. The notes
        // change on every request of the tool loop, so a written summary would be paid for and never reused: this
        // pass makes stubs only.
        if (compaction.TokensAfter > this.options.MaxContextTokens && conversationCompressor is not null)
        {
            compaction = Then(compaction, await conversationCompressor
                .CompactLastResortAsync(compaction.Messages, chatOptions, writeSummaries: false, cancellationToken).ConfigureAwait(false));
        }

        this.options.Metrics.Compacted(compaction);
        var messages = Recall.Add(this.options, compaction.Messages, chatOptions, compaction.TokensAfter);
        var tokens = this.options.TokenCounter.CountTokens(messages, chatOptions);
        if (tokens > this.options.MaxContextTokens)
        {
            // Nothing left to compress: the current turn and the newest result are too big on their own.
            this.options.Metrics.OverLimit("estimate");
            if (this.options.ThrowWhenOverLimit)
            {
                throw new ContextLimitExceededException(tokens, this.options.MaxContextTokens);
            }
        }

        return (messages, chatOptions);
    }

    private static Compaction Then(Compaction first, Compaction next) =>
        new(next.Messages, first.TokensBefore, next.TokensAfter,
            first.NewlyCompressed + next.NewlyCompressed, first.Reused + next.Reused);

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
            if (input > this.options.MaxContextTokens)
            {
                this.options.Metrics.OverLimit("reported");
            }

            this.options.TokenCounter.Observe(history, chatOptions, input);
        }
    }

    // The history is read more than once, so a lazy sequence must not be enumerated twice.
    private static IReadOnlyList<ChatMessage> Materialize(IEnumerable<ChatMessage> messages) =>
        messages as IReadOnlyList<ChatMessage> ?? [.. messages];
}
