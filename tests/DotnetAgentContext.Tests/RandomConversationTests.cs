using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Xunit;

namespace DotnetAgentContext.Tests;

/// <summary>
/// Hundreds of random agent conversations, each from a fixed seed so a failure can be replayed: long and short
/// messages, images, tool rounds with up to 30 calls at once, results from empty to far bigger than the limit, single
/// lines longer than a whole part, and the model reading back compressed items with context_restore. Settings are
/// random too. The guarantee checked on every request the model receives: it fits the limit by the estimate, or it was
/// signalled in the metric context.over_limit. And with old messages compressed, it is over only when what no step may
/// compress (instructions, tools and the current turn) takes nine tenths of the limit or more on its own.
/// </summary>
public partial class RandomConversationTests
{
    private static readonly Lock StatsGate = new();

    public static TheoryData<int> Seeds() => [.. Enumerable.Range(0, 20).Select(batch => batch * 1_000)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task RandomConversations_EveryRequestFitsOrIsSignalled(int firstSeed)
    {
        for (var seed = firstSeed; seed < firstSeed + 15; seed++)
        {
            await RunAsync(seed);
        }
    }

    private static async Task RunAsync(int seed)
    {
        var random = new Random(seed);
        var max = random.Next(6_000, 60_000);
        var options = new ContextManagementOptions
        {
            MaxContextTokens = max,
            CompressInBlocksOf = random.Next(0, max / 3),
            KeepRecentToolResults = random.Next(0, 5),
            MinToolResultTokens = random.Next(50, 1_000),
            CompressOldMessages = random.Next(4) > 0,
            KeepRecentMessages = random.Next(0, 40),
            MessageBlockCharacters = random.Next(2_000, 20_000),
            SummaryGroupSize = random.Next(2, 10),
            RecallLines = random.Next(3) == 0 ? random.Next(1, 6) : 0,
        };
        // A model that reports usage moves the estimate, so the check below uses the estimate as it was when sent.
        var reports = random.Next(2) == 0;
        var factor = 0.7 + (random.NextDouble() * 0.8);
        // Some conversations have a model that writes summaries of old messages.
        using var summarizer = new FakeChatClient
        {
            Reply = request => new ChatMessage(ChatRole.Assistant, "- " + request[^1].Text[..Math.Min(120, request[^1].Text.Length / 10)]),
        };
        if (options.CompressOldMessages && random.Next(3) == 0)
        {
            options.MessageSummarizer = summarizer;
        }

        var (listener, overLimit) = Listen(options.Metrics);
        using var listening = listener;
        var problems = new List<string>();
        ChatMessage? asked = null;

        // What the model will do next, decided as the conversation goes.
        var plan = new Queue<Func<IReadOnlyList<ChatMessage>, ChatMessage>>();
        var results = new Dictionary<string, string>();
        // Each request the model received: its size by the estimate, and the size of the part no step may compress,
        // which is the instructions, the tools and the current turn from the user's last message on.
        var checks = new List<(int Tokens, int CurrentTurn)>();
        FakeChatClient? fakeRef = null;
        using var fake = new FakeChatClient
        {
            Reply = history => plan.Count > 0 ? plan.Dequeue()(history) : new ChatMessage(ChatRole.Assistant, "done"),
            InputTokens = history =>
            {
                var chatOptions = fakeRef!.ReceivedOptions[^1];
                var tokens = options.TokenCounter.CountTokens(history, chatOptions);
                var lastUser = history.Select((message, index) => (message, index)).Last(m => m.message.Role == ChatRole.User).index;
                checks.Add((tokens, options.TokenCounter.CountTokens(history.Skip(lastUser), chatOptions)));
                // The question the model is answering arrives whole (recall may add lines after it).
                if (!ReferenceEquals(history[lastUser], asked) && !history[lastUser].Text.StartsWith(asked!.Text, StringComparison.Ordinal))
                {
                    problems.Add($"request {checks.Count}: the user's last message was changed");
                }

                // Every id the model sees leads to something it can read back.
                foreach (var id in history.SelectMany(Texts).SelectMany(text => Ids().Matches(text)).Select(match => match.Value).Distinct())
                {
                    if (options.Store.Find(id) is null)
                    {
                        problems.Add($"request {checks.Count}: {id} is not in the store");
                    }
                }

                return reports ? (long)(tokens * factor) : null;
            },
        };
        fakeRef = fake;
        using var client = new ChatClientBuilder(fake)
            .UseFunctionInvocation(configure: invoking =>
            {
                invoking.AllowConcurrentInvocation = true;
                invoking.AdditionalTools = [.. options.Tools];
                invoking.MaximumIterationsPerRequest = 10;
            })
            .UseContextManagement(options)
            .Build();
        var chatOptions = new ChatOptions
        {
            Instructions = "You are a careful assistant.",
            Tools = [AIFunctionFactory.Create((string key) => results[key], "lookup", "Looks something up.")],
        };

        var history = new List<ChatMessage>();
        var turns = random.Next(1, 14);
        for (var turn = 0; turn < turns; turn++)
        {
            asked = UserMessage(random, max);
            history.Add(asked);
            var rounds = random.Next(0, 4);
            for (var round = 0; round < rounds; round++)
            {
                var callsInRound = random.Next(4) == 0 ? random.Next(10, 31) : random.Next(1, 4);
                var prefix = $"t{turn}r{round}";
                plan.Enqueue(_ => ToolRound(random, options, results, prefix, callsInRound, max));
            }

            plan.Enqueue(_ => new ChatMessage(ChatRole.Assistant, Text(random, random.Next(0, Math.Min(4_000, max / 4)))));
            var before = checks.Count;
            var response = await client.GetResponseAsync(history, chatOptions, TestContext.Current.CancellationToken);
            history.AddRange(response.Messages);
            Assert.True(checks.Count > before, $"Seed {seed}: the model was never called.");
        }

        Assert.True(problems.Count == 0, $"Seed {seed}: {string.Join("; ", problems.Take(5))}");

        // Everything stored reads back whole, part after part, as the model would read it.
        foreach (var item in options.Store.All())
        {
            Assert.True(Normal(item.Original) == Normal(RestoreParts.All(options, item.Id)), $"Seed {seed}: {item.Id} does not read back whole.");
        }

        // The tool notes change on every request, so a written summary of them would be paid for and never reused.
        Assert.DoesNotContain(summarizer.Received, request => request[^1].Text.Contains("[Earlier tool work", StringComparison.Ordinal));

        var over = checks.Count(c => c.Tokens > max);
        Assert.True(over == overLimit.GetValueOrDefault("estimate"),
            $"Seed {seed}: {over} requests over the limit of {max}, {overLimit.GetValueOrDefault("estimate")} signalled.");

        // With old messages compressed, a request goes over only when what cannot be compressed nearly fills the limit
        // on its own, leaving less than a tenth of it for the summaries of the history before.
        if (options.CompressOldMessages)
        {
            foreach (var check in checks.Where(c => c.Tokens > max))
            {
                Assert.True(check.CurrentTurn > max * 0.9,
                    $"Seed {seed}: {check.Tokens} tokens over the limit of {max}, with only {check.CurrentTurn} that cannot be compressed.");
            }
        }
        if (Environment.GetEnvironmentVariable("DOTNET_AGENT_CONTEXT_STATS") is { Length: > 0 } statsFile)
        {
            lock (StatsGate)
            {
                File.AppendAllText(statsFile, string.Create(CultureInfo.InvariantCulture,
                    $"{seed}\t{max}\t{checks.Count}\t{over}\t{(checks.Count == 0 ? 0 : checks.Max(c => c.Tokens))}\t{options.CompressOldMessages}\n"));
            }
        }
    }

    private static ChatMessage UserMessage(Random random, int max)
    {
        var text = Text(random, random.Next(3) == 0 ? random.Next(2_000, Math.Max(3_000, max / 2)) : random.Next(5, 400));
        return random.Next(6) == 0
            ? new ChatMessage(ChatRole.User, [new TextContent(text), new DataContent(new byte[64], "image/png")])
            : new ChatMessage(ChatRole.User, text);
    }

    private static ChatMessage ToolRound(
        Random random, ContextManagementOptions options, Dictionary<string, string> results, string prefix, int calls, int max)
    {
        var contents = new List<AIContent>();
        for (var i = 0; i < calls; i++)
        {
            var id = $"{prefix}-{i}";
            var stored = options.Store.All();
            if (stored.Count > 0 && random.Next(5) == 0)
            {
                var item = stored[random.Next(stored.Count)];
                var arguments = new Dictionary<string, object?> { ["id"] = item.Id };
                if (random.Next(2) == 0)
                {
                    arguments["fromLine"] = random.Next(1, 200);
                }

                contents.Add(new FunctionCallContent(id, ContextTools.RestoreName, arguments));
                continue;
            }

            results[id] = random.Next(10) switch
            {
                0 => "",
                1 => "{\"data\":\"" + new string('j', random.Next(max, max * 6)) + "\"}",
                2 => Lines(random, random.Next(200, 3_000), random.Next(20, 200)),
                _ => Lines(random, random.Next(1, 120), random.Next(10, 160)),
            };
            contents.Add(new FunctionCallContent(id, "lookup", new Dictionary<string, object?> { ["key"] = id }));
        }

        return new ChatMessage(ChatRole.Assistant, contents);
    }

    private static string Lines(Random random, int count, int width) =>
        string.Join("\n", Enumerable.Range(1, count).Select(i => Text(random, random.Next(1, width))));

    private static readonly string[] Words =
        ["build", "test", "order", "invoice", "kitchen", "error", "line", "value", "user", "config", "null", "42", "x"];

    private static string Text(Random random, int characters)
    {
        var builder = new System.Text.StringBuilder(characters + 16);
        while (builder.Length < characters)
        {
            builder.Append(Words[random.Next(Words.Length)]).Append(' ');
        }

        return builder.ToString(0, characters);
    }

    private static string Normal(string text) => text.ReplaceLineEndings("\n").TrimEnd('\n');

    // The text of everything in a message: what was said, the arguments of each call and each result.
    private static IEnumerable<string> Texts(ChatMessage message) =>
        message.Contents.Select(content => content switch
        {
            TextContent text => text.Text,
            FunctionCallContent call => JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions),
            FunctionResultContent result => JsonSerializer.Serialize(result.Result, AIJsonUtilities.DefaultOptions),
            _ => "",
        });

    [GeneratedRegex("ctx-[0-9a-f]{8}")]
    private static partial Regex Ids();

    private static (MeterListener Listener, Dictionary<string, long> Totals) Listen(ContextMetrics metrics)
    {
        var totals = new Dictionary<string, long>();
        var listener = new MeterListener();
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
                    var source = string.Create(CultureInfo.InvariantCulture, $"{tag.Value}");
                    totals[source] = totals.GetValueOrDefault(source) + value;
                }
            }
        });
        listener.Start();
        return (listener, totals);
    }
}
