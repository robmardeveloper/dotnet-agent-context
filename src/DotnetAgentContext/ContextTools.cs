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
            "Returns the full text of an earlier tool result, or of an earlier tool call's arguments, that was compressed to save context."),
        AIFunctionFactory.Create(
            ([Description("Text to look for. Not case sensitive. Leave it empty to list every compressed result.")] string query) =>
                Search(options, query),
            SearchName,
            "Searches the full text of compressed tool results and arguments and returns the matching lines with their ids."),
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

        var hits = 0;
        foreach (var result in results)
        {
            var lines = result.Original.ReplaceLineEndings("\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (hits == MaxSearchHits)
                {
                    builder.Append(CultureInfo.InvariantCulture, $"[More matches left out. Use a more specific query.]");
                    return builder.ToString();
                }

                builder.Append(CultureInfo.InvariantCulture, $"[{result.Id}] line {i + 1}: {ToolResultSummary.Cut(lines[i], ToolResultSummary.MaxLineLength)}\n");
                hits++;
            }
        }

        return hits == 0 ? $"No compressed result contains \"{query}\"." : builder.ToString();
    }

    private static string FirstLine(string text) => text.Split('\n', 2)[0];
}
