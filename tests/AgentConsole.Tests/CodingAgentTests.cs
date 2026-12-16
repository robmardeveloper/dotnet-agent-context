using Microsoft.Extensions.AI;
using Xunit;
using static AgentConsole.Tests.ScriptedChatClient;

namespace AgentConsole.Tests;

public sealed class CodingAgentTests : IDisposable
{
    private readonly string workspace = Directory.CreateTempSubdirectory("agent-run-").FullName;

    public CodingAgentTests()
    {
        File.WriteAllText(Path.Combine(workspace, "Booking.cs"), "int Hours = 12;");
    }

    public void Dispose() => Directory.Delete(workspace, recursive: true);

    [Theory]
    [InlineData("None")]
    [InlineData("Truncate")]
    [InlineData("Context")]
    public async Task RunAsync_ToolLoop_EditsTheFileAndAddsUpTheUsage(string variantName)
    {
        var variant = Enum.Parse<Variant>(variantName);
        using var model = new ScriptedChatClient(
            _ => Call("read_file", ("path", "Booking.cs")),
            _ => Call("replace_in_file", ("path", "Booking.cs"), ("oldText", "12"), ("newText", "24")),
            _ => Say("Changed the hours to 24."));

        var result = await CodingAgent.RunAsync(model, workspace, "Make it 24.", variant, new AgentSettings(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("int Hours = 24;", File.ReadAllText(Path.Combine(workspace, "Booking.cs")));
        Assert.True(result.Finished);
        Assert.Null(result.Error);
        Assert.Equal("Changed the hours to 24.", result.FinalAnswer);
        Assert.Equal(3, result.ModelCalls);
        Assert.Equal(6_000, result.InputTokens);
        Assert.Equal(1_500, result.CachedInputTokens);
        Assert.Equal(300, result.CacheWriteTokens);
        Assert.Equal(150, result.OutputTokens);
        Assert.Equal(3_000, result.LargestInput);
        Assert.Equal(2, result.ToolCalls);
    }

    [Fact]
    public async Task RunAsync_Context_GivesTheModelTheRestoreTools()
    {
        using var model = new ScriptedChatClient(_ => Say("Nothing to do."));

        await CodingAgent.RunAsync(model, workspace, "Look.", Variant.Context, new AgentSettings(),
            cancellationToken: TestContext.Current.CancellationToken);

        var tools = model.ReceivedOptions[0]!.Tools!.Select(t => t.Name).ToList();
        Assert.Contains("context_restore", tools);
        Assert.Contains("run_tests", tools);
    }

    [Fact]
    public async Task RunAsync_Context_CompressesOldResultsAndTheModelCanRestoreThem()
    {
        File.WriteAllText(Path.Combine(workspace, "Big.cs"), string.Join("\n", Enumerable.Range(1, 400).Select(i => $"// line {i} of a long file")));
        string? restoredId = null;
        using var model = new ScriptedChatClient(
            _ => Call("read_file", ("path", "Big.cs")),
            _ => Call("read_file", ("path", "Big.cs")),
            _ => Call("read_file", ("path", "Big.cs")),
            _ => Call("read_file", ("path", "Big.cs")),
            _ => Call("read_file", ("path", "Big.cs")),
            history =>
            {
                // The oldest read was compressed: ask for it back by its id.
                var summary = history.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                    .Select(r => r.Result?.ToString() ?? "").First(text => text.StartsWith("[ctx-", StringComparison.Ordinal));
                restoredId = summary[1..summary.IndexOf(']', StringComparison.Ordinal)];
                return Call("context_restore", ("id", restoredId));
            },
            _ => Say("Done."));
        // The scripted usage is low, so the counter calibrates its estimates down to about half: a low limit.
        var settings = new AgentSettings { MaxContextTokens = 6_000, CompressInBlocksOf = 2_000 };

        var result = await CodingAgent.RunAsync(model, workspace, "Read it.", Variant.Context, settings,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Compressions > 0);
        Assert.Equal(1, result.Restores);
        Assert.NotNull(restoredId);
        var restored = model.Received[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last();
        // The file is bigger than a part at this limit: the first part comes back and says where the next starts.
        var text = restored.Result?.ToString();
        Assert.Contains("// line 1 of a long file", text, StringComparison.Ordinal);
        Assert.Contains($"Call context_restore with id \"{restoredId}\" and fromLine ", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ModelFails_ReportsTheError()
    {
        using var model = new ScriptedChatClient(_ => throw new InvalidOperationException("overloaded"));

        var result = await CodingAgent.RunAsync(model, workspace, "Look.", Variant.None, new AgentSettings(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Finished);
        Assert.Equal("InvalidOperationException: overloaded", result.Error);
    }
}
