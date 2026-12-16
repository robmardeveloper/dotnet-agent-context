using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.Extensions.AI;
using Xunit;

namespace DotnetAgentContext.Tests;

public class ContextToolsTests
{
    private const string Log = "Build started\nOrdersTests.Cancel failed: expected 2, got 3\nBuild finished";

    private static ContextManagementOptions WithOneResult()
    {
        var options = new ContextManagementOptions();
        options.Store.Save(new CompressedResult("ctx-00000001", "run_tests", Log, "[ctx-00000001] Compressed result of run_tests: 3 lines\n..."));
        return options;
    }

    [Fact]
    public void Restore_KnownId_ReturnsTheOriginal()
    {
        Assert.Equal(Log, ContextTools.Restore(WithOneResult(), " ctx-00000001 "));
    }

    [Fact]
    public void Restore_UnknownId_SaysHowToFindTheRightOne()
    {
        var answer = ContextTools.Restore(WithOneResult(), "ctx-ffffffff");

        Assert.Contains("No compressed result", answer, StringComparison.Ordinal);
        Assert.Contains(ContextTools.SearchName, answer, StringComparison.Ordinal);
    }

    [Fact]
    public void Restore_TextBiggerThanAPart_ComesInPartsThatEachFitAndTogetherGiveItAll()
    {
        var options = new ContextManagementOptions { MaxContextTokens = 4_000, CompressInBlocksOf = 1_000 };
        var original = string.Join("\n", Enumerable.Range(1, 400).Select(i => $"line {i:D3} ".PadRight(60, 'x')));
        options.Store.Save(new CompressedResult("ctx-00000003", "read_file", original, "[ctx-00000003] summary"));

        var lines = new List<string>();
        var fromLine = 1;
        for (var parts = 0; ; parts++)
        {
            Assert.True(parts < 100, "The parts never reach the end.");
            var part = ContextTools.Restore(options, "ctx-00000003", fromLine);
            Assert.True(options.TokenCounter.CountTokens([new ChatMessage(ChatRole.Tool, part)]) <= options.MaxContextTokens / ContextTools.RestorePageShare);
            var footer = part[part.LastIndexOf('[')..];
            lines.AddRange(part[..part.LastIndexOf('[')].TrimEnd('\n').Split('\n'));
            if (footer.Contains("That is the end.", StringComparison.Ordinal))
            {
                break;
            }

            var next = footer[(footer.IndexOf("fromLine ", StringComparison.Ordinal) + "fromLine ".Length)..];
            fromLine = int.Parse(next[..next.IndexOf(' ', StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture);
        }

        Assert.Equal(original, string.Join("\n", lines));
    }

    [Fact]
    public void Restore_OneLineLongerThanAPart_ComesInPiecesAndNothingIsLeftOut()
    {
        var options = new ContextManagementOptions { MaxContextTokens = 4_000, CompressInBlocksOf = 1_000 };
        var original = "start\n{" + string.Concat(Enumerable.Range(0, 4_000).Select(i => (i % 10).ToString(CultureInfo.InvariantCulture) + "abcd")) + "}\nnext";
        options.Store.Save(new CompressedResult("ctx-00000004", "read_file", original, "[ctx-00000004] summary"));

        var part = ContextTools.Restore(options, "ctx-00000004");

        Assert.True(options.TokenCounter.CountTokens([new ChatMessage(ChatRole.Tool, part)]) <= options.MaxContextTokens / ContextTools.RestorePageShare);
        Assert.Contains("fromLine 2 for the next part", part, StringComparison.Ordinal);
        var piece = ContextTools.Restore(options, "ctx-00000004", 2);
        Assert.Contains("Line 2 goes on", piece, StringComparison.Ordinal);
        Assert.Contains("fromLine 2 and fromColumn ", piece, StringComparison.Ordinal);
        Assert.Equal(original, RestoreParts.All(options, "ctx-00000004"));
    }

    [Fact]
    public void Restore_WithACounterThatFindsSomeLinesDenser_KeepsEveryPartWithinItsShare()
    {
        // A counter that charges a digit as a whole token, as real tokenizers come close to doing for random numbers.
        // The part size starts from the average over the whole text, so the dense half would overflow without a check.
        var options = new ContextManagementOptions { MaxContextTokens = 8_000, CompressInBlocksOf = 1_000, TokenCounter = new DigitCounter() };
        var original = string.Join("\n", Enumerable.Range(0, 400).Select(i => i < 200 ? new string('w', 80) : new string('7', 80)));
        options.Store.Save(new CompressedResult("ctx-00000006", "read_file", original, "[ctx-00000006] summary"));

        var budget = options.MaxContextTokens / ContextTools.RestorePageShare;
        var fromLine = 1;
        while (true)
        {
            var part = ContextTools.Restore(options, "ctx-00000006", fromLine);
            Assert.True(options.TokenCounter.CountTokens([new ChatMessage(ChatRole.Tool, part)]) <= budget, $"The part from line {fromLine} is over its share.");
            if (part.Contains("That is the end.", StringComparison.Ordinal))
            {
                break;
            }

            var at = part.LastIndexOf("fromLine ", StringComparison.Ordinal) + "fromLine ".Length;
            fromLine = int.Parse(part[at..part.IndexOf(' ', at)], CultureInfo.InvariantCulture);
        }

        Assert.Equal(original, RestoreParts.All(options, "ctx-00000006"));
    }

    private sealed class DigitCounter : ITokenCounter
    {
        public int CountTokens(IEnumerable<ChatMessage> messages, ChatOptions? options = null) =>
            messages.Sum(message => 3 + message.Text.Sum(c => char.IsDigit(c) ? 1 : 0) + (message.Text.Count(c => !char.IsDigit(c)) / 4));

        public void Observe(IEnumerable<ChatMessage> messages, ChatOptions? options, long actualInputTokens)
        {
        }
    }

    [Fact]
    public void Search_EmptyQueryWithManyItems_ListsTheMostRecentAndSaysSo()
    {
        var options = new ContextManagementOptions();
        for (var i = 1; i <= 70; i++)
        {
            options.Store.Save(new CompressedResult($"ctx-{i:D8}", "run_tests", "log", $"[ctx-{i:D8}] summary {i}"));
        }

        var listing = ContextTools.Search(options, "");

        Assert.Equal(ContextTools.MaxListed, listing.Split('\n').Count(l => l.StartsWith("[ctx-", StringComparison.Ordinal)));
        Assert.DoesNotContain("summary 20\n", listing, StringComparison.Ordinal);
        Assert.Contains("summary 70", listing, StringComparison.Ordinal);
        Assert.Contains("[The 50 most recent of 70.", listing, StringComparison.Ordinal);
    }

    [Fact]
    public void Search_FindsTheLineWithItsIdAndNumber()
    {
        Assert.Equal(
            "[ctx-00000001] line 2: OrdersTests.Cancel failed: expected 2, got 3\n",
            ContextTools.Search(WithOneResult(), "ORDERSTESTS"));
    }

    [Fact]
    public void Search_WordsInAnotherOrder_FindsTheLineWhenTheExactTextIsNowhere()
    {
        Assert.Equal(
            "[ctx-00000001] line 2: OrdersTests.Cancel failed: expected 2, got 3\n",
            ContextTools.Search(WithOneResult(), "failed cancel"));
    }

    [Fact]
    public void Search_RanksTheLineWithTheRarestWordsFirstAndMatchesOtherFormsOfAWord()
    {
        var options = new ContextManagementOptions();
        var chat = string.Join('\n',
            "user: I went to the shop today.",
            "user: The shop was busy, I bought bread at the shop.",
            "user: I bought new running shoes at the sports shop.",
            "user: My sister painted her bike blue.");
        options.Store.Save(new CompressedResult("ctx-00000002", "conversation", chat, "[ctx-00000002] Summary"));

        var lines = ContextTools.Search(options, "which shoe did I buy at a shop").Split('\n');

        // "shoe" is in one line only, so that line beats the three that only have "shop" and "bought".
        Assert.StartsWith("[ctx-00000002] line 3:", lines[0], StringComparison.Ordinal);
        Assert.Contains("line 4: user: My sister painted her bike blue.",
            ContextTools.Search(options, "bikes paint"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bikes", "bike")]
    [InlineData("stories", "story")]
    [InlineData("painted", "paint")]
    [InlineData("running", "runn")]
    [InlineData("glasses", "glass")]
    [InlineData("bus", "bus")]
    [InlineData("is", "is")]
    public void Stem_CutsCommonEndings(string word, string stem) => Assert.Equal(stem, ContextTools.Stem(word));

    [Fact]
    public void Search_LongLine_ShowsThePartAroundTheMatch()
    {
        var options = new ContextManagementOptions();
        var paragraph = new string('a', 1_000) + " the blue bicycle " + new string('b', 1_000);
        options.Store.Save(new CompressedResult("ctx-00000002", "conversation", paragraph, "[ctx-00000002] ..."));

        var answer = ContextTools.Search(options, "blue bicycle");

        Assert.Contains("the blue bicycle", answer, StringComparison.Ordinal);
        Assert.True(answer.Length < ContextTools.SnippetLength + 40);
    }

    [Fact]
    public void Search_EmptyQuery_ListsEveryResult()
    {
        Assert.Equal("[ctx-00000001] Compressed result of run_tests: 3 lines\n", ContextTools.Search(WithOneResult(), ""));
    }

    [Fact]
    public void Search_NoMatch_SaysSo()
    {
        Assert.StartsWith("No compressed result contains", ContextTools.Search(WithOneResult(), "timeout"), StringComparison.Ordinal);
        Assert.Equal("Nothing has been compressed yet.", ContextTools.Search(new ContextManagementOptions(), "x"));
    }

    [Fact]
    public void Search_TooManyMatches_StopsAtTheLimit()
    {
        var options = new ContextManagementOptions();
        options.Store.Save(new CompressedResult("ctx-00000002", "grep", string.Join("\n", Enumerable.Repeat("match", 50)), "s"));

        var lines = ContextTools.Search(options, "match").Split('\n');

        Assert.Equal(ContextTools.MaxSearchHits + 1, lines.Length);
        Assert.StartsWith("[More matches left out", lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_AddsTheToolsOnceAndLeavesTheCallersOptionsAlone()
    {
        using var fake = new FakeChatClient();
        using var client = new ContextManagingChatClient(fake);
        var mine = AIFunctionFactory.Create(() => "ok", "run_tests");
        var options = new ChatOptions { Tools = [mine] };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, TestContext.Current.CancellationToken);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal(["run_tests", ContextTools.RestoreName, ContextTools.SearchName], fake.ReceivedOptions[0]!.Tools!.Select(t => t.Name));
        Assert.Equal([ContextTools.RestoreName, ContextTools.SearchName], fake.ReceivedOptions[1]!.Tools!.Select(t => t.Name));
        Assert.Equal([mine], options.Tools);
    }

    [Fact]
    public async Task ToolLoop_ModelAsksForACompressedResult_GetsTheFullText()
    {
        var context = new ContextManagementOptions();
        context.Store.Save(new CompressedResult("ctx-00000001", "run_tests", Log, "summary"));

        // The fake model asks to restore once, then answers with what it got back.
        using var fake = new FakeChatClient
        {
            Reply = history => history[^1].Contents.OfType<FunctionResultContent>().FirstOrDefault() is { } restored
                ? new ChatMessage(ChatRole.Assistant, ToolResultCompressor.Text(restored))
                : new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call-1", ContextTools.RestoreName, new Dictionary<string, object?> { ["id"] = "ctx-00000001" })]),
        };
        using var client = new ChatClientBuilder(fake)
            .UseFunctionInvocation(configure: f => f.AdditionalTools = [.. context.Tools])
            .UseContextManagement(context)
            .Build();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Why did it fail?")], null, TestContext.Current.CancellationToken);

        Assert.Equal(Log, response.Text);
    }

    [Fact]
    public async Task Metrics_CountCompressionsSavedTokensAndRestores()
    {
        using var metrics = new ContextMetrics();
        var options = new ContextManagementOptions
        {
            MaxContextTokens = 4_000,
            CompressInBlocksOf = 1_000,
            KeepRecentToolResults = 1,
            Metrics = metrics,
        };
        var totals = new Dictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == metrics.Meter)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            totals[instrument.Name] = totals.GetValueOrDefault(instrument.Name) + value);
        listener.SetMeasurementEventCallback<int>((instrument, value, _, _) =>
            totals[instrument.Name] = totals.GetValueOrDefault(instrument.Name) + value);
        listener.Start();

        using var fake = new FakeChatClient();
        using var client = new ContextManagingChatClient(fake, options);
        await client.GetResponseAsync(BigHistory(6), cancellationToken: TestContext.Current.CancellationToken);
        ContextTools.Restore(options, options.Store.All()[0].Id);

        Assert.True(totals["context.compressions"] > 0);
        Assert.Equal(totals["context.request.tokens.before"] - totals["context.request.tokens.after"], totals["context.tokens.saved"]);
        Assert.Equal(1, totals["context.restores"]);
    }

    private static List<ChatMessage> BigHistory(int calls)
    {
        var result = string.Join("\n", Enumerable.Range(1, 80).Select(i => $"line {i:D3} ".PadRight(50, 'x')));
        var history = new List<ChatMessage> { new(ChatRole.User, "Why does the build fail?") };
        for (var i = 1; i <= calls; i++)
        {
            history.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call-{i}", "run_tests")]));
            history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"call-{i}", result)]));
        }

        return history;
    }
}
