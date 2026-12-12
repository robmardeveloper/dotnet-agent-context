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

    /// <summary>The most recent tool results are never compressed, because the model is probably still using them. Default 3.</summary>
    public int KeepRecentToolResults { get; set; } = 3;

    /// <summary>Smaller tool results are left alone: their summary would save little. Default 500 tokens.</summary>
    public int MinToolResultTokens { get; set; } = 500;

    /// <summary>How tokens are counted. By default a character estimate that corrects itself with real usage.</summary>
    public ITokenCounter TokenCounter { get; set; } = new EstimatingTokenCounter();

    /// <summary>Where the full text of compressed results is kept. By default in memory.</summary>
    public IContextStore Store { get; set; } = new InMemoryContextStore();

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxContextTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(CompressInBlocksOf);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(CompressInBlocksOf, MaxContextTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(KeepRecentToolResults);
        ArgumentOutOfRangeException.ThrowIfNegative(MinToolResultTokens);
        ArgumentNullException.ThrowIfNull(TokenCounter);
        ArgumentNullException.ThrowIfNull(Store);
    }
}
