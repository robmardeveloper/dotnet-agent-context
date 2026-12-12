using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>Adds context management to a <see cref="ChatClientBuilder"/> pipeline.</summary>
public static class ContextManagementChatClientBuilderExtensions
{
    /// <summary>
    /// Adds a <see cref="ContextManagingChatClient"/>. Call it after <c>UseFunctionInvocation</c>, so it sits closer to
    /// the model and sees the whole history, tool results included, on every round trip of the tool loop.
    /// </summary>
    public static ChatClientBuilder UseContextManagement(
        this ChatClientBuilder builder, Action<ContextManagementOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use(inner =>
        {
            var options = new ContextManagementOptions();
            configure?.Invoke(options);
            return new ContextManagingChatClient(inner, options);
        });
    }

    /// <summary>
    /// Adds a <see cref="ContextManagingChatClient"/> with options you keep, so the same <see cref="ContextManagementOptions.Tools"/>
    /// can be given to <c>UseFunctionInvocation</c>:
    /// <code>
    /// var context = new ContextManagementOptions();
    /// var client = new ChatClientBuilder(model)
    ///     .UseFunctionInvocation(configure: f => f.AdditionalTools = [.. context.Tools])
    ///     .UseContextManagement(context)
    ///     .Build();
    /// </code>
    /// </summary>
    public static ChatClientBuilder UseContextManagement(this ChatClientBuilder builder, ContextManagementOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        return builder.Use(inner => new ContextManagingChatClient(inner, options));
    }
}
