using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DotnetAgentContext.Tests;

/// <summary>Reads a compressed item back as the model would: part after part, until the last one.</summary>
internal static partial class RestoreParts
{
    public static string All(ContextManagementOptions options, string id)
    {
        // Text that fits comes back as it is, even when it holds something that looks like a part, such as an earlier
        // restore that was compressed in turn.
        var part = ContextTools.Restore(options, id);
        if (part == options.Store.Find(id)?.Original)
        {
            return part;
        }

        var text = new StringBuilder();
        var continues = false;
        for (var parts = 0; parts < 100_000; parts++)
        {
            var footerAt = part.LastIndexOf("[Lines ", StringComparison.Ordinal);
            var footer = part[footerAt..];
            var body = part[..footerAt];
            // Each line of a part ends with a new line. A piece of a long line joins the piece before it.
            body = body.EndsWith('\n') ? body[..^1] : body;
            if (text.Length > 0 && !continues)
            {
                text.Append('\n');
            }

            text.Append(body);
            if (footer.Contains("That is the end.", StringComparison.Ordinal))
            {
                return text.ToString();
            }

            var next = Next().Match(footer);
            if (!next.Success)
            {
                throw new InvalidOperationException($"A part of {id} does not say where the next one starts: {footer}");
            }

            var line = int.Parse(next.Groups["line"].Value, CultureInfo.InvariantCulture);
            var column = next.Groups["column"].Success ? int.Parse(next.Groups["column"].Value, CultureInfo.InvariantCulture) : 1;
            continues = column > 1;
            part = ContextTools.Restore(options, id, line, column);
        }

        throw new InvalidOperationException($"{id} never reached its end.");
    }

    [GeneratedRegex(@"fromLine (?<line>\d+)(?: and fromColumn (?<column>\d+))?")]
    private static partial Regex Next();
}
