using System.ComponentModel;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace DotnetAgentContext;

/// <summary>
/// The two tools that make compression reversible: <c>context_restore</c> gives back the full text of a compressed
/// result and <c>context_search</c> looks for text inside all of them.
/// </summary>
internal static class ContextTools
{
    public const string RestoreName = "context_restore";
    public const string SearchName = "context_search";

    /// <summary>Search answers with at most this many lines, so a broad query cannot flood the context.</summary>
    public const int MaxSearchHits = 20;

    public static IReadOnlyList<AITool> Create(ContextManagementOptions options) =>
    [
        AIFunctionFactory.Create(
            ([Description("The id from the compressed result, for example ctx-3f9a1c2b.")] string id) => Restore(options, id),
            RestoreName,
            "Returns the full text of something compressed earlier to save context: a tool result, a tool call's arguments or a block of old messages."),
        AIFunctionFactory.Create(
            ([Description("Text to look for. Not case sensitive. If the exact text is not found, lines with all its words are returned. Leave it empty to list everything compressed.")] string query) =>
                Search(options, query),
            SearchName,
            "Searches the full text of everything compressed earlier (tool results, tool call arguments, old messages) and returns the matching lines with their ids."),
    ];

    internal static string Restore(ContextManagementOptions options, string id)
    {
        var found = options.Store.Find(id.Trim());
        options.Metrics.Restored(found is not null);
        return found?.Original ?? $"No compressed result has the id \"{id}\". Call {SearchName} with an empty query to list them.";
    }

    internal static string Search(ContextManagementOptions options, string query)
    {
        var results = options.Store.All();
        options.Metrics.Searched();
        if (results.Count == 0)
        {
            return "Nothing has been compressed yet.";
        }

        var builder = new StringBuilder();
        if (string.IsNullOrWhiteSpace(query))
        {
            foreach (var result in results)
            {
                builder.Append(FirstLine(result.Summary)).Append('\n');
            }

            return builder.ToString();
        }

        // The exact text first. If it is nowhere, lines that have every word of the query, in any order: a model
        // searching an old conversation rarely remembers the exact wording.
        var phrase = query.Trim();
        var words = phrase.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var found = Find(results, line => IndexOfPhrase(line, phrase), builder);
        if (found == 0 && words.Length > 1)
        {
            found = Find(results, line => IndexOfAllWords(line, words), builder);
        }

        return found == 0 ? $"No compressed result contains \"{query}\"." : builder.ToString();
    }

    /// <summary>Lines shown in search results are cut to this length, around the match.</summary>
    public const int SnippetLength = 240;

    // Writes one line per match and returns how many it wrote. match gives where the match starts, or -1.
    private static int Find(IReadOnlyList<CompressedResult> results, Func<string, int> match, StringBuilder builder)
    {
        var hits = 0;
        foreach (var result in results)
        {
            var lines = result.Original.ReplaceLineEndings("\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var at = match(lines[i]);
                if (at < 0)
                {
                    continue;
                }

                if (hits == MaxSearchHits)
                {
                    builder.Append("[More matches left out. Use a more specific query.]");
                    return hits;
                }

                builder.Append(CultureInfo.InvariantCulture, $"[{result.Id}] line {i + 1}: {Snippet(lines[i], at)}\n");
                hits++;
            }
        }

        return hits;
    }

    private static int IndexOfPhrase(string line, string phrase) => line.IndexOf(phrase, StringComparison.OrdinalIgnoreCase);

    private static int IndexOfAllWords(string line, string[] words)
    {
        var first = -1;
        foreach (var word in words)
        {
            var at = line.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                return -1;
            }

            first = first < 0 ? at : Math.Min(first, at);
        }

        return first;
    }

    // Long lines, such as a paragraph of an old message, are cut around the match so the match is always shown.
    internal static string Snippet(string line, int matchAt)
    {
        if (line.Length <= SnippetLength)
        {
            return line;
        }

        var start = Math.Clamp(matchAt - (SnippetLength / 4), 0, line.Length - SnippetLength);
        var snippet = line.Substring(start, SnippetLength);
        return (start > 0 ? "…" : "") + snippet + (start + SnippetLength < line.Length ? "…" : "");
    }

    private static string FirstLine(string text) => text.Split('\n', 2)[0];
}
