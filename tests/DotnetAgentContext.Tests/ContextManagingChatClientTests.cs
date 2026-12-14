using Microsoft.Extensions.AI;
using Xunit;

namespace DotnetAgentContext.Tests;

public class ContextManagingChatClientTests
{
    private static readonly ChatMessage[] History = [new(ChatRole.User, new string('a', 400))];

    [Fact]
    public async Task GetResponseAsync_ReportedUsage_CalibratesTheCounter()
    {
        using var fake = new FakeChatClient { InputTokens = _ => 208 };
        var counter = new EstimatingTokenCounter(1);
        using var client = new ContextManagingChatClient(fake, new ContextManagementOptions { TokenCounter = counter, InjectTools = false });

        await client.GetResponseAsync(History, cancellationToken: TestContext.Current.CancellationToken);

        // The raw estimate is 104 tokens and the provider said 208.
        Assert.Equal(2, counter.Correction, 2);
        Assert.Equal(208, client.TokenCounter.CountTokens(History));
    }

    [Fact]
    public async Task GetStreamingResponseAsync_UsageInTheLastUpdate_CalibratesTheCounter()
    {
        using var fake = new FakeChatClient { InputTokens = _ => 208 };
        var counter = new EstimatingTokenCounter(1);
        using var client = new ContextManagingChatClient(fake, new ContextManagementOptions { TokenCounter = counter, InjectTools = false });

        var updates = await client.GetStreamingResponseAsync(History, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal("done", updates.ToChatResponse().Text);
        Assert.Equal(2, counter.Correction, 2);
    }

    [Fact]
    public async Task GetResponseAsync_NoUsage_LeavesTheCounterAlone()
    {
        using var fake = new FakeChatClient();
        var counter = new EstimatingTokenCounter(1);
        using var client = new ContextManagingChatClient(fake, new ContextManagementOptions { TokenCounter = counter, InjectTools = false });

        await client.GetResponseAsync(History, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, counter.Correction);
    }

    [Fact]
    public async Task GetResponseAsync_PassesTheHistoryAndOptionsThroughUnchanged()
    {
        using var fake = new FakeChatClient();
        using var client = new ContextManagingChatClient(fake, new ContextManagementOptions { InjectTools = false });
        var options = new ChatOptions { Instructions = "Be brief." };

        var response = await client.GetResponseAsync(History, options, TestContext.Current.CancellationToken);

        Assert.Equal("done", response.Text);
        Assert.Equal(History, Assert.Single(fake.Received));
        Assert.Same(options, Assert.Single(fake.ReceivedOptions));
    }

    [Fact]
    public async Task GetResponseAsync_LazyHistory_IsReadOnlyOnce()
    {
        using var fake = new FakeChatClient { InputTokens = _ => 50 };
        using var client = new ContextManagingChatClient(fake);
        var reads = 0;

        IEnumerable<ChatMessage> Lazy()
        {
            reads++;
            yield return new ChatMessage(ChatRole.User, "hello");
        }

        await client.GetResponseAsync(Lazy(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task UseContextManagement_AfterFunctionInvocation_SeesEveryRoundTripOfTheToolLoop()
    {
        // The fake model calls the tool once, then answers.
        using var fake = new FakeChatClient
        {
            InputTokens = history => history.Count * 100,
            Reply = history => history.Any(message => message.Role == ChatRole.Tool)
                ? new ChatMessage(ChatRole.Assistant, "fixed")
                : new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "run_tests")]),
        };
        var counter = new RecordingTokenCounter();
        using var client = new ChatClientBuilder(fake)
            .UseFunctionInvocation()
            .UseContextManagement(options => options.TokenCounter = counter)
            .Build();
        var chatOptions = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "1 test failed", "run_tests")] };

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Fix the failing test.")], chatOptions, TestContext.Current.CancellationToken);

        Assert.Equal("fixed", response.Text);
        // Two calls to the model: the first one and the one after the tool result. Both were measured.
        Assert.Equal([1, 3], counter.ObservedHistoryLengths);
    }

    private sealed class RecordingTokenCounter : ITokenCounter
    {
        public List<int> ObservedHistoryLengths { get; } = [];

        public int CountTokens(IEnumerable<ChatMessage> messages, ChatOptions? options = null) => 0;

        public void Observe(IEnumerable<ChatMessage> messages, ChatOptions? options, long actualInputTokens) =>
            ObservedHistoryLengths.Add(messages.Count());
    }
}
