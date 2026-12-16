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
//   MemoryBench select   --data <longmemeval_s_cleaned.json> --count 50 --seed <text> --out <ids.txt> [--within <ids.txt>]
//   MemoryBench estimate --data <file> --ids <ids.txt> [--max-context 20000]
//   MemoryBench run      --data <file> --ids <ids.txt> --out <results.jsonl> --budget <usd>
//                        --input-per-mtok <usd> --cache-read-per-mtok <usd> --cache-write-per-mtok <usd> --output-per-mtok <usd>
//                        --long-prompt-from <tokens> --long-price-factor <x>
//                        [--variants none,truncate,context,summary] [--max-context 20000] [--model claude-haiku-5-5]
//                        [--learn-from <earlier results.jsonl>]
//   MemoryBench mab      --data <mab-lme.json> --out <results.jsonl> --budget <usd> (the same prices)
//                        [--variants summary,none] [--contexts mab-17,...] [--per-context 60] [--dry-run yes]
//   MemoryBench prefix   --data <file> --ids <ids.txt> [--variant context|summary]   (no API call)
//   MemoryBench capture  --data <file> --ids <ids.txt> --out <folder> [--forward yes]
//
// context replaces old messages with stubs and relies on search. summary has the same model write a summary of each
// block (docs/summaries-plan.md). prefix checks that the library's second request starts like the first, so the
// prompt cache works. estimate and prefix use a stand-in summarizer that keeps an eighth of each block. capture writes
// the HTTP bodies of the first selected question, answered offline, or by the API with --forward yes.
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
            // With --within, the questions are picked among those ids only, for example a pilot out of an earlier run.
            var within = arguments.Optional("within") is { } withinFile ? ReadIdsFrom(withinFile) : null;
            var all = new List<(string, string)>();
            await foreach (var question in LongMemEval.ReadAsync(data, within))
            {
                // Abstention questions are a group of their own, so the sample keeps their share too.
                all.Add((question.Id, question.IsAbstention ? question.Type + " (abstention)" : question.Type));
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
            long full = 0, truncated = 0, compressed = 0, summarized = 0;
            var count = 0;
            await foreach (var question in LongMemEval.ReadAsync(data, ReadIds(arguments)))
            {
                var messages = question.ToMessages();
                var tokens = counter.CountTokens(messages);
                var context = Bench.ContextOptions(maxContext);
                using var probe = new ContextManagingChatClient(new SizeProbe(context.TokenCounter), context);
                await probe.GetResponseAsync(messages);
                compressed += SizeProbe.LastTokens;
                var summary = Bench.ContextOptions(maxContext, summarizer: new EighthSummarizer());
                using var summaryProbe = new ContextManagingChatClient(new SizeProbe(summary.TokenCounter), summary);
                await summaryProbe.GetResponseAsync(messages);
                summarized += SizeProbe.LastTokens;
                full += tokens;
                truncated += Math.Min(tokens, maxContext);
                count++;
            }

            Console.WriteLine($"{count} questions. Estimated input tokens of the first call, in total:");
            Console.WriteLine($"  none:     {full:N0} (average {full / Math.Max(count, 1):N0})");
            Console.WriteLine($"  truncate: {truncated:N0}");
            Console.WriteLine($"  context:  {compressed:N0}, plus the calls that search and restore");
            Console.WriteLine($"  summary:  {summarized:N0} (average {summarized / Math.Max(count, 1):N0}), with summaries an eighth of each block");
            return 0;
        }

    case "prefix":
        {
            // Does the second call start exactly like the first, so the provider's prompt cache can be read? A scripted
            // model searches once and then answers. No API call.
            var stable = 0;
            var count = 0;
            var withSummaries = arguments.Optional("variant") == "summary";
            await foreach (var question in LongMemEval.ReadAsync(data, ReadIds(arguments)))
            {
                var context = Bench.ContextOptions(maxContext, summarizer: withSummaries ? new EighthSummarizer() : null);
                var recorder = new SearchOnceRecorder();
                using var client = new ChatClientBuilder(recorder)
                    .UseFunctionInvocation(configure: invoker => invoker.AdditionalTools = [.. context.Tools])
                    .UseContextManagement(context)
                    .Build();
                await client.GetResponseAsync(question.ToMessages(), new ChatOptions { Instructions = Bench.Instructions });
                if (recorder.Calls.Count < 2)
                {
                    Console.WriteLine($"{question.Id}: only one call, nothing to compare.");
                    count++;
                    continue;
                }

                var first = recorder.Calls[0];
                var second = recorder.Calls[1];
                var same = first.Count <= second.Count && first.Zip(second).All(pair => Same(pair.First, pair.Second));
                var firstDifference = first.Zip(second).TakeWhile(pair => Same(pair.First, pair.Second)).Count();
                stable += same ? 1 : 0;
                count++;
                Console.WriteLine($"{question.Id}: first call {first.Count} messages, second {second.Count}, "
                    + (same ? "same start" : $"differs at message {firstDifference}"));
            }

            Console.WriteLine($"{stable} of {count} questions keep the start of the conversation between calls.");
            return stable == count ? 0 : 1;
        }

    case "capture":
        {
            // The HTTP bodies the Anthropic client would send for one question, answered by a canned reply. No API call.
            // With --forward yes the requests really go to the API (the key comes from ANTHROPIC_API_KEY) and cost money.
            var forward = arguments.Optional("forward") == "yes";
            var handler = new CaptureHandler(forward);
            var client = forward
                ? new AnthropicClient { HttpClient = new HttpClient(handler) }
                : new AnthropicClient { ApiKey = "not-a-key", HttpClient = new HttpClient(handler) };
            using var model = client.AsIChatClient("claude-haiku-5-5", Bench.MaxOutputTokens);
            await foreach (var question in LongMemEval.ReadAsync(data, ReadIds(arguments)))
            {
                await Bench.AnswerOnlyAsync(model, "claude-haiku-5-5", question, maxContext);
                break;
            }

            var outFolder = arguments.Required("out");
            for (var i = 0; i < handler.Bodies.Count; i++)
            {
                File.WriteAllText(Path.Combine(outFolder, $"request-{i + 1}.json"), handler.Bodies[i]);
                if (i < handler.Responses.Count)
                {
                    File.WriteAllText(Path.Combine(outFolder, $"response-{i + 1}.json"), handler.Responses[i]);
                }
            }

            Console.WriteLine($"{handler.Bodies.Count} requests written to {outFolder}.");
            return 0;
        }

    case "run":
        return await Bench.RunAsync(arguments, data, maxContext);

    case "mab":
        return await Mab.RunAsync(arguments, data, maxContext);

    default:
        Console.Error.WriteLine($"Unknown command \"{args[0]}\".");
        return 2;
}

