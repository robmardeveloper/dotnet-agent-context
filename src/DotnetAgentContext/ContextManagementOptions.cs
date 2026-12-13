using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>Settings for <see cref="ContextManagingChatClient"/>.</summary>
public sealed class ContextManagementOptions
{
    /// <summary>Above this estimate, old tool results are compressed. Default 60,000 tokens.</summary>
    public int MaxContextTokens { get; set; } = 60_000;

    /// <summary>
    /// How far below <see cref="MaxContextTokens"/> each compression goes. A wide margin compresses less often, and
    /// every compression changes the conversation the provider has cached. Default 10,000 tokens.
    /// </summary>
    public int CompressInBlocksOf { get; set; } = 10_000;

    /// <summary>
    /// The most recent tool results, and the calls that asked for them, are never compressed, because the model is
    /// probably still using them. Default 3.
    /// </summary>
    public int KeepRecentToolResults { get; set; } = 3;

    /// <summary>
    /// Smaller tool results, and tool calls with shorter arguments, are left alone: their summary would save little.
    /// Default 500 tokens.
    /// </summary>
    public int MinToolResultTokens { get; set; } = 500;

    /// <summary>How tokens are counted. By default a character estimate that corrects itself with real usage.</summary>
    public ITokenCounter TokenCounter { get; set; } = new EstimatingTokenCounter();

    /// <summary>Where the full text of compressed results is kept. By default in memory.</summary>
    public IContextStore Store { get; set; } = new InMemoryContextStore();

    /// <summary>Where the metrics go. Pass one built with an <c>IMeterFactory</c> to use dependency injection.</summary>
    public ContextMetrics Metrics { get; set; } = new();

    /// <summary>
    /// Adds <c>context_restore</c> and <c>context_search</c> to every request, so the model can ask for what was
    /// compressed. Default true. They are added on every request, compressed or not, so the tool list never changes
    /// and the provider's prompt cache is not broken.
    /// </summary>
    public bool InjectTools { get; set; } = true;

    /// <summary>
    /// <c>context_restore</c> and <c>context_search</c>, ready to run. The context layer tells the model about them,
    /// but the layer that runs tools has to know them too: give them to
    /// <see cref="FunctionInvokingChatClient.AdditionalTools"/>.
    /// </summary>
    public IReadOnlyList<AITool> Tools => tools ??= ContextTools.Create(this);

    private IReadOnlyList<AITool>? tools;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxContextTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(CompressInBlocksOf);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(CompressInBlocksOf, MaxContextTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(KeepRecentToolResults);
        ArgumentOutOfRangeException.ThrowIfNegative(MinToolResultTokens);
        ArgumentNullException.ThrowIfNull(TokenCounter);
        ArgumentNullException.ThrowIfNull(Store);
        ArgumentNullException.ThrowIfNull(Metrics);
    }
}
