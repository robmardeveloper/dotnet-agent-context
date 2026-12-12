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

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        Add(response.Usage);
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
        }
    }
}
