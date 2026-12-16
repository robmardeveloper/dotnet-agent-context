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
/// Replaces old tool results, and the long arguments of old tool calls, with short summaries and keeps the originals
/// in an <see cref="IContextStore"/>.
/// </summary>
/// <remarks>
/// Tool results are what the agent reads. Long call arguments are what it writes, for example the content of a file
/// it saved. Both stay in the history and both can fill it, so both are compressed the same way.
/// The caller sends its full, untouched history on every request, so the compressor works in two steps:
/// <list type="number">
/// <item>Results and arguments compressed before are replaced again with the exact same summary. The start of the conversation
/// the model sees stays identical from one request to the next, so the provider's prompt cache keeps working.</item>
/// <item>Only if the estimate is still over <see cref="ContextManagementOptions.MaxContextTokens"/>, more of them are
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
        var items = FindItems(history);
        var working = history.ToArray();
        var replaced = new HashSet<(int Message, int Content)>();

        // Step 1: put back the summaries of results and arguments compressed in earlier requests.
        var reused = 0;
        foreach (var position in items)
        {
            if (options.Store.Find(IdFor(history, position)) is { } known)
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

        // Step 2: compress more, oldest first, never the most recent tool calls and results.
        var target = options.MaxContextTokens - options.CompressInBlocksOf;
        var protectedFrom = ProtectedFrom(history);
        var compressed = 0;
        foreach (var position in items.Where(p => p.Message < protectedFrom))
        {
            if (tokens <= target)
            {
                break;
            }

            if (replaced.Contains(position) || TryCompress(history, position, calls) is not { } compression)
            {
                continue;
            }

            options.Store.Save(compression.Entry);
            Replace(working, position, compression.Entry.Summary);
            tokens -= compression.Saved;
            compressed++;
        }

        return new Compaction(working, before, counter.CountTokens(working, chatOptions), compressed, reused);
    }

    /// <summary>
    /// The last step, for when everything else is done and the history is still over the limit: the recent tool calls
    /// and results that <see cref="Compact"/> keeps whole are compressed too, oldest first, until it fits. The newest
    /// result and its call stay whole, so a result the model has just restored is never taken away again.
    /// </summary>
    /// <remarks>
    /// It happens when the model asks for many tools at once: all those results come from one round, so they are all
    /// recent. Keeping them is a preference, the limit is a promise, so the limit wins.
    /// </remarks>
    public Compaction CompactRecent(IReadOnlyList<ChatMessage> messages, ChatOptions? chatOptions)
    {
        var counter = options.TokenCounter;
        var before = counter.CountTokens(messages, chatOptions);
        var results = FindResults(messages);
        if (before <= options.MaxContextTokens || results.Count == 0)
        {
            return new Compaction(messages, before, before, 0, 0);
        }

        var newest = Result(messages, results[^1]).CallId;
        var calls = FindCalls(messages);
        var working = messages.ToArray();
        var tokens = before;
        var compressed = 0;
        foreach (var position in FindItems(messages))
        {
            if (tokens <= options.MaxContextTokens)
            {
                break;
            }

            var keep = messages[position.Message].Contents[position.Content] switch
            {
                FunctionResultContent result => result.CallId == newest,
                FunctionCallContent call => call.CallId == newest,
                _ => true,
            };
            if (keep || TryCompress(messages, position, calls) is not { } compression)
            {
                continue;
            }

            options.Store.Save(compression.Entry);
            Replace(working, position, compression.Entry.Summary);
            tokens -= compression.Saved;
            compressed++;
        }

        return compressed == 0
            ? new Compaction(messages, before, before, 0, 0)
            : new Compaction(working, before, counter.CountTokens(working, chatOptions), compressed, 0);
    }

    /// <summary>The id the model sees. It comes from the call id and the text, so it is the same on every request.</summary>
    internal static string IdFor(FunctionResultContent result) => Id(result.CallId + "\n" + Text(result));

    /// <summary>The id of a call's compressed arguments. Marked apart, so it never matches the id of its result.</summary>
    internal static string IdFor(FunctionCallContent call) => Id("arguments\n" + call.CallId + "\n" + Json(call.Arguments!));

    private static string Id(string text) => "ctx-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8];

    private static string IdFor(IReadOnlyList<ChatMessage> history, (int Message, int Content) position) =>
        history[position.Message].Contents[position.Content] switch
        {
            FunctionResultContent result => IdFor(result),
            FunctionCallContent call => IdFor(call),
            _ => throw new InvalidOperationException("Only tool calls and results are compressed."),
        };

    // The last KeepRecentToolResults results, and the calls that asked for them, are left whole: the model is
    // probably still using them. Everything from the first of those messages on is protected.
    private int ProtectedFrom(IReadOnlyList<ChatMessage> history)
    {
        var results = FindResults(history);
        if (options.KeepRecentToolResults == 0)
        {
            return history.Count;
        }

        if (results.Count <= options.KeepRecentToolResults)
        {
            return 0;
        }

        var firstKept = results[^options.KeepRecentToolResults];
        var callId = Result(history, firstKept).CallId;
        for (var m = firstKept.Message; m >= 0; m--)
        {
            if (history[m].Contents.OfType<FunctionCallContent>().Any(call => call.CallId == callId))
            {
                return m;
            }
        }

        return firstKept.Message;
    }

    private (CompressedResult Entry, int Saved)? TryCompress(
        IReadOnlyList<ChatMessage> history, (int Message, int Content) position, Dictionary<string, FunctionCallContent> calls) =>
        history[position.Message].Contents[position.Content] switch
        {
            FunctionResultContent result => TryCompress(result, calls),
            FunctionCallContent call => TryCompress(call),
            _ => null,
        };

    private (CompressedResult Entry, int Saved)? TryCompress(FunctionResultContent result, Dictionary<string, FunctionCallContent> calls)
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

        var summary = ToolResultSummary.Create(id, toolName, arguments, text, saved);
        return (new CompressedResult(id, toolName, text, summary), originalTokens - Tokens(summary));
    }

    // Only the long argument values are replaced. Short ones, such as a file path, stay as they were, so the model
    // still sees what the call did.
    private (CompressedResult Entry, int Saved)? TryCompress(FunctionCallContent call)
    {
        if (call.Arguments is not { Count: > 0 } arguments)
        {
            return null;
        }

        var original = Json(arguments);
        var originalTokens = Tokens(original);
        if (originalTokens < options.MinToolResultTokens)
        {
            return null;
        }

        var id = IdFor(call);
        var shortened = new Dictionary<string, object?>();
        // What context_restore gives back: each argument as plain text, so multi-line content reads (and is searched)
        // line by line instead of as one escaped JSON string.
        var readable = new StringBuilder();
        foreach (var (name, value) in arguments)
        {
            var text = value switch
            {
                null => null,
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
                var other => Json(other),
            };
            shortened[name] = text is not null && text.Length > ToolResultSummary.MaxArgumentsLength
                ? ToolResultSummary.ForArgument(id, name, text)
                : value;
            readable.Append("--- ").Append(name).Append(" ---\n").Append(text).Append('\n');
        }

        var summary = Json(shortened);
        var saved = originalTokens - Tokens(summary);
        if (saved <= 0)
        {
            return null;
        }

        return (new CompressedResult(id, call.Name, readable.ToString(), summary), saved);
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

    private static List<(int Message, int Content)> FindResults(IReadOnlyList<ChatMessage> history) =>
        Find(history, content => content is FunctionResultContent);

    // Tool calls and results, in the order they appear: that order is oldest first.
    private static List<(int Message, int Content)> FindItems(IReadOnlyList<ChatMessage> history) =>
        Find(history, content => content is FunctionResultContent or FunctionCallContent);

    private static List<(int Message, int Content)> Find(IReadOnlyList<ChatMessage> history, Func<AIContent, bool> match)
    {
        var positions = new List<(int, int)>();
        for (var m = 0; m < history.Count; m++)
        {
            for (var c = 0; c < history[m].Contents.Count; c++)
            {
                if (match(history[m].Contents[c]))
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
        var contents = message.Contents.ToList();
        contents[position.Content] = message.Contents[position.Content] switch
        {
            FunctionResultContent result => new FunctionResultContent(result.CallId, summary),
            FunctionCallContent call => new FunctionCallContent(call.CallId, call.Name,
                JsonSerializer.Deserialize<Dictionary<string, object?>>(summary, AIJsonUtilities.DefaultOptions)),
            var other => other,
        };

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
