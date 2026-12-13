using System.Diagnostics;
using DotnetAgentContext;
using Microsoft.Extensions.AI;

namespace AgentConsole;

/// <summary>How the agent's context is handled. The measurement compares the three.</summary>
internal enum Variant
{
    /// <summary>Nothing: the whole history goes to the model every time.</summary>
    None,

    /// <summary>The plain baseline, <see cref="TruncatingChatClient"/>: keep the task and the newest messages that fit.</summary>
    Truncate,

    /// <summary>This library.</summary>
    Context,
}

internal sealed record AgentSettings
{
    public int MaxIterations { get; init; } = 40;

    public int MaxContextTokens { get; init; } = 30_000;

    public int CompressInBlocksOf { get; init; } = 8_000;
}

/// <summary>What one run of the agent did and cost.</summary>
internal sealed record RunResult(
    string Variant,
    bool Finished,
    string? Error,
    string? FinalAnswer,
    int ModelCalls,
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long LargestInput,
    int ToolCalls,
    int Compressions,
    int Restores,
    int Searches,
    int Truncations,
    int TestRuns,
    int RepeatedTestRuns,
    int RepeatedReads,
    double Seconds,
    IReadOnlyList<CallShape> Calls,
    IReadOnlyList<string> LargestRequest);

/// <summary>A small coding agent: one task, the coding tools and a tool loop, with the chosen context handling.</summary>
internal static class CodingAgent
{
    public const string Instructions = """
        You are a coding agent working on a .NET solution. Use the tools to look at the code, change it and run the
        tests. Make the smallest change that does the task. Do not change existing tests unless the task asks for it.
        When the task is done and all tests pass, answer with one short paragraph saying what you changed.
        """;

    public static async Task<RunResult> RunAsync(
        IChatClient model,
        string workspace,
        string task,
        Variant variant,
        AgentSettings settings,
        ChatOptions? baseOptions = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var tally = new UsageTally(model);
        var context = new ContextManagementOptions
        {
            MaxContextTokens = settings.MaxContextTokens,
            CompressInBlocksOf = settings.CompressInBlocksOf,
        };

        var builder = new ChatClientBuilder(tally).UseFunctionInvocation(configure: invoker =>
        {
            invoker.MaximumIterationsPerRequest = settings.MaxIterations;
            invoker.IncludeDetailedErrors = true;
            if (variant == Variant.Context)
            {
                invoker.AdditionalTools = [.. context.Tools];
            }
        });
        TruncatingChatClient? truncating = null;
        builder = variant switch
        {
            Variant.Context => builder.UseContextManagement(context),
            Variant.Truncate => builder.Use(inner => truncating = new TruncatingChatClient(inner, settings.MaxContextTokens)),
            _ => builder,
        };

        var options = baseOptions?.Clone() ?? new ChatOptions();
        options.Instructions = Instructions;
        var tools = new CodingTools(workspace);
        options.Tools = [.. tools.All()];

        using var agent = builder.Build();
        ChatResponse? response = null;
        string? error = null;
        try
        {
            response = await agent.GetResponseAsync([new ChatMessage(ChatRole.User, task)], options, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            error = $"{exception.GetType().Name}: {exception.Message}";
        }

        var calls = response?.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList() ?? [];
        return new RunResult(
            variant.ToString(),
            Finished: response is not null && response.FinishReason != ChatFinishReason.ToolCalls,
            error,
            response?.Text,
            tally.Calls,
            tally.InputTokens,
            tally.CachedInputTokens,
            tally.CacheWriteTokens,
            tally.OutputTokens,
            tally.LargestInput,
            calls.Count,
            context.Store.All().Count,
            calls.Count(c => c.Name == "context_restore"),
            calls.Count(c => c.Name == "context_search"),
            truncating?.Truncations ?? 0,
            tools.TestRuns,
            tools.RepeatedTestRuns,
            tools.RepeatedReads,
            Math.Round(stopwatch.Elapsed.TotalSeconds, 1),
            tally.Shapes,
            tally.LargestRequest);
    }
}
