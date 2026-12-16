using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentConsole;
using Anthropic;
using DotnetAgentContext;
using Microsoft.Extensions.AI;

namespace MemoryBench;

/// <summary>
/// One long history of MemoryAgentBench's LongMemEval (S*) part: many LongMemEval histories joined into one, about
/// 520,000 real tokens, and the 60 questions asked about it. bench/memory/mab-convert.py writes the file.
/// </summary>
internal sealed record MabContext(string Id, IReadOnlyList<Question> Questions);

/// <summary>Per-call prices, with a higher tier for long prompts, as Claude Haiku 5.5 and gpt-6-luna charge.</summary>
/// <remarks>
/// A request whose prompt (input, cache reads and cache writes together) is over <see cref="LongFrom"/> tokens pays
/// its prompt prices times <see cref="LongFactor"/> and its output price times <see cref="LongOutFactor"/>. Claude
/// Haiku 5.5 uses one factor for both (5), gpt-6-luna two (2 and 1.5). Each request is priced on its own.
/// </remarks>
internal sealed record Prices(double In, double Read, double Write, double Out, long LongFrom, double LongFactor, double LongOutFactor)
{
    public static Prices From(Arguments arguments) => new(
        Number(arguments, "input-per-mtok"), Number(arguments, "cache-read-per-mtok"),
        Number(arguments, "cache-write-per-mtok"), Number(arguments, "output-per-mtok"),
        (long)Number(arguments, "long-prompt-from"), Number(arguments, "long-price-factor"),
        arguments.Optional("long-output-factor") is { } output
            ? double.Parse(output, CultureInfo.InvariantCulture)
            : Number(arguments, "long-price-factor"));

    public double Of(UsageDetails? usage)
    {
        if (usage is null)
        {
            return 0;
        }

        var input = usage.InputTokenCount ?? 0;
        var cached = usage.CachedInputTokenCount ?? 0;
        var written = usage.AdditionalCounts?.GetValueOrDefault(UsageTally.CacheWriteKey) ?? 0;
        var isLong = input > LongFrom;
        return (((isLong ? LongFactor : 1) * (((input - cached - written) * In) + (cached * Read) + (written * Write)))
            + ((isLong ? LongOutFactor : 1) * (usage.OutputTokenCount ?? 0) * Out)) / 1e6;
    }

    private static double Number(Arguments arguments, string name) =>
        double.Parse(arguments.Required(name), CultureInfo.InvariantCulture);
}

internal static class Mab
{
    public static async Task<List<MabContext>> ReadAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        var root = await JsonSerializer.DeserializeAsync<JsonElement>(stream);
        var contexts = new List<MabContext>();
        foreach (var context in root.EnumerateArray())
        {
            var sessions = context.GetProperty("sessions").EnumerateArray().ToList();
            var dates = sessions.Select(s => s.GetProperty("date").GetString()!).ToList();
            var turns = sessions.Select(s => (IReadOnlyList<Turn>)[.. s.GetProperty("turns").EnumerateArray()
                .Select(t => new Turn(t.GetProperty("role").GetString()!, t.GetProperty("content").GetString() ?? ""))]).ToList();
            var questions = context.GetProperty("questions").EnumerateArray().Select(q => new Question(
                q.GetProperty("id").GetString()!, q.GetProperty("type").GetString()!, q.GetProperty("question").GetString()!,
                q.GetProperty("answer").GetString()!, q.GetProperty("date").GetString()!, dates, turns)).ToList();
            contexts.Add(new MabContext(context.GetProperty("id").GetString()!, questions));
        }

