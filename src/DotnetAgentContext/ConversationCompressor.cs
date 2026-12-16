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
    /// The "tool" of a merged group of summaries. Search leaves these out: the text they hold is already in the blocks
    /// they were made from, word for word.
    /// </summary>
    public const string GroupSourceName = "conversation summaries";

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

    /// <summary>The rules for merging summaries when even the summaries do not fit.</summary>
    public const string MergeInstructions = """
        You merge consecutive summaries of a conversation into one shorter summary. Your summary replaces them: what you
        leave out can only be found again by searching the original conversation.

        Rules:
        - Keep word for word every name, number, amount, price, quantity, size, date, time and duration.
        - Keep every fact the user gives about themselves, and every change to something said before. When a later
          summary updates an earlier fact, keep both, each with its date.
        - Keep specific answers and recommendations of the assistant only when they hold names, numbers or lists.
        - Keep the dates, and each fact with its date. Keep the order of the conversation.
        - Drop what is generic or repeated. Do not add anything that is not in the summaries, and do not comment.
        - Aim for about one third of the length of the summaries.
        """;

    private const string MessageSeparator = "\n\n";

    public Task<Compaction> CompactAsync(
        IReadOnlyList<ChatMessage> history, ChatOptions? chatOptions, CancellationToken cancellationToken = default) =>
        CompactAsync(history, chatOptions, lastResort: false, writeSummaries: true, cancellationToken);

    /// <summary>
    /// The last step for messages, when the history is still over the limit after everything else: the recent
    /// messages that <see cref="ContextManagementOptions.KeepRecentMessages"/> keeps are compressed too, up to the
    /// user's last message, which opens the current turn and is never touched. It goes only to the limit, not below.
    /// </summary>
    /// <param name="history">The history to compress.</param>
    /// <param name="chatOptions">The options of the request, for the count.</param>
    /// <param name="writeSummaries">
    /// False to make only stubs, without calling the <see cref="ContextManagementOptions.MessageSummarizer"/>. For a
    /// history whose text changes on every request, where a written summary would be paid for and never reused.
    /// </param>
    /// <param name="cancellationToken">Cancels the summaries.</param>
    public Task<Compaction> CompactLastResortAsync(
        IReadOnlyList<ChatMessage> history, ChatOptions? chatOptions, bool writeSummaries = true,
        CancellationToken cancellationToken = default) =>
        CompactAsync(history, chatOptions, lastResort: true, writeSummaries, cancellationToken);

    private async Task<Compaction> CompactAsync(
        IReadOnlyList<ChatMessage> history, ChatOptions? chatOptions, bool lastResort, bool writeSummaries,
        CancellationToken cancellationToken)
    {
        var summarizer = writeSummaries ? options.MessageSummarizer : null;
        var counter = options.TokenCounter;
        var before = counter.CountTokens(history, chatOptions);
        var blocks = FindBlocks(history, lastResort);
        // What replaces the history, by the index of its first block: one block's summary, or a group's.
        var parts = new SortedDictionary<int, Part>();

        // Step 1: put back the summaries of blocks compressed in earlier requests, then the groups merged before.
        for (var i = 0; i < blocks.Count; i++)
        {
            if (options.Store.Find(blocks[i].Id) is { } known)
            {
                parts[i] = Part.Of(i, blocks[i], known.Summary);
            }
        }

        var reused = parts.Count + ReuseGroups(blocks, parts);
        IReadOnlyList<ChatMessage> messages = reused == 0 ? history : Build(history, parts);
        var tokens = reused == 0 ? before : counter.CountTokens(messages, chatOptions);
        if (tokens <= options.MaxContextTokens)
        {
            return new Compaction(messages, before, tokens, 0, reused);
        }

        // Step 2: compress more blocks, oldest first, until the history is below the target. Written summaries take a
        // model call each, so the blocks that seem needed are summarized together, then the size is checked again.
        // The last resort only makes the history fit. The usual margin would cost recent messages for nothing.
        var target = lastResort ? options.MaxContextTokens : options.MaxContextTokens - options.CompressInBlocksOf;
        // The minimum size keeps small blocks whole while there is room. As a last resort any saving counts.
        var minimum = lastResort ? 0 : options.MinToolResultTokens;
        var compressed = 0;
        var tried = new HashSet<int>();
        while (tokens > target)
        {
            var batch = NextBatch(blocks, parts, tried, tokens - target, summarizer);
            if (batch.Count == 0)
            {
                break;
            }

            var made = await CompressAllAsync([.. batch.Select(i => blocks[i])], minimum, summarizer, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < batch.Count; i++)
            {
                if (made[i] is not { } compression)
                {
                    continue;
                }

                options.Store.Save(compression.Entry);
                parts[batch[i]] = Part.Of(batch[i], blocks[batch[i]], compression.Entry.Summary);
                tokens -= compression.Saved;
                compressed++;
            }
        }

        // Step 3: when every old block is compressed and the summaries still do not fit, merge groups of them into one
        // each, oldest first, and groups of groups if needed.
        if (tokens > target)
        {
            (tokens, var merged) = await MergeGroupsAsync(blocks, parts, tokens, target, summarizer, cancellationToken)
                .ConfigureAwait(false);
            compressed += merged;
        }

        messages = Build(history, parts);
        return new Compaction(messages, before, counter.CountTokens(messages, chatOptions), compressed, reused);
    }

    /// <summary>
    /// What stands in the history for one or more blocks: the summary of block <paramref name="FirstBlock"/>, or of a
    /// group of <paramref name="Blocks"/> blocks from it, which covers <paramref name="Count"/> messages from index
    /// <paramref name="Start"/>.
    /// </summary>
    private sealed record Part(int FirstBlock, int Blocks, int Level, int Start, int Count, string Id, string Text)
    {
        public static Part Of(int index, Block block, string summary) =>
            new(index, 1, 1, block.Start, block.Count, block.Id, summary);

        public int End => Start + Count;
    }

    // Groups are fixed by position: at level 2, blocks 0 to 7, 8 to 15 and so on (with groups of 8). At level 3, eight
    // level-2 groups. A group's id comes from its parts' text. So the same history always makes the same groups, and
    // the start of the conversation stays the same for the prompt cache.
    private int GroupBlocks(int level) => (int)Math.Pow(options.SummaryGroupSize, level - 1);

    // The parts that make up group number index at a level, if they are all there, one level down, with no gap.
    private List<Part>? Children(SortedDictionary<int, Part> parts, int level, int index)
    {
        var size = GroupBlocks(level - 1);
        var first = index * GroupBlocks(level);
        var children = new List<Part>(options.SummaryGroupSize);
        for (var c = 0; c < options.SummaryGroupSize; c++)
        {
            if (!parts.TryGetValue(first + (c * size), out var child) || child.Level != level - 1 || child.Blocks != size
                || (children.Count > 0 && children[^1].End != child.Start))
            {
                return null;
            }

            children.Add(child);
        }

        return children;
    }

    private static string GroupId(int level, List<Part> children) =>
        "ctx-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"group {level}\n" + string.Join("\n", children.Select(c => c.Text)))))[..8];

    private static Part Group(int level, List<Part> children, string id, string text) =>
        new(children[0].FirstBlock, children.Sum(c => c.Blocks), level, children[0].Start, children.Sum(c => c.Count), id, text);

    private static void Replace(SortedDictionary<int, Part> parts, List<Part> children, Part group)
    {
        foreach (var child in children)
        {
            parts.Remove(child.FirstBlock);
        }

        parts[group.FirstBlock] = group;
    }

    // Groups merged in earlier requests, from level 2 up, so the history looks the same as last time.
    private int ReuseGroups(List<Block> blocks, SortedDictionary<int, Part> parts)
    {
        var reused = 0;
        for (var level = 2; GroupBlocks(level) <= blocks.Count; level++)
        {
            for (var index = 0; (index + 1) * GroupBlocks(level) <= blocks.Count; index++)
            {
                if (Children(parts, level, index) is { } children
                    && options.Store.Find(GroupId(level, children)) is { } known)
                {
                    Replace(parts, children, Group(level, children, known.Id, known.Summary));
                    reused++;
                }
            }
        }

        return reused;
    }

    private async Task<(int Tokens, int Merged)> MergeGroupsAsync(
        List<Block> blocks, SortedDictionary<int, Part> parts, int tokens, int target, IChatClient? summarizer,
        CancellationToken cancellationToken)
    {
        var merged = 0;
        for (var level = 2; tokens > target && GroupBlocks(level) <= blocks.Count; level++)
        {
            for (var index = 0; tokens > target && (index + 1) * GroupBlocks(level) <= blocks.Count; index++)
            {
                if (Children(parts, level, index) is not { } children)
                {
                    continue;
                }

                var id = GroupId(level, children);
                if (await TryMergeAsync(level, children, id, summarizer, cancellationToken).ConfigureAwait(false) is not { } entry)
                {
                    continue;
                }

                options.Store.Save(entry);
                var group = Group(level, children, id, entry.Summary);
                tokens -= children.Sum(c => Tokens(c.Text)) - Tokens(group.Text);
                Replace(parts, children, group);
                merged++;
            }
        }

        return (tokens, merged);
    }

    private async Task<CompressedResult?> TryMergeAsync(
        int level, List<Part> children, string id, IChatClient? summarizer, CancellationToken cancellationToken)
    {
        // Restoring a group gives the summaries it was made from, each with its own id, so the model can go down one
        // more level, to the messages themselves.
        var original = string.Join(MessageSeparator, children.Select(c => c.Text));
        var messages = children.Sum(c => c.Count);
        if (summarizer is null)
        {
            // Without a summarizer the group is a mechanical note, like the stubs it replaces. It costs nothing to
            // make and always fits, so the stubs never pile up past the limit.
            var note = string.Create(CultureInfo.InvariantCulture,
                $"[{id}] {messages} earlier messages compressed, in {children.Count} parts. {ContextTools.RestoreName} with id \"{id}\" gives the note of each part, with the id that gives its messages in full.");
            return Tokens(note) < children.Sum(c => Tokens(c.Text))
                ? new CompressedResult(id, GroupSourceName, original, note)
                : null;
        }

        string written;
        try
        {
            var chatOptions = options.MessageSummarizerOptions?.Clone() ?? new ChatOptions();
            chatOptions.Instructions = MergeInstructions;
            chatOptions.Tools = null;
            var response = await summarizer.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "The summaries to merge, oldest first:\n\n" + original)],
                chatOptions, cancellationToken).ConfigureAwait(false);
            written = response.Text.Trim();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The parts stay as they are. Nothing is lost, the history is only longer than the limit.
            options.Metrics.SummaryFailed();
            return null;
        }

        var summary = string.Create(CultureInfo.InvariantCulture,
            $"[{id}] Summary of {messages} earlier messages, in {children.Count} parts. {ContextTools.RestoreName} with id \"{id}\" gives the summary of each part, with the id that gives its messages in full.\n")
            + written;
        if (written.Length == 0 || Tokens(summary) >= children.Sum(c => Tokens(c.Text)))
        {
            options.Metrics.SummaryFailed();
            return null;
        }

        options.Metrics.Summarized();
        return new CompressedResult(id, GroupSourceName, original, summary);
    }

    // The oldest blocks not compressed yet whose expected saving covers the excess. Without a summarizer the saving
    // is exact and only one block is taken at a time, as the stub costs nothing to make.
    private List<int> NextBatch(
        List<Block> blocks, SortedDictionary<int, Part> parts, HashSet<int> tried, int excess, IChatClient? summarizer)
    {
        var covered = parts.Values.SelectMany(part => Enumerable.Range(part.FirstBlock, part.Blocks)).ToHashSet();
        var batch = new List<int>();
        var expected = 0.0;
        for (var i = 0; i < blocks.Count; i++)
        {
            if (covered.Contains(i) || !tried.Add(i))
            {
                continue;
            }

            batch.Add(i);
            expected += summarizer is null ? excess : Tokens(blocks[i].Text) * ExpectedSummarySaving;
            if (expected >= excess)
            {
                break;
            }
        }

        return batch;
    }

    private async Task<(CompressedResult Entry, int Saved)?[]> CompressAllAsync(
        List<Block> batch, int minimum, IChatClient? summarizer, CancellationToken cancellationToken)
    {
        if (summarizer is null)
        {
            return [.. batch.Select(block => TryCompress(block, minimum))];
        }

        using var gate = new SemaphoreSlim(options.MaxParallelSummaries);
        return await Task.WhenAll(batch.Select(async block =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await TrySummarizeAsync(summarizer, block, minimum, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
    }

    private async Task<(CompressedResult Entry, int Saved)?> TrySummarizeAsync(
        IChatClient summarizer, Block block, int minimum, CancellationToken cancellationToken)
    {
        var originalTokens = Tokens(block.Text);
        if (originalTokens < minimum)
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
            return TryCompress(block, minimum);
        }

        var summary = WrittenSummary(block, written);
        var saved = originalTokens - Tokens(summary);
        if (written.Length == 0 || saved <= 0)
        {
            options.Metrics.SummaryFailed();
            return TryCompress(block, minimum);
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

    internal List<Block> FindBlocks(IReadOnlyList<ChatMessage> history, bool lastResort = false)
    {
        var blocks = new List<Block>();
        var protectedFrom = Math.Max(0, history.Count - options.KeepRecentMessages);
        if (lastResort)
        {
            // Everything before the current turn, which starts at the user's last message (or is the last message,
            // when there is no user message). A turn longer than KeepRecentMessages has its older messages compressed
            // too, all but the user's message that opened it.
            protectedFrom = Math.Max(protectedFrom, CurrentTurn(history));
        }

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

        // The user's last message opens the current turn and is what the model is answering. It is never compressed,
        // even when the turn has grown longer than KeepRecentMessages.
        var currentTurn = CurrentTurn(history);
        for (var i = 0; i < protectedFrom; i++)
        {
            if (i == currentTurn || PlainText(history[i], lastResort) is not { } messageText)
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

        // What is left is the block still growing: the next messages may join it, so it is not ready. As a last
        // resort it is compressed too, even though it will change when the next messages join it.
        if (lastResort)
        {
            Close();
        }

        return blocks;
    }

    private static int CurrentTurn(IReadOnlyList<ChatMessage> history)
    {
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Role == ChatRole.User)
            {
                return i;
            }
        }

        return Math.Max(0, history.Count - 1);
    }

    private (CompressedResult Entry, int Saved)? TryCompress(Block block, int minimum)
    {
        var originalTokens = Tokens(block.Text);
        if (originalTokens < minimum)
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

    /// <summary>The history with every part (a block's summary, or a group's) in place of the messages it covers.</summary>
    private static List<ChatMessage> Build(IReadOnlyList<ChatMessage> history, SortedDictionary<int, Part> parts)
    {
        var byStart = parts.Values.ToDictionary(part => part.Start);
        var messages = new List<ChatMessage>(history.Count);
        for (var i = 0; i < history.Count; i++)
        {
            if (byStart.TryGetValue(i, out var part))
            {
                messages.Add(new ChatMessage(ChatRole.User, part.Text));
                i += part.Count - 1;
                continue;
            }

            messages.Add(history[i]);
        }

        return messages;
    }

    /// <summary>The text of a user or assistant message made only of text, or null if it is anything else.</summary>
    // As a last resort, a message with an image or a file counts too: the attachment becomes a mark in the text. It
    // cannot be restored, but the words around it can, and the model knows something was there.
    private static string? PlainText(ChatMessage message, bool lastResort)
    {
        if ((message.Role != ChatRole.User && message.Role != ChatRole.Assistant) || message.Contents.Count == 0
            || !message.Contents.All(content => content is TextContent || (lastResort && content is DataContent or UriContent)))
        {
            return null;
        }

        var text = string.Concat(message.Contents.Select(content => content switch
        {
            TextContent textContent => textContent.Text,
            DataContent data => $"[{data.MediaType} attachment, not kept]",
            UriContent uri => $"[{uri.MediaType} at {uri.Uri}]",
            _ => "",
        }));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string Label(ChatRole role) => role == ChatRole.User ? "user" : "assistant";

    private static string Id(string text) =>
        "ctx-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("messages\n" + text)))[..8];

    private int Tokens(string text) =>
        options.TokenCounter.CountTokens([new ChatMessage(ChatRole.User, text)]) - EstimatingTokenCounter.TokensPerMessage;
}
