using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>
/// Replaces blocks of old conversation messages with one message each and keeps the full text in an
/// <see cref="IContextStore"/>, where <c>context_search</c> and <c>context_restore</c> can reach it.
/// </summary>
/// <remarks>
/// Only plain text messages from the user or the assistant are compressed. System messages, tool calls and tool
/// results are left to <see cref="ToolResultCompressor"/>, and the last
/// <see cref="ContextManagementOptions.KeepRecentMessages"/> messages are never touched.
/// <para>
/// With a <see cref="ContextManagementOptions.MessageSummarizer"/>, the message that replaces a block is a summary
/// written by that model, which keeps the facts word for word, so the model can answer from it without searching.
/// Without one, it is a stub cut from the text that says how many messages were taken out.
/// </para>
/// <para>
/// Blocks are cut by characters, not by the token estimate, because the estimate corrects itself between requests and
/// the blocks must not move: the same old messages always make the same block, and its summary is made once and kept
/// in the store, so the start of the conversation stays identical and the provider's prompt cache keeps working. A
/// block ends when it reaches <see cref="ContextManagementOptions.MessageBlockCharacters"/> or when a message that is
/// not plain text comes next. The last block before the protected messages is still growing, so it is not compressed
/// yet.
/// </para>
/// It works in the same two steps as <see cref="ToolResultCompressor"/>: reuse every summary made before, then
/// compress more, oldest first, only if the history is still over the limit.
/// </remarks>
internal sealed class ConversationCompressor(ContextManagementOptions options)
{
    /// <summary>The name stored as the "tool" of a compressed block, so search results can tell blocks apart.</summary>
    public const string SourceName = "conversation";

    /// <summary>
    /// What a written summary is expected to save, as a share of the block, when choosing how many blocks to summarize
    /// at once. Summaries aim at an eighth of the block. A lower guess picks a block too many rather than one too few.
    /// </summary>
    internal const double ExpectedSummarySaving = 0.8;

    /// <summary>The rules the summarizer gets. After billion-context's compression rules, in our own words.</summary>
    public const string SummaryInstructions = """
        You summarize a part of a conversation so that it can be taken out of the context. Your summary replaces it:
        what you leave out can only be found again by searching the original.

        Rules:
        - Keep word for word every name (people, pets, places, products, brands, shops, organizations, titles), every
          number, amount, price, quantity, size, date, time and duration.
        - Keep every fact the user gives about themselves: what they did, bought, own, plan, like or dislike, their
          habits, family, work and health, and every change to something said before (moved, sold, switched, no longer).
        - Keep what the assistant answered or recommended when it is specific: names, numbers, lists of items, steps.
        - If the text shows dates or times, keep them, and keep each fact with the date it was said.
        - Drop greetings, filler, generic advice and repetition.
        - Write short plain lines, in the order of the conversation, grouped by date when there are dates. Say who said
          each fact (the user or the assistant). Do not add anything that is not in the text, and do not comment.
        - Aim for about one eighth of the length of the original.
        """;

    private const string MessageSeparator = "\n\n";

    public async Task<Compaction> CompactAsync(
        IReadOnlyList<ChatMessage> history, ChatOptions? chatOptions, CancellationToken cancellationToken = default)
    {
        var counter = options.TokenCounter;
        var before = counter.CountTokens(history, chatOptions);
        var blocks = FindBlocks(history);
        var summaries = new Dictionary<int, (Block Block, string Summary)>();

        // Step 1: put back the summaries of blocks compressed in earlier requests.
        foreach (var block in blocks)
        {
            if (options.Store.Find(block.Id) is { } known)
            {
                summaries[block.Start] = (block, known.Summary);
            }
        }

        var reused = summaries.Count;
        IReadOnlyList<ChatMessage> messages = reused == 0 ? history : Build(history, summaries);
        var tokens = reused == 0 ? before : counter.CountTokens(messages, chatOptions);
        if (tokens <= options.MaxContextTokens)
        {
            return new Compaction(messages, before, tokens, 0, reused);
        }

        // Step 2: compress more blocks, oldest first, until the history is below the target. Written summaries take a
        // model call each, so the blocks that seem needed are summarized together, then the size is checked again.
        var target = options.MaxContextTokens - options.CompressInBlocksOf;
        var compressed = 0;
        var tried = new HashSet<int>();
        while (tokens > target)
        {
            var batch = NextBatch(blocks, summaries, tried, tokens - target);
            if (batch.Count == 0)
            {
                break;
            }

            var made = await CompressAllAsync(batch, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < batch.Count; i++)
            {
                if (made[i] is not { } compression)
                {
                    continue;
                }

                options.Store.Save(compression.Entry);
                summaries[batch[i].Start] = (batch[i], compression.Entry.Summary);
                tokens -= compression.Saved;
                compressed++;
            }
        }

        messages = Build(history, summaries);
        return new Compaction(messages, before, counter.CountTokens(messages, chatOptions), compressed, reused);
    }

