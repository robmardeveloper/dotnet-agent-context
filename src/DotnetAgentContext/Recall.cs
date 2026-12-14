using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>
/// Searches what was compressed for the words of the user's last message and adds the best lines to that message.
/// The model often answers from the summaries it can see and says it does not know, without searching, when the
/// detail it needs was left out of them. With the matching lines in front of it, it does not have to decide to look.
/// </summary>
/// <remarks>
/// The lines go at the end of the user's last message, after everything the provider may have cached, so the cached
/// part of the request does not change. The same history and store give the same lines, so every round of a tool loop
/// sends the same message.
/// </remarks>
internal static class Recall
{
    /// <summary>Opens the lines added to the user's message.</summary>
    public const string Heading =
        "[Lines found by searching the earlier conversation that was compressed, for the words of this message. "
        + "Each starts with the id that " + ContextTools.RestoreName + " reads in full. If they do not answer it, call "
        + ContextTools.SearchName + " with other words before saying you do not know.]";

    public static IReadOnlyList<ChatMessage> Add(
        ContextManagementOptions options, IReadOnlyList<ChatMessage> messages, ChatOptions? chatOptions, int tokens)
    {
        if (options.RecallLines == 0)
        {
            return messages;
        }

        var last = LastUserMessage(messages);
        var query = last < 0 ? "" : Query(messages[last].Text);
        if (query.Length == 0)
        {
            return messages;
        }

        // Merged groups are left out, as in context_search: their text is already in the blocks they were made from.
        var results = options.Store.All().Where(r => r.ToolName != ConversationCompressor.GroupSourceName).ToList();
        if (results.Count == 0)
        {
            return messages;
        }

        var hits = ContextTools.Rank(results, query).Take(options.RecallLines).ToList();
        if (hits.Count == 0)
        {
            return messages;
        }

        // Fewer lines when all of them would take the request over the limit. None when not even one fits.
        var room = options.MaxContextTokens - tokens;
        while (hits.Count > 0 && Tokens(options, Text(hits)) > room)
        {
            hits.RemoveAt(hits.Count - 1);
        }

        if (hits.Count == 0)
        {
            return messages;
        }

        var message = messages[last].Clone();
        message.Contents = [.. message.Contents, new TextContent(Text(hits))];
        var result = messages.ToList();
        result[last] = message;
        options.Metrics.Recalled(hits.Count);
        return result;
    }

    /// <summary>
    /// The words of the message that have a letter in them. Numbers on their own, such as the date and time an app
    /// puts before each message, match every dated line of the history and push the useful lines out. Measured on
    /// LongMemEval: with the date in the query, the line with the answer was among the first 20 for 17 of 48
    /// questions, and 28 without the numbers.
    /// </summary>
    internal static string Query(string text)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var inWord = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (inWord && start < 0)
            {
                start = i;
            }
            else if (!inWord && start >= 0)
            {
                var word = text[start..i];
                if (word.Any(char.IsLetter))
                {
                    words.Add(word);
                }

                start = -1;
            }
        }

        return string.Join(' ', words);
    }

    // The message that opened this turn. Messages after it are the tool calls and results of the same turn.
    private static int LastUserMessage(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == ChatRole.User)
            {
                return i;
            }
        }

        return -1;
    }

    private static string Text(List<ContextTools.Hit> hits)
    {
        var builder = new StringBuilder("\n\n").Append(Heading).Append('\n');
        foreach (var hit in hits)
        {
            builder.Append(CultureInfo.InvariantCulture, $"[{hit.Id}] line {hit.Line}: {ContextTools.Snippet(hit.Text, hit.MatchAt)}\n");
        }

        return builder.ToString();
    }

    private static int Tokens(ContextManagementOptions options, string text) =>
        options.TokenCounter.CountTokens([new ChatMessage(ChatRole.User, text)]) - EstimatingTokenCounter.TokensPerMessage;
}
