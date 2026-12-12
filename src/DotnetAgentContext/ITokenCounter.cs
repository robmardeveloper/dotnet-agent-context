using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>
/// Estimates how many input tokens a request will use. Context management decides when to compress with this number,
/// so it only needs to be close, not exact.
/// </summary>
public interface ITokenCounter
{
    /// <summary>Estimated input tokens for <paramref name="messages"/>, plus the instructions and tools in <paramref name="options"/>.</summary>
    int CountTokens(IEnumerable<ChatMessage> messages, ChatOptions? options = null);

    /// <summary>
    /// Learns from a real request: the provider reported <paramref name="actualInputTokens"/> for these messages and
    /// options. Counters that cannot learn can ignore it.
    /// </summary>
    void Observe(IEnumerable<ChatMessage> messages, ChatOptions? options, long actualInputTokens);
}
