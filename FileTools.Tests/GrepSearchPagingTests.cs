using AITaskAgent.Core.Models;
using AITaskAgent.FileTools.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.FileTools.Tests;

/// <summary>Context lines, pages and the line clip of <c>grep_search</c>.</summary>
[Collection(FileToolsConfigurationCollection.Name)]
public sealed class GrepSearchPagingTests : IDisposable
{
    private readonly string _originalRoot = FileToolsConfiguration.RootDirectory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fta-grep-" + Guid.NewGuid());

    public GrepSearchPagingTests()
    {
        Directory.CreateDirectory(_root);
        FileToolsConfiguration.RootDirectory = _root;
    }

    public void Dispose()
    {
        FileToolsConfiguration.MaxSearchLineChars = GrepSearchTool.MaxLineChars;
        FileToolsConfiguration.RootDirectory = _originalRoot;
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static Task<string> SearchAsync(object arguments) =>
        new GrepSearchTool().ExecuteAsync(Newtonsoft.Json.JsonConvert.SerializeObject(arguments), new PipelineContext(), "test", NullLogger.Instance);

    private Task WriteAsync(string name, params string[] lines) => File.WriteAllLinesAsync(Path.Combine(_root, name), lines);

    private static List<int> LineNumbers(JArray items) => [.. items.Where(i => i["Filename"] != null).Select(i => (int)i["LineNumber"]!)];

    [Fact]
    public async Task Without_ContextLines_a_match_has_no_context()
    {
        await WriteAsync("u.pas", "begin", "  needle;", "end;");

        var match = (JObject)JArray.Parse(await SearchAsync(new { SearchPath = ".", Query = "needle" }))[0];

        Assert.Equal(["Filename", "LineNumber", "LineContent"], match.Properties().Select(p => p.Name));
    }

    [Fact]
    public async Task ContextLines_adds_the_numbered_lines_around_each_match_within_the_file()
    {
        await WriteAsync("u.pas", "  needle one", "  two", "  three", "needle four");

        var items = JArray.Parse(await SearchAsync(new { SearchPath = ".", Query = "needle", ContextLines = 2 }));

        Assert.Empty(items[0]["Before"]!);
        Assert.Equal(["2:   two", "3:   three"], items[0]["After"]!.Select(t => (string)t!));
        Assert.Equal(["2:   two", "3:   three"], items[1]["Before"]!.Select(t => (string)t!));
        Assert.Empty(items[1]["After"]!);
    }

    [Fact]
    public async Task Skip_and_Take_page_through_the_matches()
    {
        await WriteAsync("u.pas", [.. Enumerable.Range(1, 7).Select(i => "needle " + i)]);

        var second = JArray.Parse(await SearchAsync(new { SearchPath = ".", Query = "needle", Skip = 3, Take = 3 }));
        var last = JArray.Parse(await SearchAsync(new { SearchPath = ".", Query = "needle", Skip = 6, Take = 3 }));
        var past = await SearchAsync(new { SearchPath = ".", Query = "needle", Skip = 9 });

        Assert.Equal([4, 5, 6], LineNumbers(second));
        Assert.True((bool)second[^1]!["Truncated"]!);
        Assert.Contains("Skip=6", (string)second[^1]!["Note"]!);
        Assert.Equal([7], LineNumbers(last));
        Assert.Single(last);
        Assert.Equal("No results in this page (Skip=9). Total matches: 7. Try reducing Skip.", past);
    }

    [Fact]
    public async Task Take_stops_at_its_maximum()
    {
        await WriteAsync("u.pas", [.. Enumerable.Repeat("needle", 150)]);

        var items = JArray.Parse(await SearchAsync(new { SearchPath = ".", Query = "needle", Take = 1000 }));

        Assert.Equal(GrepSearchTool.MaxTake, LineNumbers(items).Count);
    }

    [Fact]
    public async Task The_line_clip_is_a_setting_and_zero_means_whole_lines()
    {
        var longLine = "needle " + new string('x', 5000);
        await WriteAsync("u.pas", longLine, longLine);
        var arguments = new { SearchPath = ".", Query = "needle", ContextLines = 1, Take = 1 };

        Assert.Equal(300, FileToolsConfiguration.MaxSearchLineChars);
        FileToolsConfiguration.MaxSearchLineChars = 0;
        var whole = JArray.Parse(await SearchAsync(arguments))[0];
        FileToolsConfiguration.MaxSearchLineChars = 10;
        var cut = JArray.Parse(await SearchAsync(arguments))[0];

        Assert.Equal(longLine, (string)whole["LineContent"]!);
        Assert.Equal("2: " + longLine, (string)whole["After"]![0]!);
        Assert.Equal("needle xxx…", (string)cut["LineContent"]!);
        Assert.Equal("2: needle xxx…", (string)cut["After"]![0]!);
        Assert.Throws<ArgumentOutOfRangeException>(() => FileToolsConfiguration.MaxSearchLineChars = -1);
    }
}
