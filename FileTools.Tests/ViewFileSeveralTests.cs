using AITaskAgent.Core.Models;
using AITaskAgent.FileTools.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace AITaskAgent.FileTools.Tests;

/// <summary><c>view_file</c> with a list of paths: one header per file, one error per file, the limits applied to each.</summary>
[Collection(FileToolsConfigurationCollection.Name)]
public sealed class ViewFileSeveralTests : IDisposable
{
    private readonly string _originalRoot = FileToolsConfiguration.RootDirectory;
    private readonly string _base = Path.Combine(Path.GetTempPath(), "fta-several-" + Guid.NewGuid());
    private readonly string _root;

    public ViewFileSeveralTests()
    {
        _root = Path.Combine(_base, "root");
        Directory.CreateDirectory(_root);
        FileToolsConfiguration.RootDirectory = _root;
        File.WriteAllText(Path.Combine(_root, "Unit1.pas"), "unit Unit1;\nend.\n");
        File.WriteAllText(Path.Combine(_root, "Unit1.dfm"), "object Form1: TForm1\nend\n");
    }

    public void Dispose()
    {
        FileToolsConfiguration.MaxViewLines = 800;
        FileToolsConfiguration.RootDirectory = _originalRoot;
        try { Directory.Delete(_base, recursive: true); } catch { /* best effort */ }
    }

    private static Task<string> ViewAsync(object arguments) =>
        new ViewFileTool().ExecuteAsync(Newtonsoft.Json.JsonConvert.SerializeObject(arguments), new PipelineContext(), "test", NullLogger.Instance);

    private static int Count(string text, string part) => (text.Length - text.Replace(part, "").Length) / part.Length;

    [Fact]
    public async Task Several_files_come_in_one_call_each_under_its_header_in_the_order_asked()
    {
        var result = await ViewAsync(new { AbsolutePaths = new[] { "Unit1.pas", "Unit1.dfm" } });

        Assert.Equal(2, Count(result, "File Path: "));
        Assert.Equal(2, Count(result, "Total Lines: 2"));
        Assert.True(result.IndexOf("1: unit Unit1;", StringComparison.Ordinal) < result.IndexOf("1: object Form1: TForm1", StringComparison.Ordinal));
        Assert.True(result.IndexOf("Unit1.dfm`", StringComparison.Ordinal) > result.IndexOf("2: end.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_missing_a_refused_and_a_binary_file_report_their_own_error_and_the_others_are_shown()
    {
        var outside = Path.Combine(_base, "secret.txt");
        await File.WriteAllTextAsync(outside, "outside-content");
        await File.WriteAllBytesAsync(Path.Combine(_root, "blob.res"), [1, 0, 2, 0]);

        var result = await ViewAsync(new { AbsolutePaths = new[] { "none.pas", outside, "../secret.txt", "blob.res", "Unit1.pas" } });

        var sections = result.Split("File Path: ", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, sections.Length); // the two spellings of the outside file are one file
        Assert.Contains("none.pas", sections[0]);
        Assert.Contains("Error: File not found", sections[0]);
        Assert.Contains("secret.txt", sections[1]);
        Assert.Contains("Error: Access denied", sections[1]);
        Assert.Contains("blob.res", sections[2]);
        Assert.Contains("Binary file content not displayed.", sections[2]);
        Assert.Contains("1: unit Unit1;", sections[3]);
        Assert.DoesNotContain("outside-content", result);
    }

    [Fact]
    public async Task A_refused_path_given_as_AbsolutePath_alone_still_fails_the_call()
    {
        var outside = Path.Combine(_base, "secret.txt");
        await File.WriteAllTextAsync(outside, "outside-content");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ViewAsync(new { AbsolutePath = outside }));
    }

    [Fact]
    public async Task The_line_limit_applies_to_each_file()
    {
        await File.WriteAllLinesAsync(Path.Combine(_root, "a.pas"), Enumerable.Range(1, 50).Select(i => "a" + i));
        await File.WriteAllLinesAsync(Path.Combine(_root, "b.pas"), Enumerable.Range(1, 50).Select(i => "b" + i));
        FileToolsConfiguration.MaxViewLines = 10;

        var result = await ViewAsync(new { AbsolutePaths = new[] { "a.pas", "b.pas" } });

        Assert.Equal(2, Count(result, "Showing lines 1 to 10"));
        Assert.Contains("10: b10", result);
        Assert.DoesNotContain("11: ", result);
    }

    [Fact]
    public async Task AbsolutePath_and_AbsolutePaths_add_up_without_repeating_and_one_of_them_is_needed()
    {
        var both = await ViewAsync(new { AbsolutePath = "Unit1.pas", AbsolutePaths = new[] { "Unit1.pas", "Unit1.dfm" } });
        var alias = await ViewAsync(new { paths = new[] { "Unit1.dfm" } });
        var none = await ViewAsync(new { AbsolutePaths = Array.Empty<string>() });

        Assert.Equal(2, Count(both, "File Path: "));
        Assert.Contains("1: object Form1: TForm1", alias);
        Assert.Equal("Error: AbsolutePath or AbsolutePaths is required.", none);
    }

    [Fact]
    public void The_definition_offers_the_list_and_asks_to_read_related_files_together()
    {
        var tool = new ViewFileTool();
        var schema = Newtonsoft.Json.Linq.JObject.Parse(tool.GetDefinition().ParametersJsonSchema);

        Assert.Equal("array", (string)schema["properties"]!["AbsolutePaths"]!["type"]!);
        Assert.Null(schema["required"]);
        Assert.Contains("AbsolutePaths", tool.Description);
        Assert.Contains(".pas and its .dfm", tool.UsageGuidelines);
    }
}
