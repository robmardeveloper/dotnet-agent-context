using Microsoft.Extensions.AI;
using Xunit;

namespace DotnetAgentContext.Tests;

public class EstimatingTokenCounterTests
{
    private static readonly ChatMessage[] Conversation =
    [
        new(ChatRole.User, "Run the tests and fix the one that fails."),
        new(ChatRole.Assistant, [new FunctionCallContent("call-1", "run_tests", new Dictionary<string, object?> { ["filter"] = "Orders" })]),
        new(ChatRole.Tool, [new FunctionResultContent("call-1", new string('x', 4_000))]),
    ];

    [Fact]
    public void CountTokens_NoMessages_IsZero()
    {
        Assert.Equal(0, new EstimatingTokenCounter(1).CountTokens([]));
    }

    [Fact]
    public void CountTokens_Text_IsAboutFourCharactersPerTokenPlusTheMessageOverhead()
    {
        var tokens = new EstimatingTokenCounter(1).CountTokens([new ChatMessage(ChatRole.User, new string('a', 400))]);

        Assert.Equal(100 + EstimatingTokenCounter.TokensPerMessage, tokens);
    }

    [Fact]
    public void CountTokens_ToolResults_AreCounted()
    {
        var tokens = new EstimatingTokenCounter(1).CountTokens(Conversation);

        // The 4,000 character tool result alone is about 1,000 tokens.
        Assert.InRange(tokens, 1_000, 1_100);
    }

    [Fact]
    public void CountTokens_StructuredToolResult_IsCountedAsJson()
    {
        var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", new { Passed = 10, Failed = 2 })]);

        Assert.True(new EstimatingTokenCounter(1).CountTokens([result]) > EstimatingTokenCounter.TokensPerMessage);
    }

    [Fact]
    public void CountTokens_InstructionsAndTools_AreCounted()
    {
        var counter = new EstimatingTokenCounter(1);
        var options = new ChatOptions
        {
            Instructions = new string('i', 400),
            Tools = [AIFunctionFactory.Create((string filter) => "ok", "run_tests", "Runs the tests that match a filter.")],
        };

        var withoutOptions = counter.CountTokens(Conversation);
        var withOptions = counter.CountTokens(Conversation, options);

        Assert.True(withOptions - withoutOptions > 100 + EstimatingTokenCounter.TokensPerTool);
    }

    [Fact]
    public void Observe_FirstResponse_SetsTheCorrection()
    {
        var counter = new EstimatingTokenCounter(1);
        var raw = counter.CountTokens(Conversation);

        counter.Observe(Conversation, null, raw * 2);

        Assert.Equal(2, counter.Correction, 2);
        Assert.Equal(raw * 2, counter.CountTokens(Conversation));
    }

    [Fact]
    public void Observe_LowerResponse_PullsTheCorrectionDownSlowly()
    {
        var counter = new EstimatingTokenCounter(1);
        var raw = counter.CountTokens(Conversation);

        counter.Observe(Conversation, null, raw * 2);
        counter.Observe(Conversation, null, raw);

        Assert.Equal(1.8, counter.Correction, 2);
    }

    [Fact]
    public void Observe_HigherResponse_RaisesTheCorrectionAtOnce()
    {
        var counter = new EstimatingTokenCounter(1);
        var raw = counter.CountTokens(Conversation);

        counter.Observe(Conversation, null, raw);
        counter.Observe(Conversation, null, raw * 2);

        Assert.Equal(2, counter.Correction, 2);
    }

    [Fact]
    public void Observe_AbsurdUsage_IsClamped()
    {
        var counter = new EstimatingTokenCounter(1);

        counter.Observe(Conversation, null, 1_000_000_000);

        Assert.Equal(EstimatingTokenCounter.MaximumCorrection, counter.Correction);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Observe_NoUsage_ChangesNothing(long actual)
    {
        var counter = new EstimatingTokenCounter(1);

        counter.Observe(Conversation, null, actual);
        counter.Observe([], null, 500);

        Assert.Equal(1, counter.Correction);
    }

    [Fact]
    public void New_ByDefault_StartsFromTheSafeGuessUntilRealUsageArrives()
    {
        var counter = new EstimatingTokenCounter();
        Assert.Equal(EstimatingTokenCounter.DefaultInitialCorrection, counter.Correction);

        var message = new ChatMessage(ChatRole.User, new string('a', 4_000));
        counter.Observe([message], null, 1_004);

        Assert.Equal(1, counter.Correction, 2);
    }

    [Theory]
    [InlineData(0.4)]
    [InlineData(3.5)]
    public void New_InitialCorrectionOutOfRange_IsRejected(double initial) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new EstimatingTokenCounter(initial));

    [Fact]
    public void CountTokens_Image_CountsTheFixedFigureWhateverItsSize()
    {
        var counter = new EstimatingTokenCounter(1);
        ChatMessage[] withImage = [new(ChatRole.User, [new DataContent(new byte[10], "image/png"), new UriContent("https://example.com/a.jpg", "image/jpeg")])];
        ChatMessage[] withAudio = [new(ChatRole.User, [new DataContent(new byte[10_000], "audio/wav")])];

        Assert.Equal((2 * EstimatingTokenCounter.ImageTokens) + EstimatingTokenCounter.TokensPerMessage, counter.CountTokens(withImage));
        Assert.Equal(EstimatingTokenCounter.TokensPerMessage, counter.CountTokens(withAudio));
    }
}
