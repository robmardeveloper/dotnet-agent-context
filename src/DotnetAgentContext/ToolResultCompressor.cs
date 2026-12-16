using System.Globalization;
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
    /// result goes last, and only if the rest was not enough.
    /// </summary>
    /// <remarks>
    /// It happens when the model asks for many tools at once, since all those results are recent, or when one result
    /// is bigger than the limit. Keeping them is a preference, the limit is a promise, so the limit wins. Nothing is
    /// lost: <c>context_restore</c> gives them back in parts that fit. A part it gave back is never compressed while
    /// it is the newest result, or the model could ask for it again and again.
    /// </remarks>
    public Compaction CompactRecent(IReadOnlyList<ChatMessage> messages, ChatOptions? chatOptions, bool includeNewest = true)
    {
        var counter = options.TokenCounter;
        var before = counter.CountTokens(messages, chatOptions);
        var results = FindResults(messages);
        if (before <= options.MaxContextTokens || results.Count == 0)
        {
            return new Compaction(messages, before, before, 0, 0);
        }

        var calls = FindCalls(messages);
        var newest = Result(messages, results[^1]).CallId;
        var newestIsRestore = calls.TryGetValue(newest, out var newestCall) && newestCall.Name == ContextTools.RestoreName;
        bool IsNewest((int Message, int Content) position) => messages[position.Message].Contents[position.Content] switch
        {
            FunctionResultContent result => result.CallId == newest,
            FunctionCallContent call => call.CallId == newest,
            _ => false,
        };

        var items = FindItems(messages);
        var order = items.Where(p => !IsNewest(p)).Concat(newestIsRestore || !includeNewest ? [] : items.Where(IsNewest));
        var working = messages.ToArray();
        var tokens = before;
        var compressed = 0;
        foreach (var position in order)
        {
            if (tokens <= options.MaxContextTokens)
            {
                break;
            }

            if (TryCompress(messages, position, calls) is not { } compression)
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

    /// <summary>
    /// The very last step for tool work, when the history is still over the limit after every other step. First each
    /// result but the newest becomes one line with its id. Then, if that is not enough, the oldest rounds of tool calls
    /// and their results, except the newest round, are taken out and replaced with one note per run of rounds, which
    /// lists the ids. Nothing is lost: every result is in the store, and <c>context_restore</c> and
    /// <c>context_search</c> reach it.
    /// </summary>
    /// <remarks>
    /// It changes recent messages on every request it acts on, so the provider's prompt cache is broken there. That is
    /// the price of fitting, and it only happens when nothing else is left.
    /// </remarks>
    public Compaction CompactToNotes(IReadOnlyList<ChatMessage> messages, ChatOptions? chatOptions)
    {
        var counter = options.TokenCounter;
        var before = counter.CountTokens(messages, chatOptions);
        var results = FindResults(messages);
        if (before <= options.MaxContextTokens || results.Count == 0)
        {
            return new Compaction(messages, before, before, 0, 0);
        }

        var calls = FindCalls(messages);
        // The newest result is kept only while the model is working with it: in the current turn, after the user's
        // last message. A result from an earlier turn has been answered already.
        var lastUser = messages.Count - 1;
        while (lastUser >= 0 && messages[lastUser].Role != ChatRole.User)
        {
            lastUser--;
        }

        var newest = results[^1].Message > lastUser ? Result(messages, results[^1]).CallId : "";
        var working = messages.ToArray();
        var tokens = before;
        var changed = 0;

        // Step 1: each result but the newest becomes one line. Oldest first. The savings are estimated one by one, so
        // when they seem enough the whole history is counted again before stopping.
        foreach (var position in results)
        {
            if (tokens <= options.MaxContextTokens
                && (tokens = counter.CountTokens(working, chatOptions)) <= options.MaxContextTokens)
            {
                break;
            }

            var result = Result(working, position);
            if (result.CallId == newest || result.Exception is not null)
            {
                continue;
            }

            var text = Text(result);
            var note = Note(result, text, calls);
            var saved = Tokens(text) - Tokens(note);
            if (saved <= 0)
            {
                continue;
            }

            Replace(working, position, note);
            tokens -= saved;
            changed++;
        }

        if (tokens <= options.MaxContextTokens)
        {
            return new Compaction(working, before, counter.CountTokens(working, chatOptions), changed, 0);
        }

        // Step 2: the oldest rounds go, one more each time, until the history fits. The newest round stays: the model
        // is reading its results now.
        var rounds = FindRounds(working, newest);
        IReadOnlyList<ChatMessage> collapsed = working;
        tokens = counter.CountTokens(working, chatOptions);
        for (var count = 1; count <= rounds.Count && tokens > options.MaxContextTokens; count++)
        {
            collapsed = Collapse(working, rounds.Take(count).ToList(), calls);
            tokens = counter.CountTokens(collapsed, chatOptions);
        }

        return new Compaction(collapsed, before, tokens, changed, 0);
    }

    // One line in place of a result. A result never compressed is saved first, so the line can point to it.
    private string Note(FunctionResultContent result, string text, Dictionary<string, FunctionCallContent> calls)
    {
        calls.TryGetValue(result.CallId, out var call);
        if (call?.Name == ContextTools.RestoreName)
        {
            var restored = RestoreArguments(call);
            return string.Create(CultureInfo.InvariantCulture,
                $"[A part of {restored.Id} from {restored.Where}, read back earlier, was taken out to make room. Call {ContextTools.RestoreName} with id \"{restored.Id}\" and {restored.Arguments} to read it again.]");
        }

        var toolName = call?.Name ?? "a tool";
        var stored = StubId(text);
        if (stored is null)
        {
            stored = IdFor(result);
            if (options.Store.Find(stored) is null)
            {
                options.Store.Save(new CompressedResult(stored, toolName, text, OneLine(stored, toolName)));
            }
        }

        return OneLine(stored, toolName);
    }

    private static string OneLine(string id, string toolName) =>
        $"[{id}] Result of {toolName}, taken out to make room. Call {ContextTools.RestoreName} with id \"{id}\" to get it in full.";

    // The id of the stored item this text stands for, when the text is exactly what replaced it: its summary, or the
    // one line of the step before. A result that only starts like one, such as the answer of context_search, which
    // begins with the id of its first hit, is not.
    private string? StubId(string text) =>
        text.StartsWith("[ctx-", StringComparison.Ordinal) && text.IndexOf(']', StringComparison.Ordinal) is var end and > 0
            && options.Store.Find(text[1..end]) is { } found && (found.Summary == text || OneLine(found.Id, found.ToolName) == text)
            ? found.Id
            : null;

    /// <summary>What a context_restore call asked for: the id, and the line and character to start from.</summary>
    private sealed record Restored(string Id, int FromLine, int FromColumn)
    {
        public string Where => FromColumn > 1
            ? string.Create(CultureInfo.InvariantCulture, $"line {FromLine}, character {FromColumn}")
            : string.Create(CultureInfo.InvariantCulture, $"line {FromLine}");

        public string Arguments => FromColumn > 1
            ? string.Create(CultureInfo.InvariantCulture, $"fromLine {FromLine} and fromColumn {FromColumn}")
            : string.Create(CultureInfo.InvariantCulture, $"fromLine {FromLine}");
    }

    private static Restored RestoreArguments(FunctionCallContent call)
    {
        static string? Value(object? value) => value switch
        {
            null => null,
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
            var other => Json(other),
        };

        static int Number(object? value) =>
            int.TryParse(Value(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? Math.Max(1, number) : 1;

        return new Restored(Value(Argument(call, "id"))?.Trim() ?? "", Number(Argument(call, "fromLine")), Number(Argument(call, "fromColumn")));
    }

    private static object? Argument(FunctionCallContent call, string name) =>
        call.Arguments is { } arguments && arguments.TryGetValue(name, out var value) ? value : null;

    /// <summary>An assistant message with tool calls and the tool messages after it that answer them, from First to Last.</summary>
    private sealed record Round(int First, int Last);

    // Complete rounds, oldest first, without the one that holds the newest result.
    private static List<Round> FindRounds(ChatMessage[] history, string newest)
    {
        var rounds = new List<Round>();
        for (var m = 0; m < history.Length; m++)
        {
            var asked = history[m].Contents.OfType<FunctionCallContent>().Select(call => call.CallId).ToHashSet();
            if (history[m].Role != ChatRole.Assistant || asked.Count == 0)
            {
                continue;
            }

            var last = m;
            var answered = new HashSet<string>();
            while (last + 1 < history.Length && history[last + 1].Role == ChatRole.Tool
                && history[last + 1].Contents.All(content => content is FunctionResultContent result && asked.Contains(result.CallId)))
            {
                last++;
                answered.UnionWith(history[last].Contents.OfType<FunctionResultContent>().Select(result => result.CallId));
            }

            if (answered.SetEquals(asked) && !answered.Contains(newest))
            {
                rounds.Add(new Round(m, last));
            }

            m = last;
        }

        return rounds;
    }

    // The rounds are replaced with notes, one for each run of rounds with nothing else between them.
    private List<ChatMessage> Collapse(ChatMessage[] working, List<Round> rounds, Dictionary<string, FunctionCallContent> calls)
    {
        var output = new List<ChatMessage>();
        var next = 0;
        var m = 0;
        while (m < working.Length)
        {
            if (next >= rounds.Count || rounds[next].First != m)
            {
                output.Add(working[m]);
                m++;
                continue;
            }

            var run = new List<Round> { rounds[next++] };
            while (next < rounds.Count && rounds[next].First == run[^1].Last + 1)
            {
                run.Add(rounds[next++]);
            }

            output.Add(RunNote(working, run, calls));
            m = run[^1].Last + 1;
        }

        return output;
    }

    private ChatMessage RunNote(ChatMessage[] working, List<Round> run, Dictionary<string, FunctionCallContent> calls)
    {
        var said = new List<string>();
        var tools = new Dictionary<string, int>();
        var ids = new List<string>();
        var parts = new List<string>();
        // Every call, with its arguments as the model last saw them. Arguments compressed before keep the id that
        // gives them in full, so nothing the calls held is lost.
        var asked = new StringBuilder();
        foreach (var round in run)
        {
            for (var m = round.First; m <= round.Last; m++)
            {
                foreach (var content in working[m].Contents)
                {
                    switch (content)
                    {
                        case TextContent text when !string.IsNullOrWhiteSpace(text.Text):
                            said.Add(text.Text);
                            break;
                        case FunctionCallContent call:
                            tools[call.Name] = tools.GetValueOrDefault(call.Name) + 1;
                            asked.Append(call.Name).Append(' ').Append(call.Arguments is { Count: > 0 } arguments ? Json(arguments) : "{}").Append('\n');
                            break;
                        case FunctionResultContent result when calls.TryGetValue(result.CallId, out var call) && call.Name == ContextTools.RestoreName:
                            var restored = RestoreArguments(call);
                            parts.Add($"{restored.Id} from {restored.Where}");
                            break;
                        case FunctionResultContent result:
                            var resultText = Text(result);
                            if (StubId(resultText) is not { } noted)
                            {
                                Note(result, resultText, calls);
                                noted = IdFor(result);
                            }

                            ids.Add(noted);
                            break;
                    }
                }
            }
        }

        var callsText = asked.ToString();
        var callsId = Id("calls\n" + callsText);
        if (options.Store.Find(callsId) is null)
        {
            options.Store.Save(new CompressedResult(callsId, "tool calls", callsText,
                $"[{callsId}] The calls of earlier tool work, with their arguments."));
        }

        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture,
            $"[Earlier tool work, taken out to make room: {tools.Values.Sum()} calls ({string.Join(", ", tools.Select(t => string.Create(CultureInfo.InvariantCulture, $"{t.Key} {t.Value}")))}). {ContextTools.RestoreName} with id \"{callsId}\" gives the calls with their arguments.");
        if (ids.Count > 0)
        {
            builder.Append(CultureInfo.InvariantCulture,
                $" {ContextTools.RestoreName} with one of these ids gives its result, {ContextTools.SearchName} finds lines in all of them: {string.Join(", ", ids)}.");
        }

        if (parts.Count > 0)
        {
            builder.Append(CultureInfo.InvariantCulture, $" Parts read back then: {string.Join(", ", parts)}.");
        }

        builder.Append(']');
        foreach (var text in said)
        {
            builder.Append('\n').Append(text);
        }

        return new ChatMessage(ChatRole.Assistant, builder.ToString());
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
