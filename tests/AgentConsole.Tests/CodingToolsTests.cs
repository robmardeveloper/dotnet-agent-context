using Xunit;

namespace AgentConsole.Tests;

public sealed class CodingToolsTests : IDisposable
{
    private readonly string workspace = Directory.CreateTempSubdirectory("agent-tools-").FullName;
    private readonly CodingTools tools;

    public CodingToolsTests()
    {
        tools = new CodingTools(workspace);
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        Directory.CreateDirectory(Path.Combine(workspace, "src", "bin"));
        File.WriteAllText(Path.Combine(workspace, "src", "Booking.cs"), "class Booking\r\n{\r\n    int Hours = 24;\r\n}\r\n");
        File.WriteAllText(Path.Combine(workspace, "src", "bin", "Booking.dll"), "binary");
    }

    public void Dispose() => Directory.Delete(workspace, recursive: true);

    [Fact]
    public void ListFiles_SkipsBuildOutput()
    {
        Assert.Equal("src/Booking.cs", tools.ListFiles());
    }

    [Fact]
    public void ReadFile_NumbersTheLines()
    {
        Assert.StartsWith("   1: class Booking\n   2: {\n", tools.ReadFile("src/Booking.cs"), StringComparison.Ordinal);
        Assert.Equal("There is no file at nope.cs.", tools.ReadFile("nope.cs"));
    }

    [Fact]
    public void Search_ReturnsPathAndLine()
    {
        Assert.Equal("src/Booking.cs:3: int Hours = 24;\n", tools.Search("hours"));
    }

    [Fact]
    public void ReplaceInFile_UniqueText_ReplacesItAndKeepsTheLineEndings()
    {
        var answer = tools.ReplaceInFile("src/Booking.cs", "{\n    int Hours = 24;", "{\n    int Hours = 48;");

        Assert.Equal("Replaced in src/Booking.cs.", answer);
        Assert.Equal("class Booking\r\n{\r\n    int Hours = 48;\r\n}\r\n", File.ReadAllText(Path.Combine(workspace, "src", "Booking.cs")));
    }

    [Fact]
    public void ReplaceInFile_TextMissingOrRepeated_ChangesNothing()
    {
        Assert.StartsWith("The old text does not appear", tools.ReplaceInFile("src/Booking.cs", "Minutes", "x"), StringComparison.Ordinal);
        Assert.StartsWith("The old text appears 2 times", tools.ReplaceInFile("src/Booking.cs", "n", "x"), StringComparison.Ordinal);
        Assert.Contains("Hours = 24", File.ReadAllText(Path.Combine(workspace, "src", "Booking.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void WriteFile_CreatesTheFolders()
    {
        tools.WriteFile("tests/New/NewTests.cs", "class NewTests;");

        Assert.Equal("class NewTests;", File.ReadAllText(Path.Combine(workspace, "tests", "New", "NewTests.cs")));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("src/../../outside.txt")]
    public void Resolve_PathOutsideTheWorkspace_IsRefused(string path)
    {
        Assert.Throws<ArgumentException>(() => tools.Resolve(path));
    }

    [Fact]
    public void Cut_LongText_KeepsBothEnds()
    {
        var cut = CodingTools.Cut(new string('a', 50) + new string('b', 50), 20);

        Assert.StartsWith("aaaaaaaaaa\n... 80 characters left out ...\n", cut, StringComparison.Ordinal);
        Assert.EndsWith("bbbbbbbbbb", cut, StringComparison.Ordinal);
    }
}
