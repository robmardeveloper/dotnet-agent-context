namespace DotnetAgentContext;

/// <summary>Settings for <see cref="ContextManagingChatClient"/>.</summary>
public sealed class ContextManagementOptions
{
    /// <summary>How tokens are counted. By default a character estimate that corrects itself with real usage.</summary>
    public ITokenCounter TokenCounter { get; set; } = new EstimatingTokenCounter();
}