    // The oldest blocks not compressed yet whose expected saving covers the excess. Without a summarizer the saving
    // is exact and only one block is taken at a time, as the stub costs nothing to make.
    private List<Block> NextBatch(
        List<Block> blocks, Dictionary<int, (Block Block, string Summary)> summaries, HashSet<int> tried, int excess)
    {
        var batch = new List<Block>();
        var expected = 0.0;
        foreach (var block in blocks)
        {
            if (summaries.ContainsKey(block.Start) || !tried.Add(block.Start))
            {
                continue;
            }

            batch.Add(block);
            expected += options.MessageSummarizer is null ? excess : Tokens(block.Text) * ExpectedSummarySaving;
            if (expected >= excess)
            {
                break;
            }
        }

        return batch;
    }

    private async Task<(CompressedResult Entry, int Saved)?[]> CompressAllAsync(List<Block> batch, CancellationToken cancellationToken)
    {
        if (options.MessageSummarizer is not { } summarizer)
        {
            return [.. batch.Select(TryCompress)];
        }

        using var gate = new SemaphoreSlim(options.MaxParallelSummaries);
        return await Task.WhenAll(batch.Select(async block =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await TrySummarizeAsync(summarizer, block, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
    }

    private async Task<(CompressedResult Entry, int Saved)?> TrySummarizeAsync(
        IChatClient summarizer, Block block, CancellationToken cancellationToken)
    {
        var originalTokens = Tokens(block.Text);
        if (originalTokens < options.MinToolResultTokens)
        {
            return null;
        }

        string written;
        try
        {
            var chatOptions = options.MessageSummarizerOptions?.Clone() ?? new ChatOptions();
            chatOptions.Instructions = SummaryInstructions;
            chatOptions.Tools = null;
            var response = await summarizer.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "The part of the conversation to summarize:\n\n" + block.Text)],
                chatOptions, cancellationToken).ConfigureAwait(false);
            written = response.Text.Trim();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A failed summary must not break the chat: the block gets the stub, which loses nothing, since the full
            // text is in the store either way.
            options.Metrics.SummaryFailed();
            return TryCompress(block);
        }

        var summary = WrittenSummary(block, written);
        var saved = originalTokens - Tokens(summary);
        if (written.Length == 0 || saved <= 0)
        {
            options.Metrics.SummaryFailed();
            return TryCompress(block);
        }

        options.Metrics.Summarized();
        return (new CompressedResult(block.Id, SourceName, block.Text, summary), saved);
    }

    /// <summary>The message that replaces a block summarized by the model.</summary>
    internal static string WrittenSummary(Block block, string written) =>
        string.Create(CultureInfo.InvariantCulture,
            $"[{block.Id}] Summary of {block.Count} earlier messages. {ContextTools.RestoreName} with id \"{block.Id}\" gives them in full.\n")
        + written;

    /// <summary>Consecutive old text messages, from index <paramref name="Start"/>, <paramref name="Count"/> of them.</summary>
    internal sealed record Block(int Start, int Count, string Text, string Id, string First, string Last);

