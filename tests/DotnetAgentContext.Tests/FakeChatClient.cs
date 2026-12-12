using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace DotnetAgentContext.Tests;

/// <summary>A model stand-in: records what it receives and answers with a fixed reply and usage. No network.</summary>
internal sealed class FakeChatClient : IChatClient
{
    public List<List<ChatMessage>> Received { get; } = [];

    public List<ChatOptions?> ReceivedOptions { get; } = [];

    /// <summary>The input tokens the fake provider reports. Null means no usage at all.</summary>
    public Func<IReadOnlyList<ChatMessage>, long?> InputTokens { get; set; } = _ => null;

    /// <summary>Optional: decides the reply from the history, for example to call a tool.</summary>
    public Func<IReadOnlyList<ChatMessage>, ChatMessage>? Reply { get; set; }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var history = Record(messages, options);
        var response = new ChatResponse(Answer(history));
        if (InputTokens(history) is long input)
        {
            response.Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = 5 };
        }

        return Task.FromResult(response);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = Record(messages, options);
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, Answer(history).Text);
        if (InputTokens(history) is long input)
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new UsageContent(new UsageDetails { InputTokenCount = input, OutputTokenCount = 5 })],
            };
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private List<ChatMessage> Record(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var history = messages.ToList();
        Received.Add(history);
        ReceivedOptions.Add(options);
        return history;
    }

    private ChatMessage Answer(IReadOnlyList<ChatMessage> history) =>
        Reply?.Invoke(history) ?? new ChatMessage(ChatRole.Assistant, "done");
}