        return contexts;
    }

    /// <summary>
    /// Every question of every history, with the whole history (none) and with this library's summaries (summary).
    /// The questions of a history are independent, as in MemoryAgentBench: each one gets the history and the question
    /// alone. The history is the same for all 60, so a cache breakpoint at its end lets every question after the first
    /// read it from the prompt cache, for both variants. The summary variant keeps one store per history, so its
    /// summaries are written on the first question and reused by the other 59, as in a long conversation.
    /// </summary>
    public static async Task<int> RunAsync(Arguments arguments, string data, int maxContext)
    {
        var output = arguments.Required("out");
        var budget = double.Parse(arguments.Required("budget"), CultureInfo.InvariantCulture);
        var prices = Prices.From(arguments);
        var variants = (arguments.Optional("variants") ?? "summary,none").Split(',')
            .Select(v => Enum.Parse<Variant>(v, ignoreCase: true)).ToList();
        var modelId = arguments.Optional("model") ?? "claude-haiku-5-5";
        var only = arguments.Optional("contexts")?.Split(',').ToHashSet();
        var perContext = int.Parse(arguments.Optional("per-context") ?? "60", CultureInfo.InvariantCulture);
        // With --dry-run yes no request leaves the machine: a stand-in for the API answers, with a simulated prompt
        // cache, so the run shows what it would send, what the cache would save and what it would cost.
        var dryRun = arguments.Optional("dry-run") == "yes";
        // Microsoft's reducer keeps the newest messages and folds the rest into one summary: with 60 and 30 it keeps
        // between 60 and 90 messages, about 25,000 to 37,000 tokens here, the size of this library's summary variant.
        var reducerTarget = int.Parse(arguments.Optional("reducer-target") ?? "60", CultureInfo.InvariantCulture);
        var reducerThreshold = int.Parse(arguments.Optional("reducer-threshold") ?? "30", CultureInfo.InvariantCulture);

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var done = File.Exists(output)
            ? File.ReadAllLines(output).Where(l => l.Length > 0).Select(line => JsonSerializer.Deserialize<Row>(line, json)!).ToList()
            : [];
        var spent = done.Sum(row => row.CostUsd + row.JudgeCostUsd);

        // With --provider openai the answers and the summaries go to OpenAI. The judge stays Claude Haiku 5.5 with the
        // same prompts, so the scores sit beside the Claude runs. Its prompts are short, where both price lists match.
        var provider = arguments.Optional("provider") ?? "anthropic";
        if (provider == "openai" && dryRun)
        {
            throw new InvalidOperationException("--dry-run only stands in for the Anthropic API.");
        }

        HttpMessageHandler transport = dryRun ? new FakeAnthropicHandler() : new HttpClientHandler();
        var http = new HttpClient(new CacheBreakpointHandler(transport)) { Timeout = TimeSpan.FromMinutes(10) };
        var client = dryRun ? new AnthropicClient { ApiKey = "not-a-key", HttpClient = http } : new AnthropicClient { HttpClient = http };
        using var anthropic = client.AsIChatClient(Bench.JudgeModel, Bench.MaxOutputTokens);
        using var model = provider switch
        {
            "anthropic" => client.AsIChatClient(modelId, Bench.MaxOutputTokens),
            "openai" => OpenAIBench.Create(modelId, arguments.Optional("endpoint") ?? "https://api.openai.com/v1"),
            _ => throw new ArgumentException($"Unknown provider {provider}."),
        };
        var judge = provider == "anthropic" ? null : anthropic;

        foreach (var context in await ReadAsync(data))
        {
            if (only is not null && !only.Contains(context.Id))
            {
                continue;
            }

            // One store and one token estimate per history and variant, kept across its questions.
            var store = new InMemoryContextStore();
            var counter = new EstimatingTokenCounter();
            // The reducer's history is made once per history and charged to the first question that uses it.
            List<ChatMessage>? reduced = null;
            (int Calls, double Cost)? reduction = null;
            foreach (var question in context.Questions.Take(perContext))
            {
                foreach (var variant in variants)
                {
                    if (done.Any(row => row.Id == question.Id && row.Variant == variant.ToString() && row.Context == context.Id))
                    {
                        continue;
                    }

                    if (spent >= budget)
                    {
                        Console.WriteLine($"Budget of ${budget} reached at ${spent:F3}. Stopping.");
                        return 0;
                    }

                    if (variant == Variant.Reducer && reduced is null)
                    {
                        (reduced, var calls, var cost) = await ReduceAsync(model, prices, question, reducerTarget, reducerThreshold);
                        reduction = (calls, cost);
                        Console.WriteLine($"{context.Id} reduced to {reduced.Count} messages with {calls} summaries, ${cost:F4}. "
                            + $"System messages at: {string.Join(",", reduced.Select((m, i) => (m, i)).Where(x => x.m.Role == ChatRole.System).Select(x => x.i))}");
                    }

                    var row = await Bench.AnswerAsync(model, modelId, question, variant, maxContext, counter, prices,
                        variant is Variant.Summary or Variant.Recall ? store : null,
                        variant == Variant.Reducer ? reduced : null, judge) with
                    { Context = context.Id };
                    if (variant == Variant.Reducer && reduction is { } made)
                    {
                        row = row with
                        {
                            CostUsd = Math.Round(row.CostUsd + made.Cost, 5),
                            SummaryCalls = row.SummaryCalls + made.Calls,
                            SummaryCostUsd = Math.Round(row.SummaryCostUsd + made.Cost, 5),
                        };
                        reduction = null;
                    }

                    spent += row.CostUsd + row.JudgeCostUsd;
                    if (row.Error is not null)
                    {
                        Console.WriteLine($"{context.Id} {question.Id} {variant} failed: {row.Error}. Stopping. Spent about ${spent:F3} so far.");
                        return 1;
                    }

                    File.AppendAllText(output, JsonSerializer.Serialize(row, json) + Environment.NewLine);
                    Console.WriteLine($"{context.Id} {question.Id} {variant} correct={row.Correct} input={row.InputTokens} "
                        + $"cached={row.CachedInputTokens} written={row.CacheWriteTokens} cost={row.CostUsd:F4} total={spent:F3}");
                }
            }
        }

        return 0;
    }

    /// <summary>
    /// The history as Microsoft's SummarizingChatReducer leaves it in a live chat: the messages arrive one at a time and
    /// the reducer runs whenever there are more than it allows, folding the oldest ones and its last summary into a new
    /// summary. Its own prompt and settings, as it ships, only the two counts are chosen.
    /// </summary>
    internal static async Task<(List<ChatMessage> Messages, int Calls, double Cost)> ReduceAsync(
        IChatClient model, Prices prices, Question question, int target, int threshold)
    {
        var tally = new UsageTally(new SystemAsUserClient(model)) { Pricer = prices.Of };
#pragma warning disable MEAI001 // Experimental in Microsoft.Extensions.AI.
        var reducer = new SummarizingChatReducer(tally, target, threshold);
#pragma warning restore MEAI001
        var history = question.ToMessages();
        history.RemoveAt(history.Count - 1);
        var messages = new List<ChatMessage>();
        foreach (var message in history)
        {
            messages.Add(message);
            if (messages.Count > target + threshold)
            {
                messages = [.. await reducer.ReduceAsync(messages, CancellationToken.None)];
            }
        }

        return (messages, tally.Calls, tally.CostUsd);
    }
}

