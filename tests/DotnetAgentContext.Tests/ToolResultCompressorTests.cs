using Microsoft.Extensions.AI;
using Xunit;

namespace DotnetAgentContext.Tests;

public class ToolResultCompressorTests
{
    // 80 lines of 50 characters: about 1,000 tokens per result.
    private static readonly string BigResult = string.Join("\n", Enumerable.Range(1, 80).Select(i => $"line {i:D3} ".PadRight(50, 'x')));

    private static ContextManagementOptions Options() => new()
    {
        MaxContextTokens = 4_000,
        CompressInBlocksOf = 1_000,
        KeepRecentToolResults = 1,
        MinToolResultTokens = 500,
    };

    /// <summary>A question followed by <paramref name="calls"/> tool calls, each with its own result message.</summary>
    private static List<ChatMessage> History(int calls, string? result = null)
    {
        var history = new List<ChatMessage> { new(ChatRole.User, "Why does the build fail?") };
        for (var i = 1; i <= calls; i++)
        {
            history.Add(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"call-{i}", "run_tests", new Dictionary<string, object?> { ["project"] = $"P{i}" })]));
            history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"call-{i}", result ?? BigResult)]));
        }

        return history;
    }

    private static List<string> ResultTexts(IReadOnlyList<ChatMessage> messages) =>
        [.. messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => (string)r.Result!)];

    [Fact]
    public void Compact_UnderTheLimit_ChangesNothing()
    {
        var history = History(2);

        var result = new ToolResultCompressor(Options()).Compact(history, null);

        Assert.Equal(0, result.NewlyCompressed);
        Assert.Equal(history, result.Messages);
    }

    [Fact]
    public void Compact_OverTheLimit_CompressesTheOldestFirstAndStopsBelowTheTarget()
    {
        var options = Options();
        var history = History(6);

        var result = new ToolResultCompressor(options).Compact(history, null);

        var texts = ResultTexts(result.Messages);
        var compressed = texts.Select(t => t != BigResult).ToList();
        Assert.True(result.TokensBefore > options.MaxContextTokens);
        Assert.True(result.TokensAfter <= options.MaxContextTokens - options.CompressInBlocksOf);
        Assert.Equal(result.NewlyCompressed, compressed.Count(c => c));
        // Compressed results come first, then the untouched ones: oldest first.
        Assert.Equal(compressed.OrderByDescending(c => c), compressed);
        // The last result is never touched.
        Assert.False(compressed[^1]);
    }

    [Fact]
    public void Compact_SummaryKeepsTheCallIdAndTheStoreKeepsTheOriginal()
    {
        var options = Options();

        var result = new ToolResultCompressor(options).Compact(History(6), null);

        var first = result.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().First();
        Assert.Equal("call-1", first.CallId);
        var summary = (string)first.Result!;
        Assert.Contains("run_tests", summary, StringComparison.Ordinal);
        Assert.Contains("line 001", summary, StringComparison.Ordinal);
        Assert.Contains("line 080", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("line 040", summary, StringComparison.Ordinal);

        var stored = Assert.Single(options.Store.All(), r => summary.StartsWith($"[{r.Id}]", StringComparison.Ordinal));
        Assert.Equal(BigResult, stored.Original);
        Assert.Equal(summary, stored.Summary);
        Assert.Equal("run_tests", stored.ToolName);
    }

    [Fact]
    public void Compact_TheSameHistoryTwice_GivesTheSameMessages()
    {
        var compressor = new ToolResultCompressor(Options());

        var first = compressor.Compact(History(6), null);
        var second = compressor.Compact(History(6), null);

        Assert.Equal(ResultTexts(first.Messages), ResultTexts(second.Messages));
        Assert.Equal(0, second.NewlyCompressed);
        Assert.Equal(first.NewlyCompressed, second.Reused);
    }

    [Fact]
    public void Compact_TheHistoryGrows_KeepsTheEarlierSummariesWordForWord()
    {
        var compressor = new ToolResultCompressor(Options());
        var before = ResultTexts(compressor.Compact(History(6), null).Messages);

        // One more tool call: the start of the conversation must not change, so the provider's cache still matches.
        var after = ResultTexts(compressor.Compact(History(7), null).Messages);

        Assert.Equal(before.Where(t => t != BigResult), after.Take(before.Count(t => t != BigResult)));
    }

    [Fact]
    public void Compact_SmallResults_AreLeftAlone()
    {
        var options = Options();
        options.MaxContextTokens = 200;
        options.CompressInBlocksOf = 100;

        var result = new ToolResultCompressor(options).Compact(History(10, "3 tests passed, 0 failed."), null);

        Assert.Equal(0, result.NewlyCompressed);
        Assert.Empty(options.Store.All());
    }

    [Fact]
    public void Compact_NeverChangesTheCallersHistory()
    {
        var history = History(6);
        var copy = history.ToList();

        new ToolResultCompressor(Options()).Compact(history, null);

        Assert.Equal(copy, history);
        Assert.All(ResultTexts(history), t => Assert.Equal(BigResult, t));
    }

    [Fact]
    public void Compact_ResultAsAJsonString_IsSummarisedLineByLine()
    {
        // This is how FunctionInvokingChatClient returns a tool's string.
        var history = History(6, null);
        for (var i = 2; i < history.Count; i += 2)
        {
            var original = (FunctionResultContent)history[i].Contents[0];
            history[i] = new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent(original.CallId, System.Text.Json.JsonSerializer.SerializeToElement(BigResult))]);
        }

        var result = new ToolResultCompressor(Options()).Compact(history, null);

        var summary = result.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().First().Result as string;
        Assert.Contains("line 080", summary, StringComparison.Ordinal);
        Assert.Contains("68 lines left out", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void IdFor_DependsOnTheCallIdAndTheText()
    {
        var a = ToolResultCompressor.IdFor(new FunctionResultContent("call-1", "text"));

        Assert.Equal(a, ToolResultCompressor.IdFor(new FunctionResultContent("call-1", "text")));
        Assert.NotEqual(a, ToolResultCompressor.IdFor(new FunctionResultContent("call-2", "text")));
        Assert.NotEqual(a, ToolResultCompressor.IdFor(new FunctionResultContent("call-1", "other")));
        Assert.Matches("^ctx-[0-9a-f]{8}$", a);
    }

    [Fact]
    public async Task Client_OverTheLimit_SendsTheCompressedHistoryToTheModel()
    {
        using var fake = new FakeChatClient();
        using var client = new ContextManagingChatClient(fake, Options());

        await client.GetResponseAsync(History(6), cancellationToken: TestContext.Current.CancellationToken);
        await client.GetStreamingResponseAsync(History(6), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(ResultTexts(fake.Received[0]), t => t != BigResult);
        Assert.Equal(ResultTexts(fake.Received[0]), ResultTexts(fake.Received[1]));
        Assert.NotEmpty(client.Store.All());
    }

    [Fact]
    public void Options_BlockAsBigAsTheLimit_AreRejected()
    {
        using var fake = new FakeChatClient();
        var options = new ContextManagementOptions { MaxContextTokens = 1_000, CompressInBlocksOf = 1_000 };

        Assert.Throws<ArgumentOutOfRangeException>(() => new ContextManagingChatClient(fake, options));
    }

    /// <summary>The agent writes files: each call carries a long content argument and gets a short result back.</summary>
    private static List<ChatMessage> WritingHistory(int calls)
    {
        var history = new List<ChatMessage> { new(ChatRole.User, "Add the feature.") };
        for (var i = 1; i <= calls; i++)
        {
            history.Add(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"call-{i}", "write_file", new Dictionary<string, object?> { ["path"] = $"src/File{i}.cs", ["content"] = BigResult })]));
            history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"call-{i}", "Written.")]));
        }

        return history;
    }

    private static List<FunctionCallContent> Calls(IReadOnlyList<ChatMessage> messages) =>
        [.. messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()];

    private static string Argument(FunctionCallContent call, string name) => call.Arguments![name] switch
    {
        string text => text,
        System.Text.Json.JsonElement json => json.GetString()!,
        var other => other!.ToString()!,
    };

    [Fact]
    public void Compact_LongArgumentsOfOldCalls_AreCompressedAndTheShortOnesKept()
    {
        var options = Options();
        var history = WritingHistory(6);

        var result = new ToolResultCompressor(options).Compact(history, null);

        var calls = Calls(result.Messages);
        Assert.True(result.NewlyCompressed > 0);
        Assert.True(result.TokensAfter <= options.MaxContextTokens - options.CompressInBlocksOf);
        var first = calls[0];
        Assert.Equal("call-1", first.CallId);
        Assert.Equal("write_file", first.Name);
        Assert.Equal("src/File1.cs", Argument(first, "path"));
        Assert.StartsWith("[ctx-", Argument(first, "content"), StringComparison.Ordinal);
        Assert.Contains("line 001", Argument(first, "content"), StringComparison.Ordinal);
        // The last call is never touched, and the caller's history is not changed.
        Assert.Equal(BigResult, Argument(calls[^1], "content"));
        Assert.Equal(BigResult, Argument(Calls(history)[0], "content"));
    }

    [Fact]
    public void Compact_CompressedArguments_CanBeRestoredAsPlainText()
    {
        var options = Options();

        var result = new ToolResultCompressor(options).Compact(WritingHistory(6), null);

        var content = Argument(Calls(result.Messages)[0], "content");
        var id = content[1..content.IndexOf(']', StringComparison.Ordinal)];
        var restored = ContextTools.Restore(options, id);
        Assert.Contains("--- path ---\nsrc/File1.cs", restored, StringComparison.Ordinal);
        Assert.Contains("--- content ---\n" + BigResult, restored, StringComparison.Ordinal);
        Assert.Contains($"[{id}] line 5:", ContextTools.Search(options, "line 002"), StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_CompressedArguments_AreTheSameOnTheNextRequest()
    {
        var compressor = new ToolResultCompressor(Options());
        static List<string> Contents(Compaction c) => [.. Calls(c.Messages).Select(call => Argument(call, "content"))];

        var first = Contents(compressor.Compact(WritingHistory(6), null));
        var second = compressor.Compact(WritingHistory(7), null);

        var compressedBefore = first.Where(t => t != BigResult).ToList();
        Assert.NotEmpty(compressedBefore);
        Assert.Equal(compressedBefore, Contents(second).Take(compressedBefore.Count));
        Assert.True(second.Reused >= compressedBefore.Count);
    }

    /// <summary>A question and one round where the model asked for <paramref name="calls"/> tools at once.</summary>
    private static List<ChatMessage> ParallelHistory(int calls, string? result = null)
    {
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "How many items did I replace?"),
            new(ChatRole.Assistant, [.. Enumerable.Range(1, calls).Select(i =>
                (AIContent)new FunctionCallContent($"call-{i}", "context_search", new Dictionary<string, object?> { ["query"] = $"q{i}" }))]),
        };
        history.AddRange(Enumerable.Range(1, calls).Select(i =>
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"call-{i}", result ?? BigResult)])));
        return history;
    }

    [Fact]
    public void Compact_ManyResultsFromOneRound_AreAllKeptAndStayOverTheLimit()
    {
        // Why CompactRecent exists: the results of one round are all recent, so Compact keeps every one of them.
        var options = Options();

        var result = new ToolResultCompressor(options).Compact(ParallelHistory(6), null);

        Assert.Equal(0, result.NewlyCompressed);
        Assert.True(result.TokensAfter > options.MaxContextTokens);
    }

    [Fact]
    public void CompactRecent_ManyResultsFromOneRound_FitsAndKeepsTheNewestWhole()
    {
        var options = Options();
        var compressor = new ToolResultCompressor(options);
        var history = ParallelHistory(6);

        var result = compressor.CompactRecent(compressor.Compact(history, null).Messages, null);

        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        Assert.Equal(options.TokenCounter.CountTokens(result.Messages), result.TokensAfter);
        var texts = ResultTexts(result.Messages);
        Assert.Equal(BigResult, texts[^1]);
        // Oldest first: the compressed ones come before the whole ones.
        var compressed = texts.Select(t => t != BigResult).ToList();
        Assert.Equal(result.NewlyCompressed, compressed.Count(c => c));
        Assert.Equal(compressed.OrderByDescending(c => c), compressed);
        // Nothing is lost: each compressed result can be restored in full.
        var summary = texts[0];
        Assert.Equal(BigResult, ContextTools.Restore(options, summary[1..summary.IndexOf(']', StringComparison.Ordinal)]));
        // The caller's history is not changed.
        Assert.All(ResultTexts(history), t => Assert.Equal(BigResult, t));
    }

    [Fact]
    public void CompactRecent_UnderTheLimit_ChangesNothing()
    {
        var history = ParallelHistory(2);

        var result = new ToolResultCompressor(Options()).CompactRecent(history, null);

        Assert.Equal(0, result.NewlyCompressed);
        Assert.Equal(history, result.Messages);
    }

    [Fact]
    public void CompactRecent_NewestResultAloneOverTheLimit_StaysWhole()
    {
        // The one case left over the limit: the result the model has just received is bigger than the limit itself.
        var huge = string.Join("\n", Enumerable.Repeat(BigResult, 6));
        var history = ParallelHistory(1, huge);

        var result = new ToolResultCompressor(Options()).CompactRecent(history, null);

        Assert.Equal(0, result.NewlyCompressed);
        Assert.Equal(huge, Assert.Single(ResultTexts(result.Messages)));
    }
}
