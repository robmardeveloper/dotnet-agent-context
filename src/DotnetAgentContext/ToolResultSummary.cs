using System.Globalization;
using System.Text;

namespace DotnetAgentContext;

/// <summary>
/// Builds the short text that replaces a tool result. No model is called: the summary is the tool and its arguments,
/// the first and last lines of the result and how much was left out. The same input always gives the same text.
/// </summary>
internal static class ToolResultSummary
{
    /// <summary>Lines kept from the start and from the end. Test logs and build output put the key facts there.</summary>
    public const int HeadLines = 6, TailLines = 6;

    /// <summary>Longer lines are cut, so one huge line cannot fill the summary.</summary>
    public const int MaxLineLength = 160;

    /// <summary>Arguments longer than this are cut in the header.</summary>
    public const int MaxArgumentsLength = 120;

    public static string Create(string id, string toolName, string? arguments, string original, int savedTokens)
    {
        var lines = original.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var builder = new StringBuilder();

        builder.Append(CultureInfo.InvariantCulture, $"[{id}] Compressed result of {toolName}");
        if (!string.IsNullOrEmpty(arguments))
        {
            builder.Append(CultureInfo.InvariantCulture, $"({Cut(arguments, MaxArgumentsLength)})");
        }

        builder.Append(CultureInfo.InvariantCulture, $": {lines.Length} lines, about {savedTokens} tokens saved.\n");

        if (lines.Length <= HeadLines + TailLines)
        {
            AppendLines(builder, lines);
        }
        else
        {
            AppendLines(builder, lines.Take(HeadLines));
            builder.Append(CultureInfo.InvariantCulture, $"... {lines.Length - HeadLines - TailLines} lines left out ...\n");
            AppendLines(builder, lines.TakeLast(TailLines));
        }

        builder.Append(CultureInfo.InvariantCulture, $"[Call context_restore with id \"{id}\" to get the full text.]");
        return builder.ToString();
    }

    /// <summary>
    /// The short text that replaces one long argument of an old tool call, for example the content of a file the agent
    /// wrote. It keeps the first line, so the model still recognises what it wrote.
    /// </summary>
    public static string ForArgument(string id, string name, string value)
    {
        var lines = value.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        return string.Create(CultureInfo.InvariantCulture,
            $"[{id}] {name} compressed: {lines.Length} lines, {value.Length} characters, starting with \"{Cut(lines[0], MaxLineLength)}\". Call context_restore with id \"{id}\" to get the full arguments.");
    }

    private static void AppendLines(StringBuilder builder, IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            builder.Append(Cut(line, MaxLineLength)).Append('\n');
        }
    }

    internal static string Cut(string text, int length) => text.Length <= length ? text : string.Concat(text.AsSpan(0, length), "…");
}