static HashSet<string> ReadIds(Arguments arguments) => ReadIdsFrom(arguments.Required("ids"));

static HashSet<string> ReadIdsFrom(string path) => [.. File.ReadAllLines(path).Where(line => line.Length > 0)];

static bool Same(ChatMessage a, ChatMessage b) =>
    a.Role == b.Role && JsonSerializer.Serialize(a.Contents) == JsonSerializer.Serialize(b.Contents);

namespace MemoryBench
{
    internal enum Variant
    {
        None,
        Truncate,
        Context,
        Summary,

        /// <summary>Microsoft's SummarizingChatReducer, as it ships, with a history it has reduced turn by turn.</summary>
        Reducer,

        /// <summary>Summary, and each question also gets the lines a search of the compressed text finds for it.</summary>
        Recall,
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
        double Seconds,
        double EstimateCorrection,
        int SummaryCalls = 0,
        double SummaryCostUsd = 0,
        string? Context = null);

    internal static class Bench
    {
        public const string Instructions = """
            You are a chat assistant. The conversation so far holds earlier chat sessions with this user, oldest first,
            each opened by its date. Answer the user's last question from those sessions. Keep the answer short. If the
            sessions do not have the information, say that you do not know.
            """;

        // Told only to the variant that has the tools, as anyone using the library would tell their agent.
        // A softer version ("when the answer is not in what you can see, use context_search") was tried on one
        // question before the run: the model never searched and answered that it did not know. See the plan.
        public const string ContextInstructions = """
            Most of the earlier sessions are compressed to save space: each [ctx-...] message stands for many messages
            you cannot see. Before you answer, always look for the answer in them with context_search, using a keyword
            or a short phrase, and try other words if nothing comes up. Use context_restore to read a block in full
            when you need the details or the date of a session. Only say that you do not know after searching.
            """;

