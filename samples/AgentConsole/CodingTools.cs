using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace AgentConsole;

/// <summary>
/// The tools of a small coding agent, all limited to one folder: list, read, search and edit files, and run the tests.
/// They return long text on purpose (whole files, full test logs), which is what fills an agent's context.
/// </summary>
internal sealed class CodingTools(string workspace)
{
    /// <summary>Longer test logs are cut in the middle, so one run cannot exceed the model's context on its own.</summary>
    public const int MaxTestOutput = 60_000;

    private static readonly string[] SkippedFolders = ["bin", "obj", ".git", ".vs", "TestResults"];
    private static readonly string[] SearchedExtensions = [".cs", ".csproj", ".props", ".resx", ".json", ".md"];

    private readonly string root = Path.GetFullPath(workspace);

    // The files read and not changed since, and whether anything changed since the last test run.
    // They tell apart fetching something again because it was lost from fetching it because it changed.
    private readonly HashSet<string> unchangedReads = new(StringComparer.OrdinalIgnoreCase);
    private bool changedSinceTests = true;

    /// <summary>Reads of a file the agent had already read and has not changed since.</summary>
    public int RepeatedReads { get; private set; }

    /// <summary>Test runs with no change to any file since the previous run.</summary>
    public int RepeatedTestRuns { get; private set; }

    public int TestRuns { get; private set; }

    public IReadOnlyList<AITool> All() =>
    [
        AIFunctionFactory.Create(ListFiles, "list_files", "Lists every file in the solution, one relative path per line."),
        AIFunctionFactory.Create(ReadFile, "read_file", "Returns a whole file with line numbers."),
        AIFunctionFactory.Create(Search, "search", "Finds the lines that contain a text in the solution's source files. Not case sensitive."),
        AIFunctionFactory.Create(ReplaceInFile, "replace_in_file", "Replaces one exact piece of text in a file. The old text must appear exactly once."),
        AIFunctionFactory.Create(WriteFile, "write_file", "Creates a file or replaces all of its content."),
        AIFunctionFactory.Create(RunTests, "run_tests", "Builds the solution and runs all its tests. Returns the full output."),
    ];

    public string ListFiles() =>
        string.Join('\n', Files().Select(Relative).Order(StringComparer.Ordinal));

    public string ReadFile([Description("Path relative to the solution folder.")] string path)
    {
        var full = Resolve(path);
        if (!File.Exists(full))
        {
            return $"There is no file at {path}.";
        }

        if (!unchangedReads.Add(full))
        {
            RepeatedReads++;
        }

        var lines = File.ReadAllLines(full);
        var builder = new StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            builder.Append(CultureInfo.InvariantCulture, $"{i + 1,4}: {lines[i]}\n");
        }

        return builder.ToString();
    }

    public string Search([Description("The text to look for.")] string text)
    {
        var builder = new StringBuilder();
        foreach (var file in Files().Where(f => SearchedExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(text, StringComparison.OrdinalIgnoreCase))
                {
                    builder.Append(CultureInfo.InvariantCulture, $"{Relative(file)}:{i + 1}: {lines[i].Trim()}\n");
                }
            }
        }

        return builder.Length == 0 ? $"No line contains \"{text}\"." : builder.ToString();
    }

    public string ReplaceInFile(
        [Description("Path relative to the solution folder.")] string path,
        [Description("The exact text to replace, including its indentation.")] string oldText,
        [Description("The new text.")] string newText)
    {
        var full = Resolve(path);
        if (!File.Exists(full))
        {
            return $"There is no file at {path}.";
        }

        var content = File.ReadAllText(full);
        var (text, wasCrLf) = Normalize(content);
        var (find, _) = Normalize(oldText);
        var count = Occurrences(text, find);
        if (count != 1)
        {
            return count == 0
                ? $"The old text does not appear in {path}. Read the file again and copy it exactly."
                : $"The old text appears {count} times in {path}. Include more lines so it appears only once.";
        }

        var (replacement, _) = Normalize(newText);
        var updated = text.Replace(find, replacement, StringComparison.Ordinal);
        File.WriteAllText(full, wasCrLf ? updated.Replace("\n", "\r\n", StringComparison.Ordinal) : updated);
        Changed(full);
        return $"Replaced in {path}.";
    }

    public string WriteFile(
        [Description("Path relative to the solution folder.")] string path,
        [Description("The whole new content of the file.")] string content)
    {
        var full = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        Changed(full);
        return $"Wrote {path}.";
    }

    public async Task<string> RunTests(CancellationToken cancellationToken)
    {
        TestRuns++;
        if (!changedSinceTests)
        {
            RepeatedTestRuns++;
        }

        changedSinceTests = false;
        var start = new ProcessStartInfo("dotnet", "test")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            return "The tests did not finish within 5 minutes and were stopped.";
        }

        var log = $"Exit code {process.ExitCode}.\n{await output.ConfigureAwait(false)}{await errors.ConfigureAwait(false)}";
        return Cut(log, MaxTestOutput);
    }

    private void Changed(string full)
    {
        unchangedReads.Remove(full);
        changedSinceTests = true;
    }

    internal static string Cut(string text, int length)
    {
        if (text.Length <= length)
        {
            return text;
        }

        var half = length / 2;
        return string.Concat(text.AsSpan(0, half), $"\n... {text.Length - length} characters left out ...\n", text.AsSpan(text.Length - half));
    }

    /// <summary>A path inside the solution folder. Anything that points outside it is refused.</summary>
    internal string Resolve(string path)
    {
        var full = Path.GetFullPath(Path.Combine(root, path));
        var inside = full.Equals(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return inside ? full : throw new ArgumentException($"{path} is outside the solution folder.", nameof(path));
    }

    private IEnumerable<string> Files() =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(file => !Relative(file).Split('/').Any(part => SkippedFolders.Contains(part, StringComparer.OrdinalIgnoreCase)));

    private string Relative(string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

    private static (string Text, bool WasCrLf) Normalize(string text) =>
        (text.Replace("\r\n", "\n", StringComparison.Ordinal), text.Contains("\r\n", StringComparison.Ordinal));

    private static int Occurrences(string text, string find)
    {
        if (find.Length == 0)
        {
            return 0;
        }

        var count = 0;
        for (var index = text.IndexOf(find, StringComparison.Ordinal); index >= 0; index = text.IndexOf(find, index + find.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