/// <summary>
/// The reducer sends its instructions as a system message after the conversation. The Messages API takes system text
/// only at the front, and the conversation must end with a user message. So a system message that comes after the
/// conversation has started is sent as a user message in the same place. The text and its order stay the same.
/// </summary>
internal sealed class SystemAsUserClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var started = false;
        var sent = new List<ChatMessage>();
        foreach (var message in messages)
        {
            if (message.Role != ChatRole.System)
            {
                started = true;
            }

            sent.Add(started && message.Role == ChatRole.System ? new ChatMessage(ChatRole.User, message.Contents) : message);
        }

        return base.GetResponseAsync(sent, options, cancellationToken);
    }
}

/// <summary>
/// Puts a cache breakpoint on the last message before the question, so the next question, which shares the whole
/// history up to there, reads it from the prompt cache. Without it the cache is written only at the end of the
/// request, after the question, and no other question ever starts like that.
/// </summary>
/// <remarks>
/// The question is the last user message that starts with "[Today is". Messages after it are tool calls and results
/// of the same question, which the automatic breakpoint at the end of the request already covers.
/// </remarks>
internal sealed class CacheBreakpointHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public const string QuestionMark = "[Today is ";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is not null && request.RequestUri?.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal) == true)
        {
            var body = JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!;
            if (AddBreakpoint(body))
            {
                var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                request.Content = content;
            }
        }

        return await base.SendAsync(request, cancellationToken);
    }

    internal static bool AddBreakpoint(JsonNode body)
    {
        if (body["messages"] is not JsonArray messages)
        {
            return false;
        }

        var question = -1;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if ((string?)messages[i]!["role"] == "user" && TextOf(messages[i]!).StartsWith(QuestionMark, StringComparison.Ordinal))
            {
                question = i;
                break;
            }
        }

        if (question <= 0)
        {
            return false;
        }

        var before = messages[question - 1]!;
        if (before["content"] is JsonValue text)
        {
            before["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = (string?)text });
        }

        if (before["content"] is not JsonArray { Count: > 0 } blocks)
        {
            return false;
        }

        blocks[^1]!["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        return true;
    }

    internal static string TextOf(JsonNode message) => message["content"] switch
    {
        JsonValue value => (string?)value ?? "",
        JsonArray blocks => blocks.FirstOrDefault(b => (string?)b?["type"] == "text")?["text"]?.GetValue<string>() ?? "",
        _ => "",
    };
}

