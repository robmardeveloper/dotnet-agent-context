using System.Runtime.CompilerServices;
using DotnetAgentContext;
using Microsoft.Extensions.AI;

namespace AgentConsole;

/// <summary>
/// The plain way to keep an agent's context small, used as the baseline: keep the task and the newest messages
/// that fit in the token limit, and drop the rest for good. It never sends a tool result without the call that
/// asked for it, because the model's API refuses that. It uses the same token estimate as the library.
/// </summary>
/// <remarks>
/// Microsoft's MessageCountingChatReducer is not used for this: it removes every tool call and tool result,
/// so inside an agent the model would never see what its tools returned.
/// <para>
/// A counter can be passed in so that it keeps what it learned from one conversation to the next, as in an
/// application that has been running for a while.
/// </para>
/// </remarks>
internal sealed class TruncatingChatClient(IChatClient innerClient, int maxContextTokens, EstimatingTokenCounter? counter = null)
    : DelegatingChatClient(innerClient)
{
    private readonly EstimatingTokenCounter counter = counter ?? new();

    public int Truncations { get; private set; }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var kept = Truncate([.. messages], options);
        var response = await base.GetResponseAsync(kept, options, cancellationToken).ConfigureAwait(false);
        if (response.Usage?.InputTokenCount is { } actual)
        {
            counter.Observe(kept, options, actual);
        }

        return response;
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(Truncate([.. messages], options), options, cancellationToken);

    internal List<ChatMessage> Truncate(List<ChatMessage> messages, ChatOptions? options)
    {
        if (messages.Count < 3 || counter.CountTokens(messages, options) <= maxContextTokens)
        {
            return messages;
        }

        // The first message is the task: without it the agent no longer knows what it is doing.
        var task = messages[0];
        var budget = maxContextTokens - counter.CountTokens([task], options);

        // Walk back from the newest message while the messages still fit. The newest one always stays.
        var start = messages.Count - 1;
        while (start > 1 && counter.CountTokens(messages[(start - 1)..], options) <= budget)
        {
            start--;
        }

        // A tool result cannot be sent without its call. If the cut falls on one, keep the call too,
        // even if that goes a little over the limit.
        while (start > 1 && messages[start].Role == ChatRole.Tool)
        {
            start--;
        }

        Truncations++;
        return [task, .. messages[start..]];
    }
}
