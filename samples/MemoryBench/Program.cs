using System.Globalization;
using System.Text.Json;
using AgentConsole;
using Anthropic;
using Anthropic.Models.Messages;
using DotnetAgentContext;
using Microsoft.Extensions.AI;
using MemoryBench;

// A small LongMemEval run: long chat histories, one question each, answered with the whole history, with the newest
// messages that fit, or with this library compressing the old messages. See docs/memory-plan.md.
//
//   MemoryBench select   --data <longmemeval_s_cleaned.json> --count 50 --seed <text> --out <ids.txt>
//   MemoryBench estimate --data <file> --ids <ids.txt> [--max-context 20000]
//   MemoryBench run      --data <file> --ids <ids.txt> --out <results.jsonl> --budget <usd>
//                        --input-per-mtok <usd> --cache-read-per-mtok <usd> --cache-write-per-mtok <usd> --output-per-mtok <usd>
//                        [--variants none,truncate,context] [--max-context 20000] [--model claude-haiku-5-5]
//
// run reads the API key from the ANTHROPIC_API_KEY environment variable. It skips what the output file already has,
// so a stopped run carries on without paying twice.
if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: MemoryBench select|estimate|run --name value ...");
    return 2;
}

var arguments = Arguments.Parse(args[1..]);
var data = arguments.Required("data");
var maxContext = int.Parse(arguments.Optional("max-context") ?? "20000", CultureInfo.InvariantCulture);

switch (args[0])
{
    case "select":
    {
        var all = new List<(string, string)>();
        await foreach (var question in LongMemEval.ReadAsync(data))
        {
            all.Add((question.Id, question.Type));
        }

        var ids = LongMemEval.Select(all, int.Parse(arguments.Required("count"), CultureInfo.InvariantCulture), arguments.Required("seed"));
        File.WriteAllLines(arguments.Required("out"), ids);
        Console.WriteLine($"{ids.Count} of {all.Count} questions selected.");
        foreach (var type in all.GroupBy(q => q.Item2).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            Console.WriteLine($"  {type.Key}: {type.Count()} in the dataset, {type.Count(q => ids.Contains(q.Item1))} selected");
        }

        return 0;
    }

    case "estimate":
    {
        // What each variant sends on its first call, with the library's own token estimate. No API call.
        var counter = new EstimatingTokenCounter();
        long full = 0, truncated = 0, compressed = 0;
        var count = 0;
        await foreach (var question in LongMemEval.ReadAsync(data, ReadIds(arguments)))
        {
            var messages = question.ToMessages();
            var tokens = counter.CountTokens(messages);
            var context = Bench.ContextOptions(maxContext);
            using var probe = new ContextManagingChatClient(new SizeProbe(context.TokenCounter), context);
            await probe.GetResponseAsync(messages);
            full += tokens;
            truncated += Math.Min(tokens, maxContext);
            compressed += SizeProbe.LastTokens;
            count++;
        }

        Console.WriteLine($"{count} questions. Estimated input tokens of the first call, in total:");
        Console.WriteLine($"  none:     {full:N0} (average {full / Math.Max(count, 1):N0})");
        Console.WriteLine($"  truncate: {truncated:N0}");
        Console.WriteLine($"  context:  {compressed:N0}, plus the calls that search and restore");
        return 0;
    }

    case "run":
        return await Bench.RunAsync(arguments, data, maxContext);

    default:
        Console.Error.WriteLine($"Unknown command \"{args[0]}\".");
        return 2;
}

static HashSet<string> ReadIds(Arguments arguments) =>
    [.. File.ReadAllLines(arguments.Required("ids")).Where(line => line.Length > 0)];

namespace MemoryBench
{
    internal enum Variant
    {
        None,
        Truncate,
        Context,
    }

    /// <summary>One row of the results: one question answered with one variant, and its grade.</summary>
    internal sealed record Row(
        string Id,
        string Type,
        bool Abstention,
        string Variant,
        bool Correct,
        string? Answer,
        string? Error,
        int ModelCalls,
        long InputTokens,
        long CachedInputTokens,
        long CacheWriteTokens,
        long OutputTokens,
        long LargestInput,
        int Compressions,
        int Searches,
        int Restores,
        double CostUsd,
        double JudgeCostUsd,
        double Seconds);

    internal static class Bench
    {
        public const string Instructions = """
            You are a chat assistant. The conversation so far holds earlier chat sessions with this user, oldest first,
            each opened by its date. Answer the user's last question from those sessions. Keep the answer short. If the
            sessions do not have the information, say that you do not know.
            """;

        // Told only to the variant that has the tools, as anyone using the library would tell their agent.
        public const string ContextInstructions = """
            Older parts of the conversation are compressed to save space. When the answer is not in what you can see,
            use context_search to look for it, with a keyword or a short phrase, and context_restore to read a
            compressed block in full.
            """;

        public const int MaxOutputTokens = 1_024;

        public const int MaxToolRounds = 8;

        public static ContextManagementOptions ContextOptions(int maxContext) => new()
        {
            CompressOldMessages = true,
            MaxContextTokens = maxContext,
            CompressInBlocksOf = maxContext / 4,
            KeepRecentMessages = 10,
        };

