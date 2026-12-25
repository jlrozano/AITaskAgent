using AITaskAgent.Core.Models;
using AITaskAgent.FileTools.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace AITaskAgent.FileTools.Tests;

/// <summary>
/// End-to-end sandbox check: every tool resolves its path argument (BaseFileTool.ResolvePath)
/// and then validates it against FileToolsConfiguration.AllowedDirectories
/// (BaseFileTool.ValidatePath) before touching disk. These tests exercise that boundary through
/// the real tools - not a re-implementation of the check - because that boundary is what actually
/// stands between an LLM-controlled path argument and the rest of the filesystem.
/// </summary>
[Collection(FileToolsConfigurationCollection.Name)]
public class PathSecurityTests : IDisposable
{
    private readonly string _originalRoot = FileToolsConfiguration.RootDirectory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fta-tests-" + Guid.NewGuid());
    private readonly string _outsideRoot = Path.Combine(Path.GetTempPath(), "fta-tests-outside-" + Guid.NewGuid());

    public PathSecurityTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outsideRoot);
        FileToolsConfiguration.RootDirectory = _root;
    }

    public void Dispose()
    {
        FileToolsConfiguration.RootDirectory = _originalRoot;
        FileToolsConfiguration.ClearAdditionalAllowedDirectories();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        try { Directory.Delete(_outsideRoot, recursive: true); } catch { /* best effort */ }
    }

    private static PipelineContext Context() => new();

    [Fact]
    public async Task ViewFileTool_rejects_a_relative_traversal_out_of_the_root()
    {
        var secret = Path.Combine(_outsideRoot, "secret.txt");
        await File.WriteAllTextAsync(secret, "top secret");

        var relativeEscape = Path.GetRelativePath(_root, secret);
        var tool = new ViewFileTool();
        var args = $$"""{"AbsolutePath": "{{relativeEscape.Replace("\\", "\\\\")}}"}""";

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance));
    }

    [Fact]
    public async Task ViewFileTool_rejects_an_absolute_path_outside_every_allowed_directory()
    {
        var secret = Path.Combine(_outsideRoot, "secret.txt");
        await File.WriteAllTextAsync(secret, "top secret");

        var tool = new ViewFileTool();
        var args = $$"""{"AbsolutePath": "{{secret.Replace("\\", "\\\\")}}"}""";

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance));
    }

    [Fact]
    public async Task ViewFileTool_reads_a_file_inside_the_root()
    {
        var file = Path.Combine(_root, "inside.txt");
        await File.WriteAllTextAsync(file, "hello");

        var tool = new ViewFileTool();
        var args = $$"""{"AbsolutePath": "{{file.Replace("\\", "\\\\")}}"}""";

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Contains("hello", result);
    }

    [Fact]
    public async Task ViewFileTool_reads_a_directory_granted_via_AddAllowedDirectory()
    {
        FileToolsConfiguration.AddAllowedDirectory(_outsideRoot);
        var file = Path.Combine(_outsideRoot, "granted.txt");
        await File.WriteAllTextAsync(file, "granted content");

        var tool = new ViewFileTool();
        var args = $$"""{"AbsolutePath": "{{file.Replace("\\", "\\\\")}}"}""";

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Contains("granted content", result);
    }

    /// <summary>A path outside the sandbox written without a drive: "/tmp/..." on Linux, "\Users\..." on Windows.</summary>
    private static string WithoutDrive(string path) => path[(Path.GetPathRoot(path)!.Length - 1)..];

    [Fact]
    public async Task ViewFileTool_never_reads_outside_through_a_rooted_path_without_drive()
    {
        // On Linux every absolute path looks like this; on Windows it is the root-relative form. Either way the file outside
        // must not be read: refused (Linux) or looked for under the root (Windows).
        var secret = Path.Combine(_outsideRoot, "secret.txt");
        await File.WriteAllTextAsync(secret, "top secret");
        var args = $$"""{"AbsolutePath": "{{WithoutDrive(secret).Replace("\\", "\\\\")}}"}""";

        try
        {
            var result = await new ViewFileTool().ExecuteAsync(args, Context(), "test", NullLogger.Instance);
            Assert.DoesNotContain("top secret", result);
        }
        catch (UnauthorizedAccessException)
        {
            // Refused: also fine.
        }
    }

    [Fact]
    public async Task WriteToFileTool_puts_a_rooted_path_that_names_no_existing_folder_under_the_root()
    {
        // The model's habit of writing "/src/Program.cs" for the project's own file keeps working on every OS.
        var top = "fta-no-such-top-" + Guid.NewGuid().ToString("N")[..8];
        var args = $$"""{"TargetFile": "/{{top}}/created.txt", "Overwrite": true, "CodeContent": "hello"}""";

        await new WriteToFileTool().ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(_root, top, "created.txt")));
    }

    [Fact]
    public async Task WriteToFileTool_refuses_to_write_outside_the_root()
    {
        var target = Path.Combine(_outsideRoot, "malicious.txt");

        var tool = new WriteToFileTool();
        var args = $$"""
            {"TargetFile": "{{target.Replace("\\", "\\\\")}}", "Overwrite": true, "CodeContent": "pwned"}
            """;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance));

        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task WriteToFileTool_writes_inside_the_root()
    {
        var target = Path.Combine(_root, "created.txt");

        var tool = new WriteToFileTool();
        var args = $$"""
            {"TargetFile": "{{target.Replace("\\", "\\\\")}}", "Overwrite": true, "CodeContent": "hello"}
            """;

        await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Equal("hello", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task WriteToFileTool_without_content_fails_and_keeps_the_existing_file()
    {
        // Audit 2026-11-15, A13: a model that names the content "Content" instead of "CodeContent"
        // used to overwrite the file with nothing and report success.
        var target = Path.Combine(_root, "keep.txt");
        await File.WriteAllTextAsync(target, "original");

        var tool = new WriteToFileTool();
        var args = $$"""
            {"TargetFile": "{{target.Replace("\\", "\\\\")}}", "Overwrite": true, "Content": "wrong key"}
            """;

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.StartsWith("Error:", result);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task WriteToFileTool_writes_an_explicitly_empty_file()
    {
        var target = Path.Combine(_root, "empty.txt");

        var tool = new WriteToFileTool();
        var args = $$"""
            {"TargetFile": "{{target.Replace("\\", "\\\\")}}", "Overwrite": true, "CodeContent": ""}
            """;

        await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Equal("", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task FindByNameTool_does_not_list_files_outside_every_allowed_directory()
    {
        // Audit 2026-11-15, A14: the pattern reaches the globbing matcher as is, and ".." walks up.
        await File.WriteAllTextAsync(Path.Combine(_outsideRoot, "secret.txt"), "top secret");
        var pattern = $"../{Path.GetFileName(_outsideRoot)}/**/*";

        var tool = new FindByNameTool();
        var args = $$"""{"Directory": "{{_root.Replace("\\", "\\\\")}}", "Pattern": "{{pattern}}"}""";

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.DoesNotContain("secret.txt", result);
    }

    [Fact]
    public async Task FindByNameTool_lists_files_of_another_allowed_directory()
    {
        FileToolsConfiguration.AddAllowedDirectory(_outsideRoot);
        await File.WriteAllTextAsync(Path.Combine(_outsideRoot, "granted.txt"), "granted");
        var pattern = $"../{Path.GetFileName(_outsideRoot)}/**/*";

        var tool = new FindByNameTool();
        var args = $$"""{"Directory": "{{_root.Replace("\\", "\\\\")}}", "Pattern": "{{pattern}}"}""";

        var result = await tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance);

        Assert.Contains("granted.txt", result);
    }

    [Fact]
    public async Task ListDirTool_rejects_a_directory_outside_every_allowed_directory()
    {
        var tool = new ListDirTool();
        var args = $$"""{"DirectoryPath": "{{_outsideRoot.Replace("\\", "\\\\")}}"}""";

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => tool.ExecuteAsync(args, Context(), "test", NullLogger.Instance));
    }
}
