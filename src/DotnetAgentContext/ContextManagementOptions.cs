using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>Settings for <see cref="ContextManagingChatClient"/>.</summary>
public sealed class ContextManagementOptions
{
    /// <summary>Above this estimate, old tool results are compressed. Default 60,000 tokens.</summary>
    public int MaxContextTokens { get; set; } = 60_000;

    /// <summary>
    /// How far below <see cref="MaxContextTokens"/> each compression goes. A wide margin compresses less often, and
    /// every compression changes the conversation the provider has cached. Default 10,000 tokens.
    /// </summary>
    public int CompressInBlocksOf { get; set; } = 10_000;

    /// <summary>
    /// The most recent tool results, and the calls that asked for them, are not compressed while there is room,
    /// because the model is probably still using them. Default 3.
    /// </summary>
    public int KeepRecentToolResults { get; set; } = 3;

    /// <summary>
    /// Smaller tool results, and tool calls with shorter arguments, are left alone while there is room, as their
    /// summary would save little. Default 500 tokens.
    /// </summary>
    public int MinToolResultTokens { get; set; } = 500;

    /// <summary>
    /// Also compresses old conversation messages, not only tool results: blocks of old user and assistant messages are
    /// replaced with one short message each, and the model can search them or ask for them back. For long chats, where
    /// the history is mostly conversation. Without it, conversation messages are never compressed, so a long chat can
    /// go over <see cref="MaxContextTokens"/>. Default false.
    /// </summary>
    public bool CompressOldMessages { get; set; }

    /// <summary>
    /// With <see cref="CompressOldMessages"/>, the most recent messages are not compressed while there is room. As a
    /// last resort they are, up to the user's last message. Default 20.
    /// </summary>
    public int KeepRecentMessages { get; set; } = 20;

    /// <summary>
    /// With <see cref="CompressOldMessages"/>, old messages are compressed in blocks of about this many characters.
    /// Bigger blocks mean fewer summaries in the context but more text to read back when the model restores one.
    /// Default 16,000 characters, about 4,000 tokens of English.
    /// </summary>
    public int MessageBlockCharacters { get; set; } = 16_000;

    /// <summary>
    /// With <see cref="CompressOldMessages"/>, the model that summarizes each block of old messages. Its summary keeps
    /// names, numbers, dates and decisions word for word, so the model answering can use it without searching. Each
    /// block is summarized once, and the summary is reused on every later request. Without one, a block is replaced
    /// by a short stub and the model has to search for what it needs. Default null.
    /// </summary>
    /// <remarks>A small, cheap model is usually enough. It may be the same client the agent uses.</remarks>
    public IChatClient? MessageSummarizer { get; set; }

    /// <summary>
    /// Options for <see cref="MessageSummarizer"/> calls, such as the model id or the output limit. They are copied
    /// for each call. The instructions are always the library's summary rules and no tools are sent. Default null.
    /// </summary>
    public ChatOptions? MessageSummarizerOptions { get; set; }

    /// <summary>
    /// With <see cref="CompressOldMessages"/>, when even the summaries of old blocks do not fit, this many consecutive
    /// summaries are merged into one, oldest first, and this many merged groups into one more if needed. Restoring a
    /// group gives back the summaries it was made from, each with its own id, so nothing is lost. Without a
    /// <see cref="MessageSummarizer"/> the group is a short note, with one it is a merged summary. Default 8.
    /// </summary>
    public int SummaryGroupSize { get; set; } = 8;

    /// <summary>
    /// How many blocks <see cref="MessageSummarizer"/> may summarize at the same time, when a long history arrives at
    /// once. Default 4.
    /// </summary>
    public int MaxParallelSummaries { get; set; } = 4;

    /// <summary>
    /// Once something has been compressed, each request searches it for the words of the user's last message and adds
    /// up to this many matching lines to that message, each with the id <c>context_restore</c> reads in full. The
    /// model then sees what was compressed about the question without having to decide to search. Lines are dropped
    /// when they would take the request over <see cref="MaxContextTokens"/>. 0 turns it off. Default 0.
    /// </summary>
    public int RecallLines { get; set; }

    /// <summary>How tokens are counted. By default a character estimate that corrects itself with real usage.</summary>
    public ITokenCounter TokenCounter { get; set; } = new EstimatingTokenCounter();

    /// <summary>Where the full text of compressed results is kept. By default in memory.</summary>
    public IContextStore Store { get; set; } = new InMemoryContextStore();

    /// <summary>Where the metrics go. Pass one built with an <c>IMeterFactory</c> to use dependency injection.</summary>
    public ContextMetrics Metrics { get; set; } = new();

    /// <summary>
    /// Adds <c>context_restore</c> and <c>context_search</c> to every request, so the model can ask for what was
    /// compressed. Default true. They are added on every request, compressed or not, so the tool list never changes
    /// and the provider's prompt cache is not broken.
    /// </summary>
    public bool InjectTools { get; set; } = true;

    /// <summary>
    /// <c>context_restore</c> and <c>context_search</c>, ready to run. The context layer tells the model about them,
    /// but the layer that runs tools has to know them too: give them to
    /// <see cref="FunctionInvokingChatClient.AdditionalTools"/>.
    /// </summary>
    public IReadOnlyList<AITool> Tools => tools ??= ContextTools.Create(this);

    /// <summary>
    /// What happens when a request is still over <see cref="MaxContextTokens"/> after every compression, by the
    /// estimate. False, the default: it is sent anyway and counted in the metric <c>context.over_limit</c>, as the
    /// provider's real window is often larger than the limit. True: <see cref="ContextLimitExceededException"/> is
    /// thrown and nothing is sent.
    /// </summary>
    public bool ThrowWhenOverLimit { get; set; }

    private IReadOnlyList<AITool>? tools;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxContextTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(CompressInBlocksOf);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(CompressInBlocksOf, MaxContextTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(KeepRecentToolResults);
        ArgumentOutOfRangeException.ThrowIfNegative(MinToolResultTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(KeepRecentMessages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MessageBlockCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxParallelSummaries);
        ArgumentOutOfRangeException.ThrowIfLessThan(SummaryGroupSize, 2);
        ArgumentOutOfRangeException.ThrowIfNegative(RecallLines);
        ArgumentNullException.ThrowIfNull(TokenCounter);
        ArgumentNullException.ThrowIfNull(Store);
        ArgumentNullException.ThrowIfNull(Metrics);
    }
}