        // Told only to the summary variant. The summaries hold the facts, so searching is for what they lack, and for
        // counting or comparing across sessions, where one fact dropped by a summary changes the answer.
        public const string SummaryVariantInstructions = """
            Most of the earlier sessions are summarized to save space: each [ctx-...] message is a summary of many
            messages, with the facts and dates they held. Answer from the summaries and the messages you can see. When a
            detail you need is not there, or the question asks you to count, add up or compare things across sessions,
            look for every mention with context_search, using a keyword or a short phrase, and try other words. Use
            context_restore to read a block in full when you need its exact wording. Only say that you do not know after
            searching.
            """;

        public const int MaxOutputTokens = 1_024;

        // The judge of every MemoryAgentBench run, whichever model answers.
        public const string JudgeModel = "claude-haiku-5-5";

        public const int MaxSummaryTokens = 2_048;

        public const int MaxToolRounds = 8;

        /// <summary>Lines the Recall variant adds to each question: 20 of at most 240 characters, about 1,600 tokens.</summary>
        public const int RecallLines = 20;

        public static ContextManagementOptions ContextOptions(
            int maxContext, EstimatingTokenCounter? counter = null, IChatClient? summarizer = null, string modelId = "claude-haiku-5-5") => new()
            {
                TokenCounter = counter ?? new EstimatingTokenCounter(),
                MessageSummarizer = summarizer,
                MessageSummarizerOptions = SummarizerOptions(modelId),
                CompressOldMessages = true,
                MaxContextTokens = maxContext,
                // Compress down to 90% of the limit, so this variant sends about as much as truncation, which fills it.
                CompressInBlocksOf = maxContext / 10,
                KeepRecentMessages = 10,
            };

        // Thinking off and a fixed output limit, as for the answers. No cache: each block is sent once.
        public static ChatOptions SummarizerOptions(string modelId) => new()
        {
            Temperature = 0,
            MaxOutputTokens = MaxSummaryTokens,
            RawRepresentationFactory = _ => new MessageCreateParams
            {
                Model = modelId,
                MaxTokens = MaxSummaryTokens,
                Messages = [],
                Thinking = new ThinkingConfigDisabled(),
            },
        };

        public static async Task<int> RunAsync(Arguments arguments, string data, int maxContext)
        {
            var output = arguments.Required("out");
            var budget = Price(arguments, "budget");
            var prices = Prices.From(arguments);
            var variants = (arguments.Optional("variants") ?? "none,truncate,context,summary").Split(',')
                .Select(v => Enum.Parse<Variant>(v, ignoreCase: true)).ToList();
            var modelId = arguments.Optional("model") ?? "claude-haiku-5-5";
            var ids = File.ReadAllLines(arguments.Required("ids")).Where(line => line.Length > 0).ToList();

            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var done = File.Exists(output)
                ? File.ReadAllLines(output).Select(line => JsonSerializer.Deserialize<Row>(line, json)!).ToList()
                : [];
            var spent = done.Sum(row => row.CostUsd + row.JudgeCostUsd);

            using var model = new AnthropicClient().AsIChatClient(modelId, MaxOutputTokens);

            // One token estimate for the whole run, shared by truncation and the library. It learns the real token
            // count from every response, as in an application that has been running for a while. With a new
            // estimate per question, the first call of every question would be sized with the uncorrected
            // estimate: about 1.34 times over the limit in real tokens, and the library would then compress again on
            // the second call and lose the prompt cache. Both found on the checks before the run, see the plan.
            var counter = new EstimatingTokenCounter();
            // Without the none variant nothing teaches the estimate the real size of a whole history. --learn-from gives
            // it the sizes none measured in an earlier run, so the other variants get the same room as they did then.
            var learned = arguments.Optional("learn-from") is { } earlier
                ? File.ReadAllLines(earlier).Select(line => JsonSerializer.Deserialize<Row>(line, json)!)
                    .Where(row => row.Variant == nameof(Variant.None) && row.Error is null)
                    .ToDictionary(row => row.Id, row => row.InputTokens)
                : [];
            var questions = new Dictionary<string, Question>();
            await foreach (var question in LongMemEval.ReadAsync(data, ids.ToHashSet()))
            {
                questions[question.Id] = question;
            }

            // Question by question, every variant in turn, so if the budget runs out all variants have the same questions.
            foreach (var id in ids)
            {
                if (!variants.Contains(Variant.None) && learned.TryGetValue(id, out var wholeHistory))
                {
                    var (noneClient, noneOptions) = Build(model, modelId, Variant.None, ContextOptions(maxContext), maxContext);
                    noneClient.Dispose();
                    counter.Observe(questions[id].ToMessages(), noneOptions, wholeHistory);
                }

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

                    var row = await AnswerAsync(model, modelId, questions[id], variant, maxContext, counter, prices);
                    spent += row.CostUsd + row.JudgeCostUsd;
                    if (row.Error is not null)
                    {
                        // An API failure (a rate limit, a timeout) is not a wrong answer. Nothing is written, so running
                        // again retries this question and keeps everything before it.
                        Console.WriteLine($"{id} {variant} failed: {row.Error}. Stopping. Spent about ${spent:F3} so far.");
                        return 1;
                    }

                    File.AppendAllText(output, JsonSerializer.Serialize(row, json) + Environment.NewLine);
                    Console.WriteLine($"{id} {variant} correct={row.Correct} cost={row.CostUsd:F4} total={spent:F3}");
                }
            }