        public static async Task<int> RunAsync(Arguments arguments, string data, int maxContext)
        {
            var output = arguments.Required("out");
            var budget = Price(arguments, "budget");
            var prices = (In: Price(arguments, "input-per-mtok"), Read: Price(arguments, "cache-read-per-mtok"),
                Write: Price(arguments, "cache-write-per-mtok"), Out: Price(arguments, "output-per-mtok"));
            var variants = (arguments.Optional("variants") ?? "none,truncate,context").Split(',')
                .Select(v => Enum.Parse<Variant>(v, ignoreCase: true)).ToList();
            var modelId = arguments.Optional("model") ?? "claude-haiku-5-5";
            var ids = File.ReadAllLines(arguments.Required("ids")).Where(line => line.Length > 0).ToList();

            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var done = File.Exists(output)
                ? File.ReadAllLines(output).Select(line => JsonSerializer.Deserialize<Row>(line, json)!).ToList()
                : [];
            var spent = done.Sum(row => row.CostUsd + row.JudgeCostUsd);

            using var model = new AnthropicClient().AsIChatClient(modelId, MaxOutputTokens);
            var questions = new Dictionary<string, Question>();
            await foreach (var question in LongMemEval.ReadAsync(data, ids.ToHashSet()))
            {
                questions[question.Id] = question;
            }

            // Question by question, every variant in turn, so if the budget runs out all variants have the same questions.
            foreach (var id in ids)
            {
                foreach (var variant in variants)
                {
                    if (done.Any(row => row.Id == id && row.Variant == variant.ToString()))
                    {
                        continue;
                    }

                    if (spent >= budget)
                    {
                        Console.WriteLine($"Budget of ${budget} reached at ${spent:F3}. Stopping.");
                        return 0;
                    }

                    var row = await AnswerAsync(model, modelId, questions[id], variant, maxContext, prices);
                    spent += row.CostUsd + row.JudgeCostUsd;
                    File.AppendAllText(output, JsonSerializer.Serialize(row, json) + Environment.NewLine);
                    Console.WriteLine($"{id} {variant} correct={row.Correct} cost={row.CostUsd:F4} total={spent:F3}");
                }
            }

            return 0;
        }

        private static async Task<Row> AnswerAsync(
            IChatClient model, string modelId, Question question, Variant variant, int maxContext,
            (double In, double Read, double Write, double Out) prices)
        {
            var started = DateTime.UtcNow;
            var tally = new UsageTally(model);
            var context = ContextOptions(maxContext);
            var builder = new ChatClientBuilder(tally);
            builder = variant switch
            {
                Variant.Context => builder
                    .UseFunctionInvocation(configure: invoker =>
                    {
                        invoker.MaximumIterationsPerRequest = MaxToolRounds;
                        invoker.AdditionalTools = [.. context.Tools];
                    })
                    .UseContextManagement(context),
                Variant.Truncate => builder.Use(inner => new TruncatingChatClient(inner, maxContext)),
                _ => builder,
            };

            // Thinking off, as in the coding measurement. The cache only pays off when there is more than one call,
            // which only happens with the tools.
            var options = new ChatOptions
            {
                Instructions = variant == Variant.Context ? Instructions + "\n" + ContextInstructions : Instructions,
                RawRepresentationFactory = _ => variant == Variant.Context
                    ? new MessageCreateParams
                    {
                        Model = modelId, MaxTokens = MaxOutputTokens, Messages = [],
                        CacheControl = new CacheControlEphemeral(), Thinking = new ThinkingConfigDisabled(),
                    }
                    : new MessageCreateParams
                    {
                        Model = modelId, MaxTokens = MaxOutputTokens, Messages = [], Thinking = new ThinkingConfigDisabled(),
                    },
            };

            using var client = builder.Build();
            ChatResponse? response = null;
            string? error = null;
            try
            {
                response = await client.GetResponseAsync(question.ToMessages(), options);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                error = $"{exception.GetType().Name}: {exception.Message}";
            }

            var answer = response?.Text ?? "";
            var cost = Cost(tally.InputTokens, tally.CachedInputTokens, tally.CacheWriteTokens, tally.OutputTokens, prices);

            var judgeOptions = new ChatOptions
            {
                Temperature = 0,
                RawRepresentationFactory = _ => new MessageCreateParams
                {
                    Model = modelId, MaxTokens = 10, Messages = [], Thinking = new ThinkingConfigDisabled(),
                },
            };
            var (correct, judgeUsage) = await Judge.GradeAsync(model, judgeOptions, question, answer, CancellationToken.None);
            var judgeCost = Cost(judgeUsage?.InputTokenCount ?? 0, 0, 0, judgeUsage?.OutputTokenCount ?? 0, prices);

            var calls = response?.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList() ?? [];
            return new Row(
                question.Id, question.Type, question.IsAbstention, variant.ToString(), correct && error is null, answer, error,
                tally.Calls, tally.InputTokens, tally.CachedInputTokens, tally.CacheWriteTokens, tally.OutputTokens,
                tally.LargestInput, context.Store.All().Count,
                calls.Count(c => c.Name == "context_search"), calls.Count(c => c.Name == "context_restore"),
                Math.Round(cost, 5), Math.Round(judgeCost, 5), Math.Round((DateTime.UtcNow - started).TotalSeconds, 1));
        }

        // The input count is the whole prompt: cache reads and writes are part of it.
        private static double Cost(long input, long cached, long written, long output, (double In, double Read, double Write, double Out) p) =>
            (((input - cached - written) * p.In) + (cached * p.Read) + (written * p.Write) + (output * p.Out)) / 1e6;

        private static double Price(Arguments arguments, string name) =>
            double.Parse(arguments.Required(name), CultureInfo.InvariantCulture);
    }

    /// <summary>A model stand-in for the estimate: it answers nothing and keeps the size of what it was sent.</summary>
    internal sealed class SizeProbe(ITokenCounter counter) : IChatClient
    {
        public static int LastTokens { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastTokens = counter.CountTokens([.. messages], options);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(System.Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
