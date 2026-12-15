using Microsoft.Extensions.AI;
using Xunit;

namespace AgentConsole.Tests;

public sealed class TruncatingChatClientTests
{
    // About 1,000 tokens with the library's estimate of 4 characters per token.
    private static readonly string LongResult = new('x', 4_000);

    [Fact]
    public void Truncate_UnderTheLimit_KeepsEverything()
    {
        var messages = History(pairs: 2);

        var kept = Truncate(messages, maxContextTokens: 10_000);

        Assert.Equal(messages, kept);
    }

    [Fact]
    public void Truncate_OverTheLimit_KeepsTheTaskAndTheNewestCallsWithTheirResults()
    {
        var messages = History(pairs: 5);

        var kept = Truncate(messages, maxContextTokens: 2_500);

        Assert.Equal([messages[0], .. messages[^4..]], kept);
        Assert.Equal(ChatRole.Assistant, kept[1].Role);
    }

    [Fact]
    public void Truncate_NewestResultAloneIsOverTheLimit_KeepsItWithItsCall()
    {
        var messages = History(pairs: 3);

        var kept = Truncate(messages, maxContextTokens: 500);

        Assert.Equal([messages[0], messages[^2], messages[^1]], kept);
    }

    private static List<ChatMessage> Truncate(List<ChatMessage> messages, int maxContextTokens)
    {
        // A correction of 1, so the sizes above hold: the default starts higher, to be safe before real usage arrives.
        using var client = new TruncatingChatClient(
            new ScriptedChatClient(), maxContextTokens, new DotnetAgentContext.EstimatingTokenCounter(initialCorrection: 1));
        return client.Truncate(messages, options: null);
    }

    // The task, then pairs of an assistant message calling a tool and the tool's long result.
    private static List<ChatMessage> History(int pairs)
    {
        List<ChatMessage> messages = [new(ChatRole.User, "Fix the failing tests.")];
        for (var i = 0; i < pairs; i++)
        {
            var callId = $"call-{i}";
            messages.Add(new(ChatRole.Assistant, [new FunctionCallContent(callId, "read_file")]));
            messages.Add(new(ChatRole.Tool, [new FunctionResultContent(callId, LongResult)]));
        }

        return messages;
    }
}
