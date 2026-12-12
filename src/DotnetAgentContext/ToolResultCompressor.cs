using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>What one pass of the compressor did.</summary>
/// <param name="Messages">The history to send to the model.</param>
/// <param name="TokensBefore">Estimated tokens of the history as it came in.</param>
/// <param name="TokensAfter">Estimated tokens of the history that will be sent.</param>
/// <param name="NewlyCompressed">Tool results compressed for the first time in this pass.</param>
/// <param name="Reused">Tool results compressed in an earlier pass and replaced again with the same summary.</param>
internal readonly record struct Compaction(
    IReadOnlyList<ChatMessage> Messages, int TokensBefore, int TokensAfter, int NewlyCompressed, int Reused);

/// <summary>
/// Replaces old tool results with short summaries and keeps the originals in an <see cref="IContextStore"/>.
/// </summary>
/// <remarks>
/// The caller sends its full, untouched history on every request, so the compressor works in two steps:
/// <list type="number">
/// <item>Results compressed before are replaced again with the exact same summary. The start of the conversation
/// the model sees stays identical from one request to the next, so the provider's prompt cache keeps working.</item>
/// <item>Only if the estimate is still over <see cref="ContextManagementOptions.MaxContextTokens"/>, more results are
/// compressed, oldest first, until it drops below the limit minus <see cref="ContextManagementOptions.CompressInBlocksOf"/>.
/// That margin means the next requests fit without compressing again, so the cache breaks once per block, not on every
/// turn.</item>
/// </list>
/// </remarks>
internal sealed class ToolResultCompressor(ContextManagementOptions options)
{
    public Compaction Compact(IReadOnlyList<ChatMessage> history, ChatOptions? chatOptions)
    {
        var counter = options.TokenCounter;
        var before = counter.CountTokens(history, chatOptions);
        var calls = FindCalls(history);
        var results = FindResults(history);
        var working = history.ToArray();
        var replaced = new HashSet<(int Message, int Content)>();

        // Step 1: put back the summaries of results compressed in earlier requests.
        var reused = 0;
        foreach (var position in results)
        {
            var result = Result(history, position);
            if (options.Store.Find(IdFor(result)) is { } known)
            {
                Replace(working, position, known.Summary);
                replaced.Add(position);
                reused++;
            }
        }

        var tokens = reused == 0 ? before : counter.CountTokens(working, chatOptions);
        if (tokens <= options.MaxContextTokens)
        {
            return new Compaction(working, before, tokens, 0, reused);
        }

        // Step 2: compress more, oldest first, never the most recent results.
        var target = options.MaxContextTokens - options.CompressInBlocksOf;
        var candidates = results.Take(Math.Max(0, results.Count - options.KeepRecentToolResults));
        var compressed = 0;
        foreach (var position in candidates)
        {
            if (tokens <= target)
            {
                break;
            }

            if (replaced.Contains(position) || TryCompress(Result(history, position), calls) is not { } entry)
            {
                continue;
            }

            var saved = Tokens(Text(Result(history, position))) - Tokens(entry.Summary);
            options.Store.Save(entry);
            Replace(working, position, entry.Summary);
            tokens -= saved;
            compressed++;
        }

        return new Compaction(working, before, counter.CountTokens(working, chatOptions), compressed, reused);
    }

    /// <summary>The id the model sees. It comes from the call id and the text, so it is the same on every request.</summary>
    internal static string IdFor(FunctionResultContent result)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(result.CallId + "\n" + Text(result)));
        return "ctx-" + Convert.ToHexStringLower(bytes)[..8];
    }

    private CompressedResult? TryCompress(FunctionResultContent result, Dictionary<string, FunctionCallContent> calls)
    {
        if (result.Exception is not null)
        {
            return null;
        }

        var text = Text(result);
        var originalTokens = Tokens(text);
        if (originalTokens < options.MinToolResultTokens)
        {
            return null;
        }

        calls.TryGetValue(result.CallId, out var call);
        var toolName = call?.Name ?? "a tool";
        var arguments = call?.Arguments is { Count: > 0 } args ? Json(args) : null;
        var id = IdFor(result);

        // The summary states how many tokens it saves, which depends on its own length. A first draft gives that length.
        var draft = ToolResultSummary.Create(id, toolName, arguments, text, originalTokens);
        var saved = originalTokens - Tokens(draft);
        if (saved <= 0)
        {
            return null;
        }

        return new CompressedResult(id, toolName, text, ToolResultSummary.Create(id, toolName, arguments, text, saved));
    }

    private int Tokens(string text) =>
        options.TokenCounter.CountTokens([new ChatMessage(ChatRole.Tool, text)]) - EstimatingTokenCounter.TokensPerMessage;

    private static Dictionary<string, FunctionCallContent> FindCalls(IReadOnlyList<ChatMessage> history)
    {
        var calls = new Dictionary<string, FunctionCallContent>();
        foreach (var call in history.SelectMany(message => message.Contents).OfType<FunctionCallContent>())
        {
            calls[call.CallId] = call;
        }

        return calls;
    }

    private static List<(int Message, int Content)> FindResults(IReadOnlyList<ChatMessage> history)
    {
        var positions = new List<(int, int)>();
        for (var m = 0; m < history.Count; m++)
        {
            for (var c = 0; c < history[m].Contents.Count; c++)
            {
                if (history[m].Contents[c] is FunctionResultContent)
                {
                    positions.Add((m, c));
                }
            }
        }

        return positions;
    }

    private static FunctionResultContent Result(IReadOnlyList<ChatMessage> history, (int Message, int Content) position) =>
        (FunctionResultContent)history[position.Message].Contents[position.Content];

    // Messages are copied before they change: the caller's history is never modified.
    private static void Replace(ChatMessage[] working, (int Message, int Content) position, string summary)
    {
        var message = working[position.Message];
        var original = (FunctionResultContent)message.Contents[position.Content];
        var contents = message.Contents.ToList();
        contents[position.Content] = new FunctionResultContent(original.CallId, summary);

        var copy = message.Clone();
        copy.Contents = contents;
        // A provider may resend the raw message instead of the contents, which would undo the compression.
        copy.RawRepresentation = null;
        working[position.Message] = copy;
    }

    // FunctionInvokingChatClient hands back what a tool returns as JSON, so a string arrives as a JSON string.
    internal static string Text(FunctionResultContent result) => result.Result switch
    {
        null => "",
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } json => json.GetString()!,
        var other => Json(other),
    };

    private static string Json(object value) => JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions);
}
