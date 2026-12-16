using System.Text.Json;
using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>
/// A cheap token counter that needs no tokenizer and no network. It counts characters and divides by
/// <see cref="CharactersPerToken"/>, then corrects the result with the real usage the provider reports for each
/// response (<see cref="Observe"/>). It rises at once when a response shows more tokens than estimated, and falls slowly.
/// </summary>
/// <remarks>
/// Each image counts as <see cref="ImageTokens"/> before the correction, whatever its size. Audio, PDFs and other
/// binary content are not counted. Thread safe: one instance can serve many requests.
/// </remarks>
public sealed class EstimatingTokenCounter : ITokenCounter
{
    /// <summary>A common rule of thumb for English text and code with current tokenizers.</summary>
    public const double CharactersPerToken = 4;

    /// <summary>Tokens a provider adds around each message for its role and separators. Calibration absorbs the error.</summary>
    public const int TokensPerMessage = 4;

    /// <summary>Tokens a provider adds around each tool definition.</summary>
    public const int TokensPerTool = 10;

    /// <summary>
    /// What one image counts. Providers charge by size, and a large image costs about this much on the main ones
    /// (they scale it down first), so the estimate errs on the high side for small images.
    /// </summary>
    public const int ImageTokens = 1_600;

    /// <summary>The correction never goes outside this range, so one strange response cannot wreck the estimate.</summary>
    public const double MinimumCorrection = 0.5, MaximumCorrection = 3;

    /// <summary>
    /// How much an observation lower than the correction moves it down. The rest is the previous value. An observation
    /// higher than the correction replaces it at once, so the estimate errs on the high side: a request a little
    /// smaller than the limit costs little, one over it may be refused.
    /// </summary>
    public const double FallRate = 0.2;

    /// <summary>
    /// The correction used until the first response reports real usage. Tokenizers differ: some models take about 4
    /// characters per token of English, Claude's current models about 3, or fewer. Starting from the denser one means
    /// the first request may compress a little more than needed, but does not go over the limit. Real usage replaces
    /// it on the first response.
    /// </summary>
    public const double DefaultInitialCorrection = 1.4;

    private readonly Lock gate = new();
    private double correction;
    private int observations;

    /// <summary>Creates a counter that starts from <see cref="DefaultInitialCorrection"/>.</summary>
    public EstimatingTokenCounter()
        : this(DefaultInitialCorrection)
    {
    }

    /// <summary>Creates a counter that starts from <paramref name="initialCorrection"/>, until real usage arrives.</summary>
    /// <param name="initialCorrection">
    /// The factor on the 4-characters-per-token estimate before the first response, between
    /// <see cref="MinimumCorrection"/> and <see cref="MaximumCorrection"/>. 1 for models that take about 4 characters
    /// per token.
    /// </param>
    public EstimatingTokenCounter(double initialCorrection)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(initialCorrection, MinimumCorrection);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(initialCorrection, MaximumCorrection);
        correction = initialCorrection;
    }

    /// <summary>The factor applied to the raw character estimate. Starts at the initial correction and moves with each observation.</summary>
    public double Correction
    {
        get
        {
            lock (gate)
            {
                return correction;
            }
        }
    }

    /// <inheritdoc />
    public int CountTokens(IEnumerable<ChatMessage> messages, ChatOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return (int)Math.Round(RawEstimate(messages, options) * Correction);
    }

    /// <inheritdoc />
    public void Observe(IEnumerable<ChatMessage> messages, ChatOptions? options, long actualInputTokens)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var raw = RawEstimate(messages, options);
        if (raw <= 0 || actualInputTokens <= 0)
        {
            return;
        }

        var ratio = Math.Clamp(actualInputTokens / raw, MinimumCorrection, MaximumCorrection);
        lock (gate)
        {
            // The first observation replaces the initial guess. A higher one replaces the correction too, as text
            // denser in tokens than before (code after prose) would otherwise go over the limit. A lower one only
            // pulls it down a little, so a few light responses do not undo it.
            correction = observations == 0 || ratio > correction
                ? ratio
                : ((1 - FallRate) * correction) + (FallRate * ratio);
            observations++;
        }
    }

    /// <summary>The estimate before correction.</summary>
    internal static double RawEstimate(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        double tokens = 0;
        foreach (var message in messages)
        {
            tokens += TokensPerMessage;
            foreach (var content in message.Contents)
            {
                tokens += Characters(content) / CharactersPerToken;
            }
        }

        if (options?.Instructions is { } instructions)
        {
            tokens += TokensPerMessage + (instructions.Length / CharactersPerToken);
        }

        foreach (var tool in options?.Tools ?? [])
        {
            tokens += TokensPerTool + (ToolCharacters(tool) / CharactersPerToken);
        }

        return tokens;
    }

    private static int Characters(AIContent content) => content switch
    {
        TextContent text => text.Text.Length,
        TextReasoningContent reasoning => reasoning.Text.Length,
        FunctionCallContent call => call.Name.Length + Json(call.Arguments).Length,
        FunctionResultContent result => result.Result is string text ? text.Length : Json(result.Result).Length,
        DataContent data when data.HasTopLevelMediaType("image") => ImageCharacters,
        UriContent uri when uri.HasTopLevelMediaType("image") => ImageCharacters,
        _ => 0,
    };

    private const int ImageCharacters = (int)(ImageTokens * CharactersPerToken);

    private static int ToolCharacters(AITool tool)
    {
        var characters = tool.Name.Length + tool.Description.Length;
        if (tool is AIFunctionDeclaration function)
        {
            characters += function.JsonSchema.GetRawText().Length;
        }

        return characters;
    }

    private static string Json(object? value) =>
        value is null ? "" : JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions);
}
