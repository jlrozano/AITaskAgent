using AITaskAgent.Core.Models;
using AITaskAgent.FileTools.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace AITaskAgent.FileTools.Tests;

/// <summary>
/// Round-trip behaviour of the search and edit tools through their public ExecuteAsync, not just
/// the pure helpers underneath - confirms the JSON argument parsing and path resolution actually
/// wire correctly into FileToolsHelper/the filesystem.
/// </summary>
[Collection(FileToolsConfigurationCollection.Name)]
public class ToolBehaviorTests : IDisposable
{
    private readonly string _originalRoot = FileToolsConfiguration.RootDirectory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fta-tests-" + Guid.NewGuid());

    public ToolBehaviorTests()
    {
        Directory.CreateDirectory(_root);
        FileToolsConfiguration.RootDirectory = _root;
    }

    public void Dispose()
    {
        FileToolsConfiguration.RootDirectory = _originalRoot;
        FileToolsConfiguration.ClearAdditionalAllowedDirectories();
        FileToolsConfiguration.SearchExcludedDirectories = null!;
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static PipelineContext Context() => new();

    [Fact]
    public async Task Arguments_still_wrong_after_the_unquoted_value_repair_get_the_same_retry_guidance()
    {
        // The unquoted values are repaired ("abc" quoted), then StartLine cannot be an int: the model has to be told to send
        // the call again, as for any other malformed arguments, not just handed the bare conversion error.
        var result = await new ViewFileTool().ExecuteAsync(
            """{"AbsolutePath": notes.txt, "StartLine": abc}""", Context(), "test", NullLogger.Instance);

        Assert.Contains("TOOL_CALL_ERROR: Invalid arguments format.", result);
        Assert.Contains("Guidance:", result);
        Assert.Contains("Received: {\"AbsolutePath\": notes.txt", result);
    }

    [Fact]
    public async Task ReplaceFileContentTool_replaces_the_unique_match()
    {
        var file = Path.Combine(_root, "target.cs");
        await File.WriteAllTextAsync(file, "line1\nold value\nline3");

        var tool = new ReplaceFileContentTool();
        var args = $$"""
            {
                "TargetFile": "{{file.Replace("\\", "\\\\")}}",
                "TargetContent": "old value",
                "ReplacementContent": "new value",
                "StartLine": 2,
                "EndLine": 2,
                "AllowMultiple": false
            }
            """;

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Contains("Successfully replaced", result);
        Assert.Equal("line1\nnew value\nline3", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task ReplaceFileContentTool_reports_a_miss_without_throwing()
    {
        var file = Path.Combine(_root, "target.cs");
        await File.WriteAllTextAsync(file, "line1\nline2");

        var tool = new ReplaceFileContentTool();
        var args = $$"""
            {
                "TargetFile": "{{file.Replace("\\", "\\\\")}}",
                "TargetContent": "does not exist",
                "ReplacementContent": "x",
                "StartLine": 1,
                "EndLine": 2,
                "AllowMultiple": false
            }
            """;

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Contains("Error", result);
        Assert.Equal("line1\nline2", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task MultiReplaceFileContentTool_applies_chunks_bottom_to_top_without_shifting_earlier_lines()
    {
        var file = Path.Combine(_root, "target.cs");
        await File.WriteAllTextAsync(file, "first\nsecond\nthird");

        var tool = new MultiReplaceFileContentTool();
        var args = $$"""
            {
                "TargetFile": "{{file.Replace("\\", "\\\\")}}",
                "CodeMarkdownLanguage": "text",
                "Instruction": "test",
                "Description": "test",
                "Complexity": 1,
                "ReplacementChunks": [
                    { "TargetContent": "first", "ReplacementContent": "FIRST", "StartLine": 1, "EndLine": 1, "AllowMultiple": false },
                    { "TargetContent": "third", "ReplacementContent": "THIRD", "StartLine": 3, "EndLine": 3, "AllowMultiple": false }
                ]
            }
            """;

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Contains("Successfully replaced 2 chunks", result);
        Assert.Equal("FIRST\nsecond\nTHIRD", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task GrepSearchTool_finds_a_literal_match_in_a_file()
    {
        var file = Path.Combine(_root, "code.cs");
        await File.WriteAllTextAsync(file, "public class Foo { }\npublic class Bar { }");

        var tool = new GrepSearchTool();
        var args = $$"""
            {"SearchPath": "{{file.Replace("\\", "\\\\")}}", "Query": "class Bar", "CaseInsensitive": false, "IsRegex": false}
            """;

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Contains("class Bar", result);
        Assert.DoesNotContain("class Foo", result);
    }

    [Fact]
    public async Task GrepSearchTool_reports_no_results_instead_of_an_empty_body()
    {
        var file = Path.Combine(_root, "code.cs");
        await File.WriteAllTextAsync(file, "nothing interesting here");

        var tool = new GrepSearchTool();
        var args = $$"""
            {"SearchPath": "{{file.Replace("\\", "\\\\")}}", "Query": "needle", "CaseInsensitive": false, "IsRegex": false}
            """;

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Equal("No results found", result);
    }

    /// <summary>
    /// A directory search on a large repository: no version-control, build or dependency folders, nothing under the
    /// host's excluded directories, no binaries, files in ordinal order and a trailing element without Filename when the
    /// cap is reached, so the same search gives the same capped answer every time.
    /// </summary>
    [Fact]
    public async Task GrepSearchTool_skips_tooling_folders_host_exclusions_and_binaries_and_says_when_it_is_capped()
    {
        foreach (var dir in new[] { "src", ".git", "node_modules/lib", "bin", "work/.data" })
            Directory.CreateDirectory(Path.Combine(_root, dir));
        for (var i = 0; i < 60; i++)
            await File.WriteAllTextAsync(Path.Combine(_root, "src", $"F{i:D2}.java"), "class F { String s = \"needle\"; }\n");
        await File.WriteAllTextAsync(Path.Combine(_root, ".git", "config"), "needle\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "node_modules", "lib", "x.js"), "needle\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "bin", "out.txt"), "needle\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "work", ".data", "report.md"), "needle\n");
        await File.WriteAllBytesAsync(Path.Combine(_root, "blob.dat"), [0x6E, 0x65, 0x65, 0x64, 0x6C, 0x65, 0x00, 0x01]);
        FileToolsConfiguration.SearchExcludedDirectories = [Path.Combine(_root, "work", ".data")];

        var tool = new GrepSearchTool();
        var args = $$"""{"SearchPath": "{{_root.Replace("\\", "\\\\")}}", "Query": "needle"}""";
        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        var items = Newtonsoft.Json.Linq.JArray.Parse(result);
        var matches = items.Where(i => i["Filename"] != null).Select(i => (string)i["Filename"]!).ToList();
        Assert.Equal(GrepSearchTool.MaxMatches, matches.Count);
        Assert.All(matches, m => Assert.StartsWith("src", m));
        Assert.Equal(Path.Combine("src", "F00.java"), matches[0]);
        Assert.Equal(Path.Combine("src", "F49.java"), matches[^1]);
        var last = items[^1];
        Assert.Null(last?["Filename"]);
        Assert.True((bool)last!["Truncated"]!);

        // The same folder searched on purpose is searched.
        var direct = await tool.ExecuteAsync($$"""{"SearchPath": "{{Path.Combine(_root, "bin").Replace("\\", "\\\\")}}", "Query": "needle"}""",
            Context(), "test", NullLogger.Instance);
        Assert.Contains("out.txt", direct);
    }

    [Fact]
    public async Task GrepSearchTool_cuts_a_very_long_matching_line()
    {
        var file = Path.Combine(_root, "min.js");
        await File.WriteAllTextAsync(file, "var a='needle';" + new string('x', 5000));

        var result = await new GrepSearchTool().ExecuteAsync(
            $$"""{"SearchPath": "{{file.Replace("\\", "\\\\")}}", "Query": "needle"}""", Context(), "test", NullLogger.Instance);

        var line = (string)Newtonsoft.Json.Linq.JArray.Parse(result)[0]["LineContent"]!;
        Assert.Equal(GrepSearchTool.MaxLineChars + 1, line.Length);
        Assert.EndsWith("…", line);
    }

    [Fact]
    public async Task GrepSearchTool_says_which_files_it_skipped_for_size_and_searches_one_given_as_SearchPath()
    {
        // Before, a file over 1 MB was skipped in silence, even when it was the SearchPath itself.
        var big = Path.Combine(_root, "big.log");
        await File.WriteAllTextAsync(big, new string('x', 1024 * 1024) + "\nneedle\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "small.txt"), "needle\n");

        var inFolder = await new GrepSearchTool().ExecuteAsync(
            $$"""{"SearchPath": "{{_root.Replace("\\", "\\\\")}}", "Query": "needle"}""", Context(), "test", NullLogger.Instance);
        var items = Newtonsoft.Json.Linq.JArray.Parse(inFolder);
        Assert.Equal(["small.txt"], items.Where(i => i["Filename"] != null).Select(i => (string)i["Filename"]!));
        var note = items.Single(i => i["Incomplete"] != null);
        Assert.Contains("1 file(s) over 1 MB were not searched (big.log)", (string)note["Note"]!);

        var direct = await new GrepSearchTool().ExecuteAsync(
            $$"""{"SearchPath": "{{big.Replace("\\", "\\\\")}}", "Query": "needle"}""", Context(), "test", NullLogger.Instance);
        Assert.Equal(2, (int)Newtonsoft.Json.Linq.JArray.Parse(direct)[0]["LineNumber"]!);
    }

    [Fact]
    public async Task GrepSearchTool_says_which_files_it_could_not_read_instead_of_presenting_a_partial_search_as_complete()
    {
        var locked = Path.Combine(_root, "locked.txt");
        await File.WriteAllTextAsync(locked, "needle\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "open.txt"), "nothing\n");

        string result;
        await using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await new GrepSearchTool().ExecuteAsync(
                $$"""{"SearchPath": "{{_root.Replace("\\", "\\\\")}}", "Query": "needle"}""", Context(), "test", NullLogger.Instance);
        }

        // Before: "No results found", as if the locked file had been searched.
        if (OperatingSystem.IsWindows())
            Assert.Equal("No results found\nNote: 1 file(s) could not be read (locked.txt).", result);
    }

    [Fact]
    public async Task ViewFileTool_shows_an_empty_file_as_empty_not_as_an_error()
    {
        var file = Path.Combine(_root, "empty.txt");
        await File.WriteAllTextAsync(file, "");

        var result = await new ViewFileTool().ExecuteAsync(
            $$"""{"AbsolutePath": "{{file.Replace("\\", "\\\\")}}"}""", Context(), "test", NullLogger.Instance);

        // Before: "Error: StartLine cannot be greater than EndLine."
        Assert.DoesNotContain("Error", result);
        Assert.Contains("Total Lines: 0", result);
        Assert.Contains("(The file is empty.)", result);
    }

    [Fact]
    public async Task ViewFileTool_start_line_past_the_end_without_end_line_is_end_of_file_not_a_range_error()
    {
        var file = Path.Combine(_root, "short.txt");
        await File.WriteAllTextAsync(file, "a\nb\n");

        var result = await new ViewFileTool().ExecuteAsync(
            $$"""{"AbsolutePath": "{{file.Replace("\\", "\\\\")}}", "StartLine": 5}""", Context(), "test", NullLogger.Instance);

        Assert.Equal("End of file reached.", result);
    }

    [Fact]
    public async Task ViewFileTool_cuts_a_very_long_line_and_says_how_long_it_was()
    {
        var file = Path.Combine(_root, "min.js");
        await File.WriteAllTextAsync(file, "short\n" + new string('x', 5000) + "\n");

        var result = await new ViewFileTool().ExecuteAsync(
            $$"""{"AbsolutePath": "{{file.Replace("\\", "\\\\")}}"}""", Context(), "test", NullLogger.Instance);

        var line = result.ReplaceLineEndings("\n").Split('\n').Single(l => l.StartsWith("2: "));
        Assert.Equal($"2: {new string('x', ViewFileTool.MaxLineChars)}… [line cut: 5000 characters]", line);
        Assert.Contains("Showing lines 1 to 2", result);
    }

    [Fact]
    public async Task FindByNameTool_applies_Extensions_together_with_Pattern()
    {
        // Before, Extensions was ignored whenever a Pattern came.
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "a.cs"), "");
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "b.txt"), "");
        await File.WriteAllTextAsync(Path.Combine(_root, "c.cs"), "");

        var result = await new FindByNameTool().ExecuteAsync(
            $$"""{"Directory": "{{_root.Replace("\\", "\\\\")}}", "Pattern": "src/**/*", "Extensions": ["cs"]}""", Context(), "test", NullLogger.Instance);

        Assert.Contains("Found 1 total matches", result);
        Assert.Contains("a.cs", result);
        Assert.DoesNotContain("b.txt", result);
        Assert.DoesNotContain("c.cs", result);
    }

    [Fact]
    public async Task ReplaceFileContentTool_keeps_the_line_endings_of_a_mixed_file()
    {
        var file = Path.Combine(_root, "mixed.txt");
        await File.WriteAllTextAsync(file, "one\r\ntwo\nold\nfour\r\n");

        var result = await new ReplaceFileContentTool().ExecuteAsync($$"""
            {"TargetFile": "{{file.Replace("\\", "\\\\")}}", "TargetContent": "old", "ReplacementContent": "new", "StartLine": 3, "EndLine": 3, "AllowMultiple": false}
            """, Context(), "test", NullLogger.Instance);

        Assert.Contains("Successfully replaced", result);
        // Before: every "\n" became "\r\n", the style of the first line.
        Assert.Equal("one\r\ntwo\nnew\nfour\r\n", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task FindByNameTool_finds_files_matching_the_extension_recursively()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        await File.WriteAllTextAsync(Path.Combine(_root, "a.cs"), "");
        await File.WriteAllTextAsync(Path.Combine(_root, "sub", "b.cs"), "");
        await File.WriteAllTextAsync(Path.Combine(_root, "c.txt"), "");

        var tool = new FindByNameTool();
        var args = $$"""{"Directory": "{{_root.Replace("\\", "\\\\")}}", "Pattern": "**/*.cs"}""";

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Contains("a.cs", result);
        Assert.Contains("b.cs", result);
        Assert.DoesNotContain("c.txt", result);
    }

    [Fact]
    public async Task ListDirTool_lists_files_and_subdirectories_of_the_resolved_directory()
    {
        Directory.CreateDirectory(Path.Combine(_root, "subdir"));
        await File.WriteAllTextAsync(Path.Combine(_root, "file.txt"), "x");

        var tool = new ListDirTool();
        var args = $$"""{"DirectoryPath": "{{_root.Replace("\\", "\\\\")}}"}""";

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Contains("file.txt", result);
        Assert.Contains("subdir", result);
    }
}