            return 0;
        }

        // With a store, the summaries made for earlier questions on the same history are reused.
        internal static async Task<Row> AnswerAsync(
            IChatClient model, string modelId, Question question, Variant variant, int maxContext,
            EstimatingTokenCounter counter, Prices prices, IContextStore? store = null,
            IReadOnlyList<ChatMessage>? history = null, IChatClient? judge = null)
        {
            // With a history already reduced, the question goes after it instead of after the whole history.
            List<ChatMessage> Messages() => history is null ? question.ToMessages() : [.. history, question.ToMessages()[^1]];
            var started = DateTime.UtcNow;
            var correction = counter.Correction;
            // Priced call by call: a request over the long-prompt threshold pays the higher tier on its own.
            var tally = new UsageTally(model) { Pricer = prices.Of };
            // The summaries go through a tally of their own, so their cost is known apart from the answer's.
            var summaryTally = new UsageTally(model) { Pricer = prices.Of };
            var context = ContextOptions(maxContext, counter, variant is Variant.Summary or Variant.Recall ? summaryTally : null, modelId);
            context.RecallLines = variant == Variant.Recall ? RecallLines : 0;
            if (store is not null)
            {
                context.Store = store;
            }
            var (client, options) = Build(tally, modelId, variant, context, maxContext);
            ChatResponse? response = null;
            string? error = null;
            try
            {
                response = await client.GetResponseAsync(Messages(), options);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                error = $"{exception.GetType().Name}: {exception.Message}";
            }
            finally
            {
                client.Dispose();
            }

            // The whole history with its real size is the best lesson for the estimate, and it is free.
            if (variant == Variant.None && response?.Usage?.InputTokenCount is { } actual)
            {
                counter.Observe(Messages(), options, actual);
            }

            var answer = response?.Text ?? "";
            var summaryCost = summaryTally.CostUsd;
            var cost = tally.CostUsd + summaryCost;

            var judgeOptions = new ChatOptions
            {
                Temperature = 0,
                RawRepresentationFactory = _ => new MessageCreateParams
                {
                    Model = judge is null ? modelId : JudgeModel,
                    MaxTokens = 10,
                    Messages = [],
                    Thinking = new ThinkingConfigDisabled(),
                },
            };
            var (correct, judgeUsage) = error is null
                ? await Judge.GradeAsync(judge ?? model, judgeOptions, question, answer, CancellationToken.None)
                : (false, null);
            var judgeCost = prices.Of(judgeUsage);

            var calls = response?.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList() ?? [];
            return new Row(
                question.Id, question.Type, question.IsAbstention, variant.ToString(), correct && error is null, answer, error,
                tally.Calls, tally.InputTokens, tally.CachedInputTokens, tally.CacheWriteTokens, tally.OutputTokens,
                tally.LargestInput, context.Store.All().Count,
                calls.Count(c => c.Name == "context_search"), calls.Count(c => c.Name == "context_restore"),
                Math.Round(cost, 5), Math.Round(judgeCost, 5), Math.Round((DateTime.UtcNow - started).TotalSeconds, 1),
                Math.Round(correction, 3), summaryTally.Calls, Math.Round(summaryCost, 5));
        }

