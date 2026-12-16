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
            ([Description("The id from the compressed result, for example ctx-3f9a1c2b.")] string id,
             [Description("The line to start from. A long text comes in parts, and each part says where the next one starts.")] int fromLine = 1,
             [Description("The character of that line to start from, for a line too long for one part. Each part says when it is needed.")] int fromColumn = 1) =>
                Restore(options, id, fromLine, fromColumn),
            RestoreName,
            "Returns the full text of something compressed earlier to save context: a tool result, a tool call's arguments or a block of old messages. A long text comes in parts."),
        AIFunctionFactory.Create(
            ([Description("Words to look for, such as a name, a thing or a short phrase. Not case sensitive. The lines with the most of them come first, and a line with the exact text before all others. Leave it empty to list everything compressed.")] string query) =>
                Search(options, query),
            SearchName,
            "Searches the full text of everything compressed earlier (tool results, tool call arguments, old messages) and returns the best matching lines, best first, with the id of what they belong to."),
    ];

    /// <summary>
    /// A restore gives back at most this share of <see cref="ContextManagementOptions.MaxContextTokens"/> at a time (a
    /// quarter), so what it brings back always leaves room for the rest of the request. Longer texts come in parts.
    /// </summary>
    public const int RestorePageShare = 4;

    /// <summary>An empty search lists at most this many compressed items, the most recent.</summary>
    public const int MaxListed = 50;

    // Room kept in each part for the line that says where the next part starts.
    private const int FooterCharacters = 200;

    internal static string Restore(ContextManagementOptions options, string id, int fromLine = 1, int fromColumn = 1)
    {
        var found = options.Store.Find(id.Trim());
        options.Metrics.Restored(found is not null);
        if (found is null)
        {
            return $"No compressed result has the id \"{id}\". Call {SearchName} with an empty query to list them.";
        }

        var text = found.Original;
        var budget = options.MaxContextTokens / RestorePageShare;
        var tokens = Tokens(options, text);
        if (fromLine <= 1 && fromColumn <= 1 && tokens <= budget)
        {
            return text;
        }

        var lines = text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var first = Math.Max(1, fromLine);
        var column = Math.Max(1, fromColumn);
        if (first > lines.Length || column > lines[first - 1].Length + 1)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"[{found.Id} has {lines.Length} lines. There is nothing from line {first}, character {column}.]");
        }

        // The characters a part may hold, from one count of the whole text, so lines need not be counted one by one.
        // An exact counter can find a part denser than the average, so each part is counted, and made smaller if needed.
        var room = Math.Max(FooterCharacters, (int)(budget * (text.Length / (double)Math.Max(1, tokens))) - FooterCharacters);
        var part = Part(found.Id, lines, first, column, room);
        for (var tries = 0; tries < 8 && room > FooterCharacters && Tokens(options, part) > budget; tries++)
        {
            room = Math.Max(FooterCharacters, room * 3 / 4);
            part = Part(found.Id, lines, first, column, room);
        }

        return part;
    }

    // Whole lines from line first (from character column of it) while they fit in room. A line longer than a whole
    // part, such as minified JSON, is given in pieces: the footer says from which character the next piece starts.
    private static string Part(string id, string[] lines, int first, int column, int room)
    {
        var builder = new StringBuilder();
        var last = first - 1;
        var (nextLine, nextColumn) = (lines.Length + 1, 1);
        for (var i = first - 1; i < lines.Length; i++)
        {
            var start = i == first - 1 ? column - 1 : 0;
            var rest = lines[i].Length - start;
            if (builder.Length + rest + 1 > room)
            {
                if (builder.Length == 0)
                {
                    var take = Math.Min(room, rest);
                    builder.Append(lines[i].AsSpan(start, take)).Append('\n');
                    last = i + 1;
                    (nextLine, nextColumn) = take == rest ? (i + 2, 1) : (i + 1, start + take + 1);
                }
                else
                {
                    (nextLine, nextColumn) = (i + 1, 1);
                }

                break;
            }

            builder.Append(lines[i].AsSpan(start)).Append('\n');
            last = i + 1;
        }

        builder.Append(CultureInfo.InvariantCulture, $"[Lines {first} to {last} of {lines.Length} of {id}.");
        if (column > 1)
        {
            builder.Append(CultureInfo.InvariantCulture, $" Line {first} starts at character {column}.");
        }

        if (nextColumn > 1)
        {
            builder.Append(CultureInfo.InvariantCulture,
                $" Line {nextLine} goes on. Call {RestoreName} with id \"{id}\", fromLine {nextLine} and fromColumn {nextColumn} for the rest.]");
        }
        else
        {
            builder.Append(nextLine <= lines.Length
                ? string.Create(CultureInfo.InvariantCulture, $" Call {RestoreName} with id \"{id}\" and fromLine {nextLine} for the next part.]")
                : " That is the end.]");
        }

        return builder.ToString();
    }

    // The tokens of the text alone, without what the counter adds for any message.
    private static int Tokens(ContextManagementOptions options, string text) =>
        options.TokenCounter.CountTokens([new ChatMessage(ChatRole.Tool, text)])
        - options.TokenCounter.CountTokens([new ChatMessage(ChatRole.Tool, "")]);

    internal static string Search(ContextManagementOptions options, string query)
    {
        // Merged groups of summaries are left out: their text is already in the blocks they were made from.
        var results = options.Store.All().Where(r => r.ToolName != ConversationCompressor.GroupSourceName).ToList();
        options.Metrics.Searched();
        if (results.Count == 0)
        {
            return "Nothing has been compressed yet.";
        }

        var builder = new StringBuilder();
        if (string.IsNullOrWhiteSpace(query))
        {
            foreach (var result in results.TakeLast(MaxListed))
            {
                builder.Append(FirstLine(result.Summary)).Append('\n');
            }

            if (results.Count > MaxListed)
            {
                builder.Append(CultureInfo.InvariantCulture,
                    $"[The {MaxListed} most recent of {results.Count}. Search with words to find the others.]");
            }

            return builder.ToString();
        }

        var hits = Rank(results, query.Trim());
        if (hits.Count == 0)
        {
            return $"No compressed result contains \"{query}\".";
        }

        foreach (var hit in hits.Take(MaxSearchHits))
        {
            builder.Append(CultureInfo.InvariantCulture, $"[{hit.Id}] line {hit.Line}: {Snippet(hit.Text, hit.MatchAt)}\n");
        }

        if (hits.Count > MaxSearchHits)
        {
            builder.Append("[More matches left out. Use a more specific query.]");
        }

        return builder.ToString();
    }

    /// <summary>Lines shown in search results are cut to this length, around the match.</summary>
    public const int SnippetLength = 240;

    internal sealed record Hit(string Id, int Line, string Text, int MatchAt, double Score);

    /// <summary>
    /// Every line that has a word of the query, best first. Lines are scored with BM25, the ranking most search
    /// engines start from: a word counts more when it is rare among all the lines, and a short line with the words
    /// counts more than a long one. Words are compared after cutting common English endings, so "bikes" finds "bike".
    /// A line with the exact text of the query comes before the rest. Ties keep the order the lines were stored in.
    /// </summary>
    internal static List<Hit> Rank(IReadOnlyList<CompressedResult> results, string query)
    {
        var terms = Terms(query).Distinct().ToList();
        if (terms.Count == 0)
        {
            terms = [.. Words(query).Select(Stem).Distinct()];
        }

        var lines = new List<(string Id, int Line, string Text, List<string> Terms)>();
        foreach (var result in results)
        {
            var text = result.Original.ReplaceLineEndings("\n").Split('\n');
            for (var i = 0; i < text.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(text[i]))
                {
                    lines.Add((result.Id, i + 1, text[i], [.. Words(text[i]).Select(Stem)]));
                }
            }
        }

        if (lines.Count == 0 || terms.Count == 0)
        {
            return [];
        }

        var averageLength = Math.Max(1, lines.Average(line => (double)line.Terms.Count));
        var idf = terms.ToDictionary(term => term, term =>
        {
            var having = lines.Count(line => line.Terms.Contains(term));
            return Math.Log(1 + ((lines.Count - having + 0.5) / (having + 0.5)));
        });

        const double k1 = 1.2, b = 0.75;
        var hits = new List<Hit>();
        foreach (var line in lines)
        {
            var score = 0.0;
            foreach (var term in terms)
            {
                var frequency = line.Terms.Count(t => t == term);
                if (frequency > 0)
                {
                    score += idf[term] * frequency * (k1 + 1)
                        / (frequency + (k1 * (1 - b + (b * line.Terms.Count / averageLength))));
                }
            }

            if (score <= 0)
            {
                continue;
            }

            var exact = line.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            hits.Add(new Hit(line.Id, line.Line, line.Text, exact >= 0 ? exact : FirstMatch(line.Text, terms),
                exact >= 0 ? score + ExactBonus : score));
        }

        // OrderByDescending is stable, so equal scores stay in stored order.
        return [.. hits.OrderByDescending(hit => hit.Score)];
    }

    // Larger than any BM25 score a line can reach, so exact matches always come first.
    private const double ExactBonus = 1_000;

    // Where the first word of the line that matches a query term starts, for the snippet.
    private static int FirstMatch(string line, List<string> terms)
    {
        foreach (var (start, length) in WordSpans(line))
        {
            if (terms.Contains(Stem(line.Substring(start, length))))
            {
                return start;
            }
        }

        return 0;
    }

    // Words too common to tell lines apart. Left out of the query, unless the query has nothing else.
    private static readonly HashSet<string> CommonWords =
    [
        "a", "an", "the", "and", "or", "of", "to", "in", "on", "at", "for", "with", "by", "from", "is", "are", "was",
        "were", "be", "it", "that", "this", "my", "i", "me", "you", "your", "we", "did", "do", "does", "what", "when",
        "where", "which", "who", "how",
    ];

    private static IEnumerable<string> Terms(string text) =>
        Words(text).Where(word => !CommonWords.Contains(word)).Select(Stem);

    private static IEnumerable<string> Words(string text) =>
        WordSpans(text).Select(span => text.Substring(span.Start, span.Length).ToLowerInvariant());

    private static IEnumerable<(int Start, int Length)> WordSpans(string text)
    {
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
                yield return (start, i - start);
                start = -1;
            }
        }
    }

    /// <summary>
    /// Cuts common English endings, so the forms of a word meet: bikes and bike, stories and story, painted and paint.
    /// Light on purpose: it only has to treat the query and the text the same way.
    /// </summary>
    internal static string Stem(string word)
    {
        word = word.ToLowerInvariant();
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal))
        {
            return word[..^3] + "y";
        }

        if (word.Length > 5 && word.EndsWith("ing", StringComparison.Ordinal))
        {
            return word[..^3];
        }

        if (word.Length > 4 && word.EndsWith("ed", StringComparison.Ordinal))
        {
            return word[..^2];
        }

        if (word.Length > 4 && (word.EndsWith("sses", StringComparison.Ordinal) || word.EndsWith("ches", StringComparison.Ordinal)
            || word.EndsWith("shes", StringComparison.Ordinal) || word.EndsWith("xes", StringComparison.Ordinal)))
        {
            return word[..^2];
        }

        if (word.Length > 3 && word[^1] == 's' && word[^2] is not ('s' or 'u' or 'i'))
        {
            return word[..^1];
        }

        return word;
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
