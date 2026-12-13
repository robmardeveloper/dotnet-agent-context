using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace MemoryBench;

/// <summary>One turn of a chat session in the dataset.</summary>
internal sealed record Turn(string Role, string Content);

/// <summary>
/// One LongMemEval question: a long history of chat sessions with a user, then a question about something said in
/// them. Abstention questions (their id ends in <c>_abs</c>) ask about something that was never said.
/// </summary>
internal sealed record Question(
    string Id,
    string Type,
    string Text,
    string Answer,
    string Date,
    IReadOnlyList<string> SessionDates,
    IReadOnlyList<IReadOnlyList<Turn>> Sessions)
{
    public bool IsAbstention => Id.EndsWith("_abs", StringComparison.Ordinal);

    /// <summary>
    /// The conversation the model gets: every session in order, each opened by its date, and then the question with
    /// today's date. The dates matter: some questions ask when something happened or how long ago.
    /// </summary>
    public List<ChatMessage> ToMessages()
    {
        var messages = new List<ChatMessage>();
        for (var s = 0; s < Sessions.Count; s++)
        {
            for (var t = 0; t < Sessions[s].Count; t++)
            {
                var turn = Sessions[s][t];
                var text = t == 0 ? $"[Chat session of {SessionDates[s]}]\n{turn.Content}" : turn.Content;
                messages.Add(new ChatMessage(turn.Role == "assistant" ? ChatRole.Assistant : ChatRole.User, text));
            }
        }

        messages.Add(new ChatMessage(ChatRole.User, $"[Today is {Date}]\n{Text}"));
        return messages;
    }
}

/// <summary>Reads the LongMemEval JSON file, one question at a time, so the whole file never sits in memory.</summary>
internal static class LongMemEval
{
    public static async IAsyncEnumerable<Question> ReadAsync(string path, IReadOnlySet<string>? only = null)
    {
        await using var stream = File.OpenRead(path);
        await foreach (var element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream))
        {
            var id = element.GetProperty("question_id").GetString()!;
            if (only is not null && !only.Contains(id))
            {
                continue;
            }

            yield return Parse(element);
        }
    }

    private static Question Parse(JsonElement element)
    {
        var sessions = element.GetProperty("haystack_sessions").EnumerateArray()
            .Select(session => (IReadOnlyList<Turn>)[.. session.EnumerateArray().Select(turn =>
                new Turn(turn.GetProperty("role").GetString()!, turn.GetProperty("content").GetString() ?? ""))])
            .ToList();

        return new Question(
            element.GetProperty("question_id").GetString()!,
            element.GetProperty("question_type").GetString()!,
            element.GetProperty("question").GetString()!,
            AsText(element.GetProperty("answer")),
            element.GetProperty("question_date").GetString()!,
            [.. element.GetProperty("haystack_dates").EnumerateArray().Select(AsText)],
            sessions);
    }

    // Some answers are numbers in the file, not strings.
    private static string AsText(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    /// <summary>
    /// Picks <paramref name="count"/> questions with each question type in the same share as in the whole dataset.
    /// Inside each type the order comes from a hash of the seed and the id, so the same seed always picks the same
    /// questions and nobody chooses them by hand.
    /// </summary>
    public static List<string> Select(IReadOnlyList<(string Id, string Type)> all, int count, string seed)
    {
        var byType = all.GroupBy(q => q.Type).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        // Largest remainder: each type gets its share rounded down, then the biggest remainders get one more.
        var shares = byType.Select(g => (Group: g, Exact: (double)count * g.Count() / all.Count)).ToList();
        var taken = shares.ToDictionary(s => s.Group.Key, s => (int)Math.Floor(s.Exact));
        foreach (var share in shares.OrderByDescending(s => s.Exact - Math.Floor(s.Exact)).Take(count - taken.Values.Sum()))
        {
            taken[share.Group.Key]++;
        }

        return [.. byType.SelectMany(g => g.OrderBy(q => Hash(seed + q.Id), StringComparer.Ordinal).Take(taken[g.Key]))
            .Select(q => q.Id)];
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
