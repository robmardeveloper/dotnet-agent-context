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
    public void Compact_UnderTheLimit_ChangesNothing()
    {
        var history = Chat(10);

        var result = new ConversationCompressor(Options()).Compact(history, null);

        Assert.Equal(0, result.NewlyCompressed);
        Assert.Equal(history, result.Messages);
    }

    [Fact]
    public void Compact_OverTheLimit_ReplacesOldBlocksAndKeepsTheRest()
    {
        var options = Options();
        var history = Chat(40);

        var result = new ConversationCompressor(options).Compact(history, null);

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
    public void Compact_KeepsTheFullTextInTheStoreAndCountsTheMessages()
    {
        var options = Options();

        var result = new ConversationCompressor(options).Compact(Chat(40), null);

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
    public void Compact_NextRequest_ReusesTheSameSummariesSoTheCachedStartDoesNotChange()
    {
        var options = Options();
        var compressor = new ConversationCompressor(options);
        var history = Chat(40);
        var first = compressor.Compact(history, null);

        history.Add(new ChatMessage(ChatRole.User, "One more question."));
        var second = compressor.Compact(history, null);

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
}