/// <summary>
/// A stand-in for the Messages API, for the dry run: it answers summaries, questions and grades without a model, and
/// counts tokens and the prompt cache the way the API does, so the run can be priced before it is paid for.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Tokens are characters divided by <see cref="CharactersPerToken"/>, measured on our LongMemEval runs (none's
/// real input tokens against the characters of its histories).</item>
/// <item>The cache follows the API's rules: the prefix is the tools, then the system prompt, then the messages, block
/// by block. It is written at each breakpoint (a block with cache_control, and the last block when the request has
/// cache_control at the top). A request reads the longest prefix written before that ends at one of its breakpoints
/// or up to 20 blocks before one. The 5-minute lifetime is not simulated.</item>
/// <item>A summary is the first <see cref="SummaryShare"/> of the block, the share our real summaries had.</item>
/// <item>The first call of a question with tools searches once in <see cref="SearchShare"/> of the questions, the
/// share seen in the 50 LongMemEval questions, then it answers.</item>
/// </list>
/// </remarks>
internal sealed class FakeAnthropicHandler : HttpMessageHandler
{
    public const double CharactersPerToken = 2.94;
    public const double SummaryShare = 0.24;

    /// <summary>A merge of summaries is the first third of them, what the merge rules ask for.</summary>
    public const double MergeShare = 0.33;
    public const double SearchShare = 0.36;
    private const int Lookback = 20;

    private readonly HashSet<string> cache = [];
    private readonly Lock gate = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
        var blocks = Blocks(body);
        var tokens = blocks.Select(b => (long)Math.Ceiling(b.Length / CharactersPerToken)).ToList();
        var breakpoints = Breakpoints(body, blocks.Count);
        var (read, written) = Cache(blocks, tokens, breakpoints);
        var total = tokens.Sum();

        var system = SystemText(body);
        var messages = (JsonArray)body["messages"]!;

        // The same request rules as the real API, so a rehearsal fails where a paid run would.
        for (var i = 0; i < messages.Count; i++)
        {
            if ((string?)messages[i]!["role"] == "system" && (i == 0 || (string?)messages[i - 1]!["role"] != "user"))
            {
                return BadRequest($"messages.{i}: role 'system' must follow a 'user' message");
            }
        }

        if ((string?)messages[^1]!["role"] != "user")
        {
            return BadRequest("This model does not support assistant message prefill. The conversation must end with a user message.");
        }
        string content, stop;
        long output;
        if (system.Contains("You summarize a part of a conversation", StringComparison.Ordinal))
        {
            var text = CacheBreakpointHandler.TextOf(messages[^1]!);
            var summary = text[..(int)(text.Length * SummaryShare)];
            content = Text(summary);
            stop = "end_turn";
            output = (long)(summary.Length / CharactersPerToken);
        }
        else if (system.Contains("You merge consecutive summaries", StringComparison.Ordinal))
        {
            var text = CacheBreakpointHandler.TextOf(messages[^1]!);
            var merged = text[..(int)(text.Length * MergeShare)];
            content = Text(merged);
            stop = "end_turn";
            output = (long)(merged.Length / CharactersPerToken);
        }
        else if (body["tools"] is JsonArray { Count: > 0 } && !messages.Any(m => m!.ToJsonString().Contains("\"tool_result\"", StringComparison.Ordinal))
            && Searches(body))
        {
            content = """[{"type":"tool_use","id":"toolu_1","name":"context_search","input":{"query":"the"}}]""";
            stop = "tool_use";
            output = 30;
        }
        else if (CacheBreakpointHandler.TextOf(messages[^1]!).Contains("Answer yes or no only", StringComparison.Ordinal))
        {
            content = Text("yes");
            stop = "end_turn";
            output = 1;
        }
        else
        {
            // About the length of a real short answer.
            content = Text("An answer of about the usual length, a sentence or two, with the fact asked for and nothing else.");
            stop = "end_turn";
            output = 40;
        }

