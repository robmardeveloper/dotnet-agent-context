namespace DotnetAgentContext;

/// <summary>
/// Thrown, when <see cref="ContextManagementOptions.ThrowWhenOverLimit"/> is true, for a request still over
/// <see cref="ContextManagementOptions.MaxContextTokens"/> after every compression. Nothing was sent.
/// </summary>
public sealed class ContextLimitExceededException : InvalidOperationException
{
    /// <summary>Creates the exception with no figures.</summary>
    public ContextLimitExceededException()
    {
    }

    /// <summary>Creates the exception with a message of your own.</summary>
    public ContextLimitExceededException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message of your own and the exception that caused it.</summary>
    public ContextLimitExceededException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a request of <paramref name="tokens"/> against a limit of <paramref name="limit"/>.</summary>
    public ContextLimitExceededException(int tokens, int limit)
        : base($"The request is about {tokens} tokens after every compression, over the limit of {limit}. What is left cannot be made smaller: the user's last message and what follows it, a part read back with context_restore, or the summaries of the oldest history. Nothing was sent.")
    {
        Tokens = tokens;
        Limit = limit;
    }

    /// <summary>The estimated tokens of the request.</summary>
    public int Tokens { get; }

    /// <summary>The limit, <see cref="ContextManagementOptions.MaxContextTokens"/>.</summary>
    public int Limit { get; }
}
