using Microsoft.Extensions.AI;

namespace AgentConsole.Tests;

/// <summary>A model stand-in that plays a fixed script of replies and reports usage. No network.</summary>
internal sealed class ScriptedChatClient(params Func<IReadOnlyList<ChatMessage>, ChatMessage>[] script) : IChatClient
{
    private int step;

    public List<List<ChatMessage>> Received { get; } = [];

    public List<ChatOptions?> ReceivedOptions { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var history = messages.ToList();
        Received.Add(history);
        ReceivedOptions.Add(options);
        var reply = script[Math.Min(step++, script.Length - 1)](history);
        return Task.FromResult(new ChatResponse(reply)
        {
            FinishReason = reply.Contents.OfType<FunctionCallContent>().Any() ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop,
            Usage = new UsageDetails
            {
                InputTokenCount = 1_000 * step,
                CachedInputTokenCount = 500,
                OutputTokenCount = 50,
                AdditionalCounts = new() { ["CacheCreationInputTokens"] = 100 },
            },
        });
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    public static ChatMessage Call(string name, params (string Key, object? Value)[] arguments) =>
        new(ChatRole.Assistant,
            [new FunctionCallContent($"call-{Guid.NewGuid():N}", name, arguments.ToDictionary(a => a.Key, a => a.Value))]);

    public static ChatMessage Say(string text) => new(ChatRole.Assistant, text);
}