        var usage = $$"""{"input_tokens":{{total - read - written}},"cache_read_input_tokens":{{read}},"cache_creation_input_tokens":{{written}},"output_tokens":{{output}}}""";
        var json = $$"""{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":{{content}},"stop_reason":"{{stop}}","stop_sequence":null,"usage":{{usage}}}""";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private static HttpResponseMessage BadRequest(string message) =>
        new(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                new JsonObject
                {
                    ["type"] = "error",
                    ["error"] = new JsonObject { ["type"] = "invalid_request_error", ["message"] = message },
                }.ToJsonString(),
                Encoding.UTF8, "application/json"),
        };

    private (long Read, long Written) Cache(List<string> blocks, List<long> tokens, List<int> breakpoints)
    {
        if (breakpoints.Count == 0)
        {
            return (0, 0);
        }

        // keys[i] stands for the prefix that ends with block i.
        var keys = new string[blocks.Count];
        var running = "";
        for (var i = 0; i < blocks.Count; i++)
        {
            running = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(running + "\u0000" + blocks[i])));
            keys[i] = running;
        }

        lock (gate)
        {
            var hit = -1;
            foreach (var point in breakpoints)
            {
                for (var i = point; i >= Math.Max(0, point - Lookback); i--)
                {
                    if (cache.Contains(keys[i]))
                    {
                        hit = Math.Max(hit, i);
                        break;
                    }
                }
            }

            var read = hit < 0 ? 0 : tokens.Take(hit + 1).Sum();
            var last = breakpoints.Max();
            var written = last > hit ? tokens.Skip(hit + 1).Take(last - hit).Sum() : 0;
            foreach (var point in breakpoints)
            {
                cache.Add(keys[point]);
            }

            return (read, written);
        }
    }

    // The prompt in the order the cache sees it: tools, system, then every content block of every message.
    private static List<string> Blocks(JsonNode body)
    {
        var blocks = new List<string>();
        if (body["tools"] is JsonArray tools)
        {
            blocks.AddRange(tools.Select(t => t!.ToJsonString()));
        }

        blocks.Add(SystemText(body));
        foreach (var message in (JsonArray)body["messages"]!)
        {
            switch (message!["content"])
            {
                case JsonValue value:
                    blocks.Add((string?)value ?? "");
                    break;
                case JsonArray contents:
                    blocks.AddRange(contents.Select(c => (string?)c!["text"] ?? WithoutCacheControl(c!)));
                    break;
            }
        }

        return blocks;
    }

    private static string WithoutCacheControl(JsonNode block)
    {
        var copy = block.DeepClone().AsObject();
        copy.Remove("cache_control");
        return copy.ToJsonString();
    }

    private static List<int> Breakpoints(JsonNode body, int count)
    {
        var points = new List<int>();
        var index = body["tools"] is JsonArray tools ? tools.Count : 0;
        index++; // the system prompt
        foreach (var message in (JsonArray)body["messages"]!)
        {
            if (message!["content"] is JsonArray contents)
            {
                foreach (var block in contents)
                {
                    if (block!["cache_control"] is not null)
                    {
                        points.Add(index);
                    }

                    index++;
                }
            }
            else
            {
                index++;
            }
        }

        if (body["cache_control"] is not null)
        {
            points.Add(count - 1);
        }

        return [.. points.Distinct().Order()];
    }

    private static string SystemText(JsonNode body) => body["system"] switch
    {
        JsonValue value => (string?)value ?? "",
        JsonArray blocks => string.Concat(blocks.Select(b => (string?)b!["text"] ?? "")),
        _ => "",
    };

    // Whether this question searches first, the same for every run: a hash of the question picks it.
    private static bool Searches(JsonNode body)
    {
        var messages = (JsonArray)body["messages"]!;
        var question = messages.Select(m => CacheBreakpointHandler.TextOf(m!))
            .LastOrDefault(t => t.StartsWith(CacheBreakpointHandler.QuestionMark, StringComparison.Ordinal)) ?? "";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(question));
        return BitConverter.ToUInt16(hash, 0) / 65536.0 < SearchShare;
    }

    private static string Text(string text) => "[" + new JsonObject { ["type"] = "text", ["text"] = text }.ToJsonString() + "]";
}
