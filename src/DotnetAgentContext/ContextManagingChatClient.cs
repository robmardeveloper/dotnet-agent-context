using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>
/// Sits in the <see cref="IChatClient"/> pipeline and manages the conversation context before each call.
/// It measures every request with the <see cref="ContextManagementOptions.TokenCounter"/> and teaches the counter
/// with the usage the provider reports back.
/// </summary>
public sealed class ContextManagingChatClient : DelegatingChatClient
{
    private readonly ContextManagementOptions options;

    /// <summary>Wraps <paramref name="innerClient"/>.</summary>
    public ContextManagingChatClient(IChatClient innerClient, ContextManagementOptions? options = null)
        : base(innerClient)
    {
        this.options = options ?? new ContextManagementOptions();
    }

    /// <summary>The counter in use, already corrected by the responses seen so far.</summary>
    public ITokenCounter TokenCounter => options.TokenCounter;

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var history = Materialize(messages);
        var response = await base.GetResponseAsync(history, options, cancellationToken).ConfigureAwait(false);
        Learn(history, options, response.Usage);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = Materialize(messages);
        UsageDetails? usage = null;
        await foreach (var update in base.GetStreamingResponseAsync(history, options, cancellationToken).ConfigureAwait(false))
        {
            // Usage usually comes in the last update. Keep the latest one seen.
            foreach (var content in update.Contents)
            {
                if (content is UsageContent usageContent)
                {
                    usage = usageContent.Details;
                }
            }

            yield return update;
        }

        Learn(history, options, usage);
    }

    private void Learn(IReadOnlyList<ChatMessage> history, ChatOptions? chatOptions, UsageDetails? usage)
    {
        if (usage?.InputTokenCount is long input)
        {
            this.options.TokenCounter.Observe(history, chatOptions, input);
        }
    }

    // The history is read more than once, so a lazy sequence must not be enumerated twice.
    private static IReadOnlyList<ChatMessage> Materialize(IEnumerable<ChatMessage> messages) =>
        messages as IReadOnlyList<ChatMessage> ?? [.. messages];
}
