using Microsoft.Extensions.AI;
using Xunit;

namespace DotnetAgentContext.Tests;

public class ConversationCompressorTests
{
    // About 1,000 characters, 250 tokens, per message.
    private static string Text(int i) => $"message {i:D3} " + new string('x', 1_000);

    private static ContextManagementOptions Options() => new()
    {
        CompressOldMessages = true,
        MaxContextTokens = 6_000,
        CompressInBlocksOf = 2_000,
        KeepRecentMessages = 4,
        MessageBlockCharacters = 4_000,
        MinToolResultTokens = 500,
        // Four characters per token from the start, so the sizes below are easy to follow.
        TokenCounter = new EstimatingTokenCounter(1),
    };

    /// <summary>A system message and then <paramref name="count"/> messages, user and assistant in turn.</summary>
    private static List<ChatMessage> Chat(int count)
    {
        var history = new List<ChatMessage> { new(ChatRole.System, "You are a helpful assistant.") };
        for (var i = 0; i < count; i++)
        {
            history.Add(new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, Text(i)));
        }

        return history;
    }

    private static bool IsSummary(ChatMessage message) => message.Text.StartsWith("[ctx-", StringComparison.Ordinal);

    [Fact]
    public async Task CompactLastResort_RecentMessagesOverTheLimit_CompressesThemButNotTheCurrentTurn()
    {
        // Every message is recent, so the usual pass cannot touch any of them.
        var options = Options();
        options.KeepRecentMessages = 100;
        var history = Chat(40);
        history.Add(new ChatMessage(ChatRole.User, "And the last question?"));
        var compressor = new ConversationCompressor(options);

        var usual = await compressor.CompactAsync(history, null, TestContext.Current.CancellationToken);
        var result = await compressor.CompactLastResortAsync(history, null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, usual.NewlyCompressed);
        Assert.True(usual.TokensAfter > options.MaxContextTokens);
        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        Assert.Same(history[^1], result.Messages[^1]);
        Assert.Equal(ChatRole.System, result.Messages[0].Role);
    }

    [Fact]
    public async Task CompactLastResort_BlocksBelowTheMinimumSize_AreCompressedToo()
    {
        // Every block is below the minimum size, which only keeps small blocks whole while there is room.
        var options = Options();
        options.KeepRecentMessages = 100;
        options.MinToolResultTokens = 1_000_000;
        var history = Chat(40);
        history.Add(new ChatMessage(ChatRole.User, "And the last question?"));

        var result = await new ConversationCompressor(options).CompactLastResortAsync(history, null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        Assert.Same(history[^1], result.Messages[^1]);
    }

    [Fact]
    public async Task CompactLastResort_TurnLongerThanTheRecentMessages_NeverCompressesTheUsersMessage()
    {
        // A long tool loop: the user's message is now far more than KeepRecentMessages back. The assistant's remarks
        // between the tool calls may go, the question it is working on may not.
        var options = Options();
        // Too small to reach, so everything that may be compressed is.
        options.MaxContextTokens = 500;
        var history = Chat(4);
        var question = new ChatMessage(ChatRole.User, "Fix the failing build. " + new string('q', 3_000));
        history.Add(question);
        for (var i = 1; i <= 12; i++)
        {
            history.Add(new ChatMessage(ChatRole.Assistant, $"Step {i}: " + new string('s', 600)));
            history.Add(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"call-{i}", "run_tests", new Dictionary<string, object?> { ["step"] = i })]));
            history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"call-{i}", "ok")]));
        }

        var result = await new ConversationCompressor(options).CompactLastResortAsync(
            history, null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(result.Messages, message => ReferenceEquals(message, question));
        Assert.True(result.NewlyCompressed > 0);
    }

    [Fact]
    public async Task CompactLastResort_WithoutWrittenSummaries_MakesStubsAndNeverCallsTheSummarizer()
    {
        var summarizer = new FakeSummarizer(FirstWords);
        var options = Options();
        options.KeepRecentMessages = 100;
        options.MessageSummarizer = summarizer;
        var history = Chat(40);
        history.Add(new ChatMessage(ChatRole.User, "And the last question?"));

        var result = await new ConversationCompressor(options).CompactLastResortAsync(
            history, null, writeSummaries: false, TestContext.Current.CancellationToken);

        Assert.Empty(summarizer.Requests);
        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        Assert.Contains(result.Messages, message => message.Text.Contains("earlier messages compressed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Compact_WithoutSummarizer_ManyStubsAreMergedSoTheHistoryFits()
    {
        // So many blocks that their stubs alone are over the limit: they are merged into notes of eight.
        var options = Options();
        options.MaxContextTokens = 3_000;
        options.CompressInBlocksOf = 500;
        var history = Chat(600);
        var compressor = new ConversationCompressor(options);

        var result = await compressor.CompactAsync(history, null, TestContext.Current.CancellationToken);

        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        var group = Assert.IsType<ChatMessage>(result.Messages.First(m => m.Text.Contains("in 8 parts", StringComparison.Ordinal)));
        var id = group.Text[1..group.Text.IndexOf(']', StringComparison.Ordinal)];
        // The note gives back the stubs it was made from, and each stub its messages.
        Assert.StartsWith("[ctx-", ContextTools.Restore(options, id), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compact_UnderTheLimit_ChangesNothing()
    {
        var history = Chat(10);

        var result = await new ConversationCompressor(Options()).CompactAsync(history, null, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.NewlyCompressed);
        Assert.Equal(history, result.Messages);
    }

    [Fact]
    public async Task Compact_OverTheLimit_ReplacesOldBlocksAndKeepsTheRest()
    {
        var options = Options();
        var history = Chat(40);

        var result = await new ConversationCompressor(options).CompactAsync(history, null, TestContext.Current.CancellationToken);

        Assert.True(result.TokensBefore > options.MaxContextTokens);
        Assert.True(result.TokensAfter <= options.MaxContextTokens - options.CompressInBlocksOf);
        Assert.Equal(result.NewlyCompressed, result.Messages.Count(IsSummary));
        // The system message stays first and the newest messages stay as they were.
        Assert.Equal(ChatRole.System, result.Messages[0].Role);
        Assert.Equal(history.TakeLast(options.KeepRecentMessages), result.Messages.TakeLast(options.KeepRecentMessages));
        // Summaries come first, then untouched messages: oldest first.
        var firstUntouched = result.Messages.Skip(1).TakeWhile(IsSummary).Count();
        Assert.Equal(result.NewlyCompressed, firstUntouched);
    }

    [Fact]
    public async Task Compact_KeepsTheFullTextInTheStoreAndCountsTheMessages()
    {
        var options = Options();

        var result = await new ConversationCompressor(options).CompactAsync(Chat(40), null, TestContext.Current.CancellationToken);

        var summary = result.Messages.First(IsSummary).Text;
        var stored = options.Store.All()[0];
        Assert.Equal(ConversationCompressor.SourceName, stored.ToolName);
        Assert.Equal(summary, stored.Summary);
        // 4,000 characters per block and about 1,020 per message: the block closes on its fourth message.
        Assert.StartsWith($"[{stored.Id}] 4 earlier messages compressed", summary, StringComparison.Ordinal);
        Assert.Contains("user: message 000", stored.Original, StringComparison.Ordinal);
        Assert.Contains("assistant: message 003", stored.Original, StringComparison.Ordinal);
        Assert.DoesNotContain("message 004", stored.Original, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compact_NextRequest_ReusesTheSameSummariesSoTheCachedStartDoesNotChange()
    {
        var options = Options();
        var compressor = new ConversationCompressor(options);
        var history = Chat(40);
        var first = await compressor.CompactAsync(history, null, TestContext.Current.CancellationToken);

        history.Add(new ChatMessage(ChatRole.User, "One more question."));
        var second = await compressor.CompactAsync(history, null, TestContext.Current.CancellationToken);

        Assert.Equal(first.NewlyCompressed, second.Reused);
        Assert.Equal(0, second.NewlyCompressed);
        var firstSummaries = first.Messages.Where(IsSummary).Select(m => m.Text);
        var secondSummaries = second.Messages.Where(IsSummary).Select(m => m.Text);
        Assert.Equal(firstSummaries, secondSummaries.Take(firstSummaries.Count()));
    }

    [Fact]
    public void FindBlocks_ToolMessagesAndTheBlockStillGrowingAreNotCompressed()
    {
        var options = Options();
        var history = Chat(6);
        history.Insert(3, new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "lookup")]));
        history.Insert(4, new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "found")]));
        history.AddRange(Chat(12).Skip(1));

        var blocks = new ConversationCompressor(options).FindBlocks(history);

        // The tool call and its result split the conversation: the block before them ends there.
        Assert.Equal(1, blocks[0].Start);
        Assert.Equal(2, blocks[0].Count);
        Assert.All(blocks, block => Assert.All(
            history.Skip(block.Start).Take(block.Count), message => Assert.NotEqual(ChatRole.Tool, message.Role)));
        // No block reaches into the protected messages, and the last one is complete.
        var last = blocks[^1];
        Assert.True(last.Start + last.Count <= history.Count - options.KeepRecentMessages);
        Assert.True(last.Text.Length >= options.MessageBlockCharacters);
    }

    [Fact]
    public async Task Client_WithCompressOldMessages_SendsTheCompressedConversationAndSearchFindsIt()
    {
        var options = Options();
        var fake = new FakeChatClient();
        var history = Chat(40);
        history[5] = new ChatMessage(ChatRole.Assistant, "Your sister's bicycle is blue. " + new string('x', 1_000));
        using var client = new ContextManagingChatClient(fake, options);

        await client.GetResponseAsync(history, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(fake.Received[0], IsSummary);
        Assert.Contains("bicycle is blue", ContextTools.Search(options, "sister bicycle"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_WithoutTheOption_LeavesConversationMessagesAlone()
    {
        var options = Options();
        options.CompressOldMessages = false;
        var fake = new FakeChatClient();
        var history = Chat(40);
        using var client = new ContextManagingChatClient(fake, options);

        await client.GetResponseAsync(history, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(history, fake.Received[0]);
    }
    /// <summary>A summarizer that answers with a fixed text and keeps what it was asked, or fails on demand.</summary>
    private sealed class FakeSummarizer(Func<string, string> answer) : IChatClient
    {
        private int running;

        public List<(string Text, ChatOptions? Options)> Requests { get; } = [];

        public int MostAtOnce { get; private set; }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var now = Interlocked.Increment(ref running);
            lock (Requests)
            {
                MostAtOnce = Math.Max(MostAtOnce, now);
                Requests.Add((messages.Last().Text, options));
            }

            await Task.Delay(20, cancellationToken);
            Interlocked.Decrement(ref running);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, answer(messages.Last().Text)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // The first words of the first message of the block, as a stand-in for a real summary.
    private static string FirstWords(string block) => "- the user said " + block.Split('\n')[2][..20];

    [Fact]
    public async Task Compact_WithASummarizer_ReplacesEachBlockWithItsSummaryAndKeepsTheOriginal()
    {
        var options = Options();
        var summarizer = new FakeSummarizer(FirstWords);
        options.MessageSummarizer = summarizer;
        options.MessageSummarizerOptions = new ChatOptions { ModelId = "small-model", MaxOutputTokens = 300 };

        var result = await new ConversationCompressor(options).CompactAsync(Chat(40), null, TestContext.Current.CancellationToken);

        Assert.True(result.NewlyCompressed > 0);
        Assert.True(result.TokensAfter <= options.MaxContextTokens - options.CompressInBlocksOf);
        var stored = options.Store.All()[0];
        var summary = result.Messages.First(IsSummary).Text;
        Assert.Equal(stored.Summary, summary);
        Assert.StartsWith($"[{stored.Id}] Summary of 4 earlier messages.", summary, StringComparison.Ordinal);
        Assert.EndsWith("- the user said user: message 000 xx", summary, StringComparison.Ordinal);
        Assert.Contains("assistant: message 003", stored.Original, StringComparison.Ordinal);
        // The caller's options are used, with the library's rules and no tools.
        var request = summarizer.Requests[0];
        Assert.Equal("small-model", request.Options!.ModelId);
        Assert.Equal(300, request.Options.MaxOutputTokens);
        Assert.Equal(ConversationCompressor.SummaryInstructions, request.Options.Instructions);
        Assert.Null(request.Options.Tools);
        Assert.Null(options.MessageSummarizerOptions.Instructions);
    }

    [Fact]
    public async Task Compact_WithASummarizer_SummarizesEachBlockOnceAndReusesItWordForWord()
    {
        var options = Options();
        var summarizer = new FakeSummarizer(FirstWords);
        options.MessageSummarizer = summarizer;
        var compressor = new ConversationCompressor(options);
        var history = Chat(40);
        var first = await compressor.CompactAsync(history, null, TestContext.Current.CancellationToken);
        var calls = summarizer.Requests.Count;

        history.Add(new ChatMessage(ChatRole.User, "One more question."));
        var second = await compressor.CompactAsync(history, null, TestContext.Current.CancellationToken);

        Assert.Equal(calls, summarizer.Requests.Count);
        Assert.Equal(first.NewlyCompressed, second.Reused);
        // The request starts with the same text as before, so the provider's prompt cache can be read.
        var firstTexts = first.Messages.Select(m => (m.Role, m.Text)).ToList();
        Assert.Equal(firstTexts, second.Messages.Select(m => (m.Role, m.Text)).Take(firstTexts.Count));
    }

    [Fact]
    public async Task Compact_WithASummarizer_SummarizesSeveralBlocksAtOnceAndKeepsTheirOrder()
    {
        var options = Options();
        options.MaxContextTokens = 3_000;
        options.CompressInBlocksOf = 500;
        options.MaxParallelSummaries = 3;
        var summarizer = new FakeSummarizer(FirstWords);
        options.MessageSummarizer = summarizer;

        var result = await new ConversationCompressor(options).CompactAsync(Chat(60), null, TestContext.Current.CancellationToken);

        Assert.True(summarizer.MostAtOnce > 1);
        Assert.True(summarizer.MostAtOnce <= 3);
        var summaries = result.Messages.Where(IsSummary).Select(m => m.Text).ToList();
        Assert.Equal(summaries.Count, result.NewlyCompressed);
        // Block n starts with message 4n, so its summary names that message, in order.
        for (var n = 0; n < summaries.Count; n++)
        {
            Assert.EndsWith($"message {4 * n:D3} xx", summaries[n], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Compact_SummarizerFailsOrAnswersNothing_TheBlockGetsTheStubAndTheChatGoesOn()
    {
        var options = Options();
        var asked = 0;
        options.MessageSummarizer = new FakeSummarizer(_ => Interlocked.Increment(ref asked) == 1
            ? throw new HttpRequestException("rate limited")
            : "");

        var result = await new ConversationCompressor(options).CompactAsync(Chat(40), null, TestContext.Current.CancellationToken);

        Assert.True(result.NewlyCompressed > 0);
        Assert.All(result.Messages.Where(IsSummary), m => Assert.Contains("earlier messages compressed", m.Text, StringComparison.Ordinal));
    }

    // Long summaries that do not fit even after every old block is summarized, and short merges marked with a word.
    private static string LongSummaryOrMerge(string request) =>
        request.StartsWith("The summaries to merge", StringComparison.Ordinal)
            ? "- groupword " + request.Split('\n')[2][..14]
            : FirstWords(request) + " " + new string('y', 600);

    private static ContextManagementOptions TightOptions(FakeSummarizer summarizer)
    {
        var options = Options();
        options.MaxContextTokens = 3_000;
        options.CompressInBlocksOf = 500;
        options.SummaryGroupSize = 4;
        options.MessageSummarizer = summarizer;
        return options;
    }

    [Fact]
    public async Task Compact_SummariesDoNotFit_MergesGroupsOfThemAndEachLevelCanBeRestored()
    {
        var summarizer = new FakeSummarizer(LongSummaryOrMerge);
        var options = TightOptions(summarizer);

        var result = await new ConversationCompressor(options).CompactAsync(Chat(200), null, TestContext.Current.CancellationToken);

        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        var groups = result.Messages.Where(m => m.Text.Contains(" parts. ", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(groups);
        // The first group stands for the first four blocks, sixteen messages, right after the system message.
        Assert.Same(groups[0], result.Messages[1]);
        Assert.Contains("Summary of 16 earlier messages, in 4 parts.", groups[0].Text, StringComparison.Ordinal);
        Assert.Contains("groupword", groups[0].Text, StringComparison.Ordinal);

        // Restoring the group gives the four summaries, each with its id, and those give the messages.
        var groupId = groups[0].Text[1..13];
        var parts = ContextTools.Restore(options, groupId);
        Assert.Equal(4, parts.Split("Summary of 4 earlier messages.").Length - 1);
        Assert.Contains("message 000", parts, StringComparison.Ordinal);
        Assert.Contains("message 012", parts, StringComparison.Ordinal);
        var blockId = parts[1..13];
        var messages = RestoreParts.All(options, blockId);
        Assert.Contains("user: message 000", messages, StringComparison.Ordinal);
        Assert.Contains("assistant: message 003", messages, StringComparison.Ordinal);

        // Search looks in the blocks, not in the merged groups, which only repeat them.
        Assert.StartsWith("No compressed result contains", ContextTools.Search(options, "groupword"), StringComparison.Ordinal);
        Assert.DoesNotContain(ConversationCompressor.GroupSourceName, ContextTools.Search(options, ""), StringComparison.Ordinal);
        Assert.Contains(summarizer.Requests, r => r.Options!.Instructions == ConversationCompressor.MergeInstructions);
    }

    [Fact]
    public async Task Compact_SummariesDoNotFit_NextRequestReusesTheGroupsWithoutCallingTheModel()
    {
        var summarizer = new FakeSummarizer(LongSummaryOrMerge);
        var options = TightOptions(summarizer);
        var compressor = new ConversationCompressor(options);
        var history = Chat(200);
        var first = await compressor.CompactAsync(history, null, TestContext.Current.CancellationToken);
        var calls = summarizer.Requests.Count;

        history.Add(new ChatMessage(ChatRole.User, "One more question."));
        var second = await compressor.CompactAsync(history, null, TestContext.Current.CancellationToken);

        Assert.Equal(calls, summarizer.Requests.Count);
        Assert.Equal(0, second.NewlyCompressed);
        var firstTexts = first.Messages.Select(m => (m.Role, m.Text)).ToList();
        Assert.Equal(firstTexts, second.Messages.Select(m => (m.Role, m.Text)).Take(firstTexts.Count));
    }

    [Fact]
    public async Task Compact_MergeFails_TheSummariesStayAndNothingIsLost()
    {
        var summarizer = new FakeSummarizer(request => request.StartsWith("The summaries to merge", StringComparison.Ordinal)
            ? throw new HttpRequestException("rate limited")
            : LongSummaryOrMerge(request));
        var options = TightOptions(summarizer);

        var result = await new ConversationCompressor(options).CompactAsync(Chat(200), null, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(result.Messages, m => m.Text.Contains(" parts. ", StringComparison.Ordinal));
        Assert.All(options.Store.All(), r => Assert.Equal(ConversationCompressor.SourceName, r.ToolName));
        Assert.True(result.Messages.Count(IsSummary) > 4);
    }

    [Fact]
    public void Options_GroupSizeBelowTwo_IsRejected()
    {
        var options = Options();
        options.SummaryGroupSize = 1;

        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }
}