    internal List<Block> FindBlocks(IReadOnlyList<ChatMessage> history)
    {
        var blocks = new List<Block>();
        var protectedFrom = Math.Max(0, history.Count - options.KeepRecentMessages);
        var text = new StringBuilder();
        var start = -1;
        var count = 0;
        string first = "", last = "";

        void Close()
        {
            if (start >= 0)
            {
                var original = text.ToString();
                blocks.Add(new Block(start, count, original, Id(original), first, last));
            }

            text.Clear();
            start = -1;
            count = 0;
        }

        for (var i = 0; i < protectedFrom; i++)
        {
            if (PlainText(history[i]) is not { } messageText)
            {
                Close();
                continue;
            }

            if (start < 0)
            {
                start = i;
            }

            var labelled = Label(history[i].Role) + ": " + messageText;
            text.Append(labelled).Append(MessageSeparator);
            if (count == 0)
            {
                first = labelled;
            }

            last = labelled;
            count++;
            if (text.Length >= options.MessageBlockCharacters)
            {
                Close();
            }
        }

        // What is left is the block still growing: the next messages may join it, so it is not ready.
        return blocks;
    }

    private (CompressedResult Entry, int Saved)? TryCompress(Block block)
    {
        var originalTokens = Tokens(block.Text);
        if (originalTokens < options.MinToolResultTokens)
        {
            return null;
        }

        // The summary states how many tokens it saves, which depends on its own length. A first draft gives that length.
        var draft = Summary(block, originalTokens);
        var saved = originalTokens - Tokens(draft);
        if (saved <= 0)
        {
            return null;
        }

        var summary = Summary(block, saved);
        return (new CompressedResult(block.Id, SourceName, block.Text, summary), originalTokens - Tokens(summary));
    }

    /// <summary>
    /// No model is called: the summary says how many messages were taken out and shows the start of the first and the
    /// last, so the model knows roughly what is there and that it can search it.
    /// </summary>
    internal static string Summary(Block block, int savedTokens)
    {
        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture,
            $"[{block.Id}] {block.Count} earlier messages compressed, about {savedTokens} tokens saved.\n");
        builder.Append("First: ").Append(ToolResultSummary.Cut(FirstLine(block.First), ToolResultSummary.MaxLineLength)).Append('\n');
        if (block.Count > 1)
        {
            builder.Append("Last: ").Append(ToolResultSummary.Cut(FirstLine(block.Last), ToolResultSummary.MaxLineLength)).Append('\n');
        }

        builder.Append(CultureInfo.InvariantCulture,
            $"[Call {ContextTools.SearchName} to find details in earlier messages, or {ContextTools.RestoreName} with id \"{block.Id}\" for the full text.]");
        return builder.ToString();
    }

    private static string FirstLine(string text) => text.ReplaceLineEndings("\n").Split('\n', 2)[0];

    /// <summary>The history with every chosen block replaced by one user message holding its summary.</summary>
    private static List<ChatMessage> Build(IReadOnlyList<ChatMessage> history, Dictionary<int, (Block Block, string Summary)> summaries)
    {
        var messages = new List<ChatMessage>(history.Count);
        for (var i = 0; i < history.Count; i++)
        {
            if (summaries.TryGetValue(i, out var replaced))
            {
                messages.Add(new ChatMessage(ChatRole.User, replaced.Summary));
                i += replaced.Block.Count - 1;
                continue;
            }

            messages.Add(history[i]);
        }

        return messages;
    }

    /// <summary>The text of a user or assistant message made only of text, or null if it is anything else.</summary>
    private static string? PlainText(ChatMessage message)
    {
        if ((message.Role != ChatRole.User && message.Role != ChatRole.Assistant) || message.Contents.Count == 0
            || !message.Contents.All(content => content is TextContent))
        {
            return null;
        }

        var text = string.Concat(message.Contents.Cast<TextContent>().Select(content => content.Text));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string Label(ChatRole role) => role == ChatRole.User ? "user" : "assistant";

    private static string Id(string text) =>
        "ctx-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("messages\n" + text)))[..8];

    private int Tokens(string text) =>
        options.TokenCounter.CountTokens([new ChatMessage(ChatRole.User, text)]) - EstimatingTokenCounter.TokensPerMessage;
}
