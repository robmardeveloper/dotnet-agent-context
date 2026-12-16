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

    [Fact]
    public async Task GetResponseAsync_ModelAsksForManyToolsAtOnce_EveryRequestStaysWithinTheLimit()
    {
        // The case that went over the limit in the benchmark, at its size: the model asks for 25 searches at once, twice,
        // and every result is 20 lines of 240 characters. All the results of a round are recent, so before the fix
        // none of the second round could be compressed.
        var lines = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"[ctx-0000] line {i}: ".PadRight(240, 'x')));
        static ChatMessage Round(string prefix) => new(ChatRole.Assistant, [.. Enumerable.Range(1, 25).Select(i =>
            (AIContent)new FunctionCallContent($"{prefix}-{i}", "search_notes", new Dictionary<string, object?> { ["query"] = $"{prefix} {i}" }))]);
        using var fake = new FakeChatClient
        {
            Reply = history => history.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Count() switch
            {
                0 => Round("a"),
                25 => Round("b"),
                _ => new ChatMessage(ChatRole.Assistant, "done"),
            },
        };
        var settings = new ContextManagementOptions { MaxContextTokens = 48_000 };
        using var client = new ChatClientBuilder(fake)
            .UseFunctionInvocation(configure: invoking => invoking.AllowConcurrentInvocation = true)
            .UseContextManagement(settings)
            .Build();
        var chatOptions = new ChatOptions { Tools = [AIFunctionFactory.Create((string query) => lines, "search_notes")] };

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "How many kitchen items did I replace?")], chatOptions, TestContext.Current.CancellationToken);

        Assert.Equal("done", response.Text);
        Assert.Equal(3, fake.Received.Count);
        for (var i = 0; i < fake.Received.Count; i++)
        {
            var tokens = settings.TokenCounter.CountTokens(fake.Received[i], fake.ReceivedOptions[i]);
            Assert.True(tokens <= settings.MaxContextTokens, $"Request {i + 1}: {tokens} tokens, limit {settings.MaxContextTokens}.");
        }

        // The last request fits because results of the second round were compressed too. The newest one stays whole.
        var last = fake.Received[^1].SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToList();
        Assert.Contains(last, result => result.CallId.StartsWith("b-", StringComparison.Ordinal) && !Text(result).StartsWith("[ctx-0000]", StringComparison.Ordinal));
        Assert.Equal(lines, Text(last[^1]));
    }

    private static string Text(FunctionResultContent result) => ToolResultCompressor.Text(result);

    private sealed class RecordingTokenCounter : ITokenCounter
    {
        public List<int> ObservedHistoryLengths { get; } = [];

        public int CountTokens(IEnumerable<ChatMessage> messages, ChatOptions? options = null) => 0;

        public void Observe(IEnumerable<ChatMessage> messages, ChatOptions? options, long actualInputTokens) =>
            ObservedHistoryLengths.Add(messages.Count());
    }

    [Fact]
    public void Constructor_ToolLoopInsideTheContextClient_ThrowsAndSaysWhatToChange()
    {
        using var fake = new FakeChatClient();
        using var loop = new FunctionInvokingChatClient(fake);

        var error = Assert.Throws<ArgumentException>(() => new ContextManagingChatClient(loop));

        Assert.Equal("innerClient", error.ParamName);
        Assert.Contains("UseFunctionInvocation before UseContextManagement", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Builder_ToolLoopOutsideTheContextClient_IsAccepted()
    {
        using var fake = new FakeChatClient();

        using var client = new ChatClientBuilder(fake).UseFunctionInvocation().UseContextManagement().Build();

        Assert.NotNull(client.GetService<ContextManagingChatClient>());
    }

    private static ChatMessage[] TooBigToCompress => [new(ChatRole.User, new string('a', 40_000))];

    [Fact]
    public async Task GetResponseAsync_OverTheLimitWithNothingLeftToCompress_IsSentAndCounted()
    {
        var options = new ContextManagementOptions { MaxContextTokens = 4_000, CompressInBlocksOf = 1_000, InjectTools = false };
        var totals = ListenToOverLimit(options.Metrics);
        using var fake = new FakeChatClient { InputTokens = _ => 12_000 };
        using var client = new ContextManagingChatClient(fake, options);

        await client.GetResponseAsync(TooBigToCompress, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(fake.Received);
        Assert.Equal(1, totals.GetValueOrDefault("estimate"));
        Assert.Equal(1, totals.GetValueOrDefault("reported"));
    }

    [Fact]
    public async Task GetResponseAsync_OverTheLimitAndAskedToThrow_ThrowsWithTheFiguresAndSendsNothing()
    {
        var options = new ContextManagementOptions { MaxContextTokens = 4_000, CompressInBlocksOf = 1_000, InjectTools = false, ThrowWhenOverLimit = true };
        using var fake = new FakeChatClient();
        using var client = new ContextManagingChatClient(fake, options);

        var error = await Assert.ThrowsAsync<ContextLimitExceededException>(() =>
            client.GetResponseAsync(TooBigToCompress, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(fake.Received);
        Assert.Equal(4_000, error.Limit);
        Assert.Equal(options.TokenCounter.CountTokens(TooBigToCompress), error.Tokens);
    }

    [Fact]
    public async Task GetResponseAsync_WithinTheLimit_IsNotCountedAsOver()
    {
        var options = new ContextManagementOptions { InjectTools = false, ThrowWhenOverLimit = true };
        var totals = ListenToOverLimit(options.Metrics);
        using var fake = new FakeChatClient { InputTokens = _ => 100 };
        using var client = new ContextManagingChatClient(fake, options);

        await client.GetResponseAsync(History, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(totals);
    }

    [Fact]
    public async Task GetResponseAsync_LongRecentConversation_FitsByCompressingRecentMessages()
    {
        // KeepRecentMessages covers the whole conversation, so only the last resort can make it fit.
        var options = new ContextManagementOptions
        {
            MaxContextTokens = 6_000,
            CompressInBlocksOf = 2_000,
            CompressOldMessages = true,
            KeepRecentMessages = 100,
            MessageBlockCharacters = 4_000,
            InjectTools = false,
            ThrowWhenOverLimit = true,
        };
        var history = Enumerable.Range(0, 40)
            .Select(i => new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"message {i} " + new string('x', 1_000)))
            .Append(new ChatMessage(ChatRole.User, "And now?"))
            .ToList();
        using var fake = new FakeChatClient();
        using var client = new ContextManagingChatClient(fake, options);

        await client.GetResponseAsync(history, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(options.TokenCounter.CountTokens(fake.Received[0]) <= options.MaxContextTokens);
        Assert.Equal("And now?", fake.Received[0][^1].Text);
    }

    private static Dictionary<string, long> ListenToOverLimit(ContextMetrics metrics)
    {
        var totals = new Dictionary<string, long>();
        var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == metrics.Meter && instrument.Name == "context.over_limit")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "source")
                {
                    var source = (string)tag.Value!;
                    totals[source] = totals.GetValueOrDefault(source) + value;
                }
            }
        });
        listener.Start();
        return totals;
    }
}
