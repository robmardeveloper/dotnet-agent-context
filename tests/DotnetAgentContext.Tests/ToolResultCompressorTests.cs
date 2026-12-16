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
        var restored = RestoreParts.All(options, id);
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
        Assert.Equal(BigResult, RestoreParts.All(options, summary[1..summary.IndexOf(']', StringComparison.Ordinal)]));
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
    public void CompactRecent_NewestResultAloneOverTheLimit_IsCompressedAndCanBeReadInParts()
    {
        // The result the model has just received is bigger than the limit itself. It is compressed too, and the model
        // reads it back in parts with context_restore.
        var options = Options();
        var huge = string.Join("\n", Enumerable.Repeat(BigResult, 6));
        var history = ParallelHistory(1, huge);

        var result = new ToolResultCompressor(options).CompactRecent(history, null);

        Assert.Equal(1, result.NewlyCompressed);
        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        var summary = Assert.Single(ResultTexts(result.Messages));
        Assert.Equal(huge, options.Store.Find(summary[1..summary.IndexOf(']', StringComparison.Ordinal)])!.Original);
    }

    [Fact]
    public void CompactRecent_WithoutTheNewest_LeavesTheNewestWhole()
    {
        var huge = string.Join("\n", Enumerable.Repeat(BigResult, 6));

        var result = new ToolResultCompressor(Options()).CompactRecent(ParallelHistory(1, huge), null, includeNewest: false);

        Assert.Equal(0, result.NewlyCompressed);
        Assert.Equal(huge, Assert.Single(ResultTexts(result.Messages)));
    }

    [Fact]
    public void CompactRecent_NewestIsAPartReadBackWithRestore_StaysWhole()
    {
        // Compressing it again would send the model in a loop: restore, compressed, restore again.
        var huge = string.Join("\n", Enumerable.Repeat(BigResult, 6));
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "What did the log say?"),
            new(ChatRole.Assistant, [new FunctionCallContent("call-1", ContextTools.RestoreName, new Dictionary<string, object?> { ["id"] = "ctx-00000001" })]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", huge)]),
        };

        var result = new ToolResultCompressor(Options()).CompactRecent(history, null);

        Assert.Equal(0, result.NewlyCompressed);
        Assert.Equal(huge, Assert.Single(ResultTexts(result.Messages)));
    }

    // 400 characters: below the minimum size, so only the last step can make it smaller.
    private static readonly string SmallResult = string.Join("\n", Enumerable.Range(1, 8).Select(i => $"row {i} ".PadRight(49, 'y')));

    [Fact]
    public void CompactToNotes_ResultsOfTheCurrentRound_BecomeOneLineAndTheNewestStaysWhole()
    {
        var options = Options();
        options.MaxContextTokens = 2_000;
        options.CompressInBlocksOf = 500;
        var history = ParallelHistory(20, SmallResult);

        var result = new ToolResultCompressor(options).CompactToNotes(history, null);

        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        var texts = ResultTexts(result.Messages);
        Assert.Equal(20, texts.Count);
        Assert.Equal(SmallResult, texts[^1]);
        var note = texts[0];
        Assert.DoesNotContain('\n', note);
        Assert.Contains("taken out to make room", note, StringComparison.Ordinal);
        Assert.Equal(SmallResult, ContextTools.Restore(options, note[1..note.IndexOf(']', StringComparison.Ordinal)]));
    }

    [Fact]
    public void CompactToNotes_RoundFromAnEarlierTurn_IsTakenOutAndCanBeRestored()
    {
        // The round was answered in an earlier turn, so even its newest result can go. A long new question leaves no
        // room for the round, not even as one line per result.
        var options = Options();
        options.MaxContextTokens = 4_000;
        var history = ParallelHistory(20, SmallResult);
        history.Add(new ChatMessage(ChatRole.Assistant, "You replaced 20 items."));
        history.Add(new ChatMessage(ChatRole.User, new string('q', 8_000)));

        var result = new ToolResultCompressor(options).CompactToNotes(history, null);

        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        Assert.Empty(ResultTexts(result.Messages));
        var note = Assert.Single(result.Messages, m => m.Text.StartsWith("[Earlier tool work", StringComparison.Ordinal));
        Assert.Contains("20 calls", note.Text, StringComparison.Ordinal);
        var id = note.Text[(note.Text.LastIndexOf("ctx-", StringComparison.Ordinal))..][..12];
        Assert.Equal(SmallResult, ContextTools.Restore(options, id));
        Assert.Same(history[^1], result.Messages[^1]);
    }

    [Fact]
    public void CompactToNotes_CallsWithSmallArguments_KeepTheirArgumentsInTheStore()
    {
        // Each argument is below the minimum size, so it was never stored. Taking the round out must not lose it.
        var options = Options();
        var calls = Enumerable.Range(1, 20).Select(i => $"content of file {i:D2} " + new string('c', 560)).ToList();
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "Write the files."),
            new(ChatRole.Assistant, [.. calls.Select((content, i) => (AIContent)new FunctionCallContent(
                $"call-{i}", "write_file", new Dictionary<string, object?> { ["path"] = $"f{i}.txt", ["content"] = content }))]),
        };
        history.AddRange(calls.Select((_, i) => new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"call-{i}", "ok")])));
        history.Add(new ChatMessage(ChatRole.Assistant, "Done."));
        history.Add(new ChatMessage(ChatRole.User, new string('q', 8_000)));

        var result = new ToolResultCompressor(options).CompactToNotes(history, null);

        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        var note = Assert.Single(result.Messages, m => m.Text.StartsWith("[Earlier tool work", StringComparison.Ordinal)).Text;
        var marker = "with id \"";
        var at = note.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var restored = RestoreParts.All(options, note[at..note.IndexOf('"', at)]);
        Assert.All(calls, content => Assert.Contains(content, restored, StringComparison.Ordinal));
    }

    [Fact]
    public void CompactToNotes_SearchResults_PointToThemselvesNotToTheirFirstHit()
    {
        // The answer of context_search starts with the id of its first hit. Its note must give back the answer.
        var options = Options();
        options.MaxContextTokens = 1_500;
        options.Store.Save(new CompressedResult("ctx-00000001", "read_file", "the file", "[ctx-00000001] summary"));
        var answer = string.Join('\n', Enumerable.Range(1, 8).Select(i => $"[ctx-00000001] line {i}: " + new string('h', 40)));
        var history = ParallelHistory(20, answer);

        var result = new ToolResultCompressor(options).CompactToNotes(history, null);

        Assert.True(result.TokensAfter <= options.MaxContextTokens);
        var notes = ResultTexts(result.Messages).Where(text => text != answer).ToList();
        Assert.Equal(19, notes.Count);
        Assert.All(notes, note =>
        {
            Assert.DoesNotContain("ctx-00000001", note, StringComparison.Ordinal);
            Assert.Equal(answer, ContextTools.Restore(options, note[1..note.IndexOf(']', StringComparison.Ordinal)]));
        });
    }

    [Fact]
    public void CompactToNotes_ResultThatStartsLikeAnIdButNeverClosesIt_IsTakenOutLikeAnyOther()
    {
        var options = Options();
        options.MaxContextTokens = 4_000;
        // Four characters per token from the start, so the sizes are easy to follow.
        options.TokenCounter = new EstimatingTokenCounter(1);
        // Shorter than its one-line note, so it reaches the step that takes the round out as it is.
        var odd = "[ctx-oops";
        var history = ParallelHistory(40, odd);
        history.Add(new ChatMessage(ChatRole.Assistant, "Read."));
        history.Add(new ChatMessage(ChatRole.User, new string('q', 14_000)));

        var result = new ToolResultCompressor(options).CompactToNotes(history, null);

        Assert.True(result.TokensBefore > options.MaxContextTokens);
        Assert.True(result.TokensAfter <= options.MaxContextTokens, $"{result.TokensBefore} to {result.TokensAfter}");
        var note = Assert.Single(result.Messages, m => m.Text.StartsWith("[Earlier tool work", StringComparison.Ordinal)).Text;
        Assert.Equal(odd, ContextTools.Restore(options, note[note.LastIndexOf("ctx-", StringComparison.Ordinal)..][..12]));
    }
}
