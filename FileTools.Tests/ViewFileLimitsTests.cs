using AITaskAgent.Core.Models;
using AITaskAgent.FileTools.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace AITaskAgent.FileTools.Tests;

/// <summary>The limits of <c>view_file</c> are settings of <see cref="FileToolsConfiguration"/>, and the tool states the ones in effect.</summary>
[Collection(FileToolsConfigurationCollection.Name)]
public sealed class ViewFileLimitsTests : IDisposable
{
    private readonly string _originalRoot = FileToolsConfiguration.RootDirectory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fta-limits-" + Guid.NewGuid());

    public ViewFileLimitsTests()
    {
        Directory.CreateDirectory(_root);
        FileToolsConfiguration.RootDirectory = _root;
    }

    public void Dispose()
    {
        FileToolsConfiguration.MaxViewLines = 800;
        FileToolsConfiguration.MaxViewLineChars = ViewFileTool.MaxLineChars;
        FileToolsConfiguration.RootDirectory = _originalRoot;
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private async Task<string[]> ViewAsync(int lines, int width)
    {
        await File.WriteAllLinesAsync(Path.Combine(_root, "unit.pas"), Enumerable.Repeat(new string('x', width), lines));
        var result = await new ViewFileTool().ExecuteAsync("""{"AbsolutePath": "unit.pas"}""", new PipelineContext(), "test", NullLogger.Instance);
        return result.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
    }

    [Fact]
    public async Task By_default_800_lines_of_2000_characters_and_the_tool_says_so()
    {
        var shown = await ViewAsync(lines: 900, width: 2500);

        Assert.Equal(800, FileToolsConfiguration.MaxViewLines);
        Assert.Equal(2000, FileToolsConfiguration.MaxViewLineChars);
        Assert.Equal("Showing lines 1 to 800", shown[2]);
        Assert.EndsWith("… [line cut: 2500 characters]", shown[3]);
        var tool = new ViewFileTool();
        Assert.Contains("at most 800 lines at a time", tool.Description);
        Assert.Contains("longer than 2000 characters are cut", tool.Description);
        Assert.Contains("use view_file_outline first", tool.UsageGuidelines);
    }

    [Fact]
    public async Task Zero_means_no_limit_and_the_tool_asks_for_the_whole_file_in_one_call()
    {
        FileToolsConfiguration.MaxViewLines = 0;
        FileToolsConfiguration.MaxViewLineChars = 0;

        var shown = await ViewAsync(lines: 3000, width: 5000);

        Assert.Equal("Showing lines 1 to 3000", shown[2]);
        Assert.Equal(3003, shown.Length);
        Assert.Equal("3000: " + new string('x', 5000), shown[^1]);
        var tool = new ViewFileTool();
        foreach (var text in new[] { tool.Description, tool.UsageGuidelines! })
        {
            Assert.Contains("whole file in one call, without StartLine or EndLine", text);
            Assert.DoesNotContain("800", text);
            Assert.DoesNotContain("use view_file_outline first", text);
        }

        Assert.DoesNotContain("are cut", tool.Description);
        Assert.Equal(tool.Description, tool.GetDefinition().Description);
    }

    [Fact]
    public async Task Other_limits_apply_and_are_stated()
    {
        FileToolsConfiguration.MaxViewLines = 10;
        FileToolsConfiguration.MaxViewLineChars = 20;

        var shown = await ViewAsync(lines: 50, width: 30);

        Assert.Equal("Showing lines 1 to 10", shown[2]);
        Assert.Equal($"10: {new string('x', 20)}… [line cut: 30 characters]", shown[^1]);
        Assert.Contains("at most 10 lines at a time", new ViewFileTool().Description);
        Assert.Contains("longer than 20 characters are cut", new ViewFileTool().Description);
    }

    [Fact]
    public void A_negative_limit_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FileToolsConfiguration.MaxViewLines = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => FileToolsConfiguration.MaxViewLineChars = -1);
    }
}
