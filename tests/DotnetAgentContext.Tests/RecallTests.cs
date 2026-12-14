using Microsoft.Extensions.AI;
using Xunit;

namespace DotnetAgentContext.Tests;

public class RecallTests
{
    private static ContextManagementOptions Options(int recallLines = 5) => new()
    {
        CompressOldMessages = true,
        MaxContextTokens = 6_000,
        CompressInBlocksOf = 2_000,
        KeepRecentMessages = 4,
        MessageBlockCharacters = 4_000,
        RecallLines = recallLines,
        InjectTools = false,
        TokenCounter = new EstimatingTokenCounter(1),
    };

    // 40 messages of about 1,000 characters, so the oldest are compressed, and then the question.
    // Message 2 holds the fact, long gone from the context by the time it is asked about.
    private static List<ChatMessage> Chat(string question)
    {
        var history = new List<ChatMessage>();
        for (var i = 0; i < 40; i++)
        {
            var text = i == 2 ? "I keep my blue bicycle in the garage of my sister." : $"message {i:D3}";
            history.Add(new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, text + "\n" + new string('x', 1_000)));
        }

        history.Add(new ChatMessage(ChatRole.User, question));
        return history;
    }

    private static async Task<ChatMessage> SentQuestionAsync(ContextManagementOptions options, List<ChatMessage> history)
    {
        var fake = new FakeChatClient();
        using var client = new ContextManagingChatClient(fake, options);
        await client.GetResponseAsync(history, cancellationToken: TestContext.Current.CancellationToken);
        return Assert.Single(fake.Received)[^1];
    }

    [Fact]
    public async Task On_AddsTheMatchingLinesWithTheirIdToTheLastUserMessage()
    {
        var options = Options();
        var history = Chat("Where do I keep my bicycle?");

        var sent = await SentQuestionAsync(options, history);

        Assert.StartsWith("Where do I keep my bicycle?", sent.Text, StringComparison.Ordinal);
        Assert.Contains(Recall.Heading, sent.Text, StringComparison.Ordinal);
        var block = options.Store.All().Single(r => r.Original.Contains("bicycle", StringComparison.Ordinal));
        Assert.Contains($"[{block.Id}] line", sent.Text, StringComparison.Ordinal);
        Assert.Contains("blue bicycle in the garage", sent.Text, StringComparison.Ordinal);
        // The caller's history is not changed.
        Assert.Equal("Where do I keep my bicycle?", history[^1].Text);
    }

    [Fact]
    public async Task Off_ByDefault_LeavesTheMessageAlone()
    {
        var options = Options(recallLines: 0);
        Assert.Equal(0, new ContextManagementOptions().RecallLines);

        var sent = await SentQuestionAsync(options, Chat("Where do I keep my bicycle?"));

        Assert.Equal("Where do I keep my bicycle?", sent.Text);
    }

    [Fact]
    public async Task NothingCompressed_LeavesTheMessageAlone()
    {
        var history = new List<ChatMessage> { new(ChatRole.User, "I keep my bicycle in the garage."), new(ChatRole.User, "Where is my bicycle?") };

        var sent = await SentQuestionAsync(Options(), history);

        Assert.Equal("Where is my bicycle?", sent.Text);
    }

    [Fact]
    public async Task NoMatch_LeavesTheMessageAlone()
    {
        var sent = await SentQuestionAsync(Options(), Chat("Which zebra?"));

        Assert.Equal("Which zebra?", sent.Text);
    }

    [Fact]
    public async Task AddsAtMostRecallLines()
    {
        // Every old message has "message" in it, so there are many more matching lines than allowed.
        var sent = await SentQuestionAsync(Options(recallLines: 3), Chat("Show the message"));

        Assert.Equal(3, sent.Text.Split('\n').Count(line => line.StartsWith("[ctx-", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DropsLinesThatWouldGoOverTheLimit()
    {
        var options = Options(recallLines: 20);
        var fake = new FakeChatClient();
        using var client = new ContextManagingChatClient(fake, options);

        await client.GetResponseAsync(Chat("Show the message"), cancellationToken: TestContext.Current.CancellationToken);

        var sent = Assert.Single(fake.Received);
        Assert.True(options.TokenCounter.CountTokens(sent) <= options.MaxContextTokens);
    }

    [Fact]
    public async Task ToolRoundsOfTheSameTurn_SendTheSameLines()
    {
        var options = Options();
        var history = Chat("Where do I keep my bicycle?");
        var first = await SentQuestionAsync(options, history);

        history.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "lookup")]));
        history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "nothing")]));
        var fake = new FakeChatClient();
        using var client = new ContextManagingChatClient(fake, options);
        await client.GetResponseAsync(history, cancellationToken: TestContext.Current.CancellationToken);

        var question = Assert.Single(fake.Received)[^3];
        Assert.Equal(first.Text, question.Text);
    }

    [Theory]
    [InlineData("[Today is 2023/05/20 (Sat) 03:41]\nWhere is my bike?", "Today is Sat Where is my bike")]
    [InlineData("Is the 3rd item 42?", "Is the 3rd item")]
    [InlineData("2023/05/20 03:41", "")]
    public void Query_LeavesOutNumbersOnTheirOwn(string message, string query) => Assert.Equal(query, Recall.Query(message));

    [Fact]
    public async Task OnlyNumbers_LeavesTheMessageAlone()
    {
        var sent = await SentQuestionAsync(Options(), Chat("2023/05/20 03:41"));

        Assert.Equal("2023/05/20 03:41", sent.Text);
    }

    [Fact]
    public void NegativeRecallLines_AreRejected()
    {
        var options = Options(recallLines: -1);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ContextManagingChatClient(new FakeChatClient(), options));
    }
}
