using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AgentConsole;

/// <summary>
/// Sits right above the model and adds up what every call really cost: input, cache reads and writes, and output.
/// It also keeps the largest input of any single call, which is how big the context got.
/// </summary>
internal sealed class UsageTally(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    /// <summary>The key the Anthropic client uses for tokens written to the cache.</summary>
    public const string CacheWriteKey = "CacheCreationInputTokens";

    private readonly Lock gate = new();

    public int Calls { get; private set; }

    public long InputTokens { get; private set; }

    public long CachedInputTokens { get; private set; }

    public long CacheWriteTokens { get; private set; }

    public long OutputTokens { get; private set; }

    public long LargestInput { get; private set; }

    /// <summary>
    /// Prices one call from its usage, when set. Some prices depend on the size of each request (Claude Haiku 5.5 charges
    /// more for prompts over 100,000 tokens), so the cost must be added call by call, not worked out from the totals.
    /// </summary>
    public Func<UsageDetails, double>? Pricer { get; init; }

    /// <summary>The cost of every call so far, priced one by one with <see cref="Pricer"/>. Zero without one.</summary>
    public double CostUsd { get; private set; }

    /// <summary>One line per call: what was sent, by kind, in characters, and the input tokens it cost.</summary>
    public List<CallShape> Shapes { get; } = [];

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var response = await base.GetResponseAsync(sent, options, cancellationToken).ConfigureAwait(false);
        Add(response.Usage);
        Record(sent, response.Usage);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        UsageDetails? usage = null;
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            usage = update.Contents.OfType<UsageContent>().LastOrDefault()?.Details ?? usage;
            yield return update;
        }

        Add(usage);
    }

    private void Record(IReadOnlyList<ChatMessage> sent, UsageDetails? usage)
    {
        var contents = sent.SelectMany(m => m.Contents).ToList();
        var results = contents.OfType<FunctionResultContent>().Select(r => r.Result?.ToString()?.Length ?? 0).ToList();
        var shape = new CallShape(
            usage?.InputTokenCount ?? 0,
            sent.Count,
            contents.OfType<TextContent>().Sum(t => t.Text.Length),
            contents.OfType<FunctionCallContent>().Sum(c => System.Text.Json.JsonSerializer.Serialize(c.Arguments).Length),
            results.Sum(),
            results.Count == 0 ? 0 : results.Max(),
            results.Count);
        lock (gate)
        {
            Shapes.Add(shape);
            if (shape.InputTokens >= LargestInput)
            {
                // What filled the biggest request, item by item: kind, size and the start of the text.
                LargestRequest = [.. sent.SelectMany(m => m.Contents.Select(c => Describe(m.Role, c)))];
            }
        }
    }

    public List<string> LargestRequest { get; private set; } = [];

    private static string Describe(ChatRole role, AIContent content)
    {
        var (kind, text) = content switch
        {
            TextContent t => ("text", t.Text),
            TextReasoningContent r => ("reasoning", r.Text),
            FunctionCallContent c => ("call " + c.Name, System.Text.Json.JsonSerializer.Serialize(c.Arguments)),
            FunctionResultContent r => ("result", r.Result?.ToString() ?? ""),
            var other => (other.GetType().Name, ""),
        };
        var start = text.Length > 90 ? text[..90] : text;
        return $"{role} {kind} {text.Length}: {start.ReplaceLineEndings(" ")}";
    }

    internal void Add(UsageDetails? usage)
    {
        lock (gate)
        {
            Calls++;
            if (usage is null)
            {
                return;
            }

            var input = usage.InputTokenCount ?? 0;
            InputTokens += input;
            CachedInputTokens += usage.CachedInputTokenCount ?? 0;
            CacheWriteTokens += usage.AdditionalCounts?.GetValueOrDefault(CacheWriteKey) ?? 0;
            OutputTokens += usage.OutputTokenCount ?? 0;
            LargestInput = Math.Max(LargestInput, input);
            CostUsd += Pricer?.Invoke(usage) ?? 0;
        }
    }
}

/// <summary>What one call sent, in characters by kind, and what it cost in input tokens. For diagnosing the bench.</summary>
internal sealed record CallShape(
    long InputTokens, int Messages, int TextChars, int CallArgumentChars, int ResultChars, int LargestResultChars, int Results);
