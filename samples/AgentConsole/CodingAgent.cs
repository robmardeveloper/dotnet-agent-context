using System.Diagnostics;
using DotnetAgentContext;
using Microsoft.Extensions.AI;

namespace AgentConsole;

/// <summary>How the agent's context is handled. The measurement compares the three.</summary>
internal enum Variant
{
    /// <summary>Nothing: the whole history goes to the model every time.</summary>
    None,

    /// <summary>Microsoft's <see cref="MessageCountingChatReducer"/>, which keeps the last messages.</summary>
    Reducer,

    /// <summary>This library.</summary>
    Context,
}

internal sealed record AgentSettings
{
    public int MaxIterations { get; init; } = 40;

    public int MaxContextTokens { get; init; } = 30_000;

    public int CompressInBlocksOf { get; init; } = 8_000;

    public int ReducerMessages { get; init; } = 20;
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
    double Seconds);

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
        builder = variant switch
        {
            Variant.Context => builder.UseContextManagement(context),
#pragma warning disable MEAI001 // Microsoft marks its reducers as experimental. Here it is what we compare against.
            Variant.Reducer => builder.UseChatReducer(new MessageCountingChatReducer(settings.ReducerMessages)),
#pragma warning restore MEAI001
            _ => builder,
        };

        var options = baseOptions?.Clone() ?? new ChatOptions();
        options.Instructions = Instructions;
        options.Tools = [.. new CodingTools(workspace).All()];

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
            Math.Round(stopwatch.Elapsed.TotalSeconds, 1));
    }
}