        // The same client and options for the run and the capture check.
        internal static (IChatClient Client, ChatOptions Options) Build(
            IChatClient model, string modelId, Variant variant, ContextManagementOptions context, int maxContext)
        {
            var builder = new ChatClientBuilder(model);
            builder = variant switch
            {
                Variant.Context or Variant.Summary or Variant.Recall => builder
                    .UseFunctionInvocation(configure: invoker =>
                    {
                        invoker.MaximumIterationsPerRequest = MaxToolRounds;
                        invoker.AdditionalTools = [.. context.Tools];
                    })
                    .UseContextManagement(context),
                Variant.Truncate => builder.Use(inner => new TruncatingChatClient(inner, maxContext, (EstimatingTokenCounter)context.TokenCounter)),
                _ => builder,
            };

            // Thinking off, as in the coding measurement. The cache only pays off when there is more than one call,
            // which only happens with the tools.
            var options = new ChatOptions
            {
                // The Anthropic request below sets the same limit. Other providers read it from here.
                MaxOutputTokens = MaxOutputTokens,
                Instructions = variant switch
                {
                    Variant.Context => Instructions + "\n" + ContextInstructions,
                    Variant.Summary or Variant.Recall => Instructions + "\n" + SummaryVariantInstructions,
                    _ => Instructions,
                },
                RawRepresentationFactory = _ => variant is Variant.Context or Variant.Summary or Variant.Recall
                    ? new MessageCreateParams
                    {
                        Model = modelId,
                        MaxTokens = MaxOutputTokens,
                        Messages = [],
                        CacheControl = new CacheControlEphemeral(),
                        Thinking = new ThinkingConfigDisabled(),
                    }
                    : new MessageCreateParams
                    {
                        Model = modelId,
                        MaxTokens = MaxOutputTokens,
                        Messages = [],
                        Thinking = new ThinkingConfigDisabled(),
                    },
            };

            return (builder.Build(), options);
        }

        // Only the answer, for the capture check.
        internal static async Task AnswerOnlyAsync(IChatClient model, string modelId, Question question, int maxContext)
        {
            var (client, options) = Build(model, modelId, Variant.Context, ContextOptions(maxContext), maxContext);
            using (client)
            {
                await client.GetResponseAsync(question.ToMessages(), options);
            }
        }

        private static double Price(Arguments arguments, string name) =>
            double.Parse(arguments.Required(name), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Keeps every request body. Offline it answers first with a search, then with text. With forward it sends the
    /// request on to the API and keeps the response too.
    /// </summary>
    internal sealed class CaptureHandler(bool forward) : DelegatingHandler(new HttpClientHandler())
    {
        public List<string> Bodies { get; } = [];

        public List<string> Responses { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (forward)
            {
                var real = await base.SendAsync(request, cancellationToken);
                var text = await real.Content.ReadAsStringAsync(cancellationToken);
                Responses.Add(text);
                real.Content = new StringContent(text, System.Text.Encoding.UTF8, "application/json");
                return real;
            }

            var content = Bodies.Count == 1
                ? """[{"type":"tool_use","id":"toolu_1","name":"context_search","input":{"query":"bike"}}]"""
                : """[{"type":"text","text":"An answer."}]""";
            var stop = Bodies.Count == 1 ? "tool_use" : "end_turn";
            var json = $$$"""{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":{{{content}}},"stop_reason":"{{{stop}}}","stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}""";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>A model stand-in for the prefix check: searches once, then answers, and keeps every request.</summary>
    internal sealed class SearchOnceRecorder : IChatClient
    {
        public List<List<ChatMessage>> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add([.. messages]);
            var reply = Calls.Count == 1
                ? new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call-1", "context_search", new Dictionary<string, object?> { ["query"] = "the" })])
                : new ChatMessage(ChatRole.Assistant, "An answer.");
            return Task.FromResult(new ChatResponse(reply));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(System.Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>A summarizer stand-in for the checks with no API call: it answers with an eighth of the block.</summary>
    internal sealed class EighthSummarizer : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var text = messages.Last().Text;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text[..(text.Length / 8)])));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(System.Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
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
