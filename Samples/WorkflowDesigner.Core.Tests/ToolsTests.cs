using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary><c>FileToolsConfiguration</c> is process-wide: the classes that apply roots run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FileToolsCollection
{
    public const string Name = "FileToolsConfiguration";
}

/// <summary>
/// Tools of a run (architecture §10.2): the catalog hint, <c>ToolCatalog</c>, the names an LLM step gives in
/// <c>tools</c> (validation and run), and the confinement of the file tools to the roots the Core applies.
/// </summary>
[Collection(FileToolsCollection.Name)]
public sealed class ToolsTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "wfd-tools", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            // The link first, on its own: never through it.
            string link = Path.Combine(_base, "root", "escape");
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }

            Directory.Delete(_base, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task The_catalog_marks_the_tools_of_an_llm_step_and_lists_the_file_tools()
    {
        await using TestWorkspace ws = new();
        JsonObject tools = (JsonObject)ws.Catalog.Catalog.Steps.Single(s => s.Tag == "LlmStep").Parameters["properties"]!["tools"]!;
        Assert.Equal("tools", tools["x-editor"]!.GetValue<string>());
        Assert.Equal("array", tools["type"]!.GetValue<string>());

        ToolListing listing = await new ToolCatalog().ListAsync(ws.Environment);
        Assert.Contains(listing.Tools, t => t.Name == "view_file" && t.Source == "FileTools" && t.Parameters is JsonObject);
        Assert.DoesNotContain(listing.Tools, t => t.Source.StartsWith("Mcp:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unknown_tool_name_is_a_validation_error_listing_the_available_ones()
    {
        await using TestWorkspace ws = new();
        ws.UseScriptedEnvironment();

        ValidationResult ok = await ws.Validator.ValidateYamlAsync(ws.Main, """
            name: t
            steps:
              - { id: ask, type: LlmStep, userPrompt: hi, tools: [view_file, LIST_DIR] }
            """);
        Assert.True(ok.Ok, string.Join(" | ", ok.Errors.Select(e => e.Message)));

        ValidationResult bad = await ws.Validator.ValidateYamlAsync(ws.Main, """
            name: t
            steps:
              - id: ask
                type: LlmStep
                userPrompt: hi
                tools: [view_file, nope]
            """);
        WorkflowError error = Assert.Single(bad.Errors);
        Assert.Contains("'nope'", error.Message);
        Assert.Contains("view_file", error.Message);
        Assert.Equal("ask", error.StepId);
        Assert.Equal(6, error.Line);
    }

    [Fact]
    public async Task Disabled_file_tools_are_not_available()
    {
        await using TestWorkspace ws = new();
        ws.UseScriptedEnvironment();
        JsonObject env = ws.Environment.Read();
        env["FileTools"] = new JsonObject { ["Enabled"] = false };
        ws.Environment.Save(env);

        ValidationResult result = await ws.Validator.ValidateYamlAsync(ws.Main, """
            name: t
            steps:
              - { id: ask, type: LlmStep, userPrompt: hi, tools: [view_file] }
            """);

        Assert.Contains("Available tools: (none)", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task A_run_offers_the_model_only_the_tools_its_step_names()
    {
        await using TestWorkspace ws = new(_ => "done");
        ws.UseScriptedEnvironment();
        ws.Store.SaveWorkflow("""
            name: t
            steps:
              - { id: ask, type: LlmStep, userPrompt: hi, tools: [view_file, list_dir] }
              - { id: plain, type: LlmStep, userPrompt: again }
            """);

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal([["view_file", "list_dir"], []], ws.Llm.ToolNames.ToArray());
    }

    [Fact]
    public async Task An_mcp_server_that_cannot_start_is_reported_without_its_secrets_and_explains_a_missing_tool()
    {
        await using TestWorkspace ws = new();
        ws.UseScriptedEnvironment();
        JsonObject env = ws.Environment.Read();
        env["Mcp"] = JsonNode.Parse("""
            [ { "Name": "broken", "TransportType": "Stdio", "Command": "wfd-no-such-command-xyz",
                "EnvironmentVariables": { "TOKEN": "very-secret-value" }, "TimeoutSeconds": 10 } ]
            """);
        ws.Environment.Save(env);

        ToolListing listing = await new ToolCatalog().ListAsync(ws.Environment);
        string problem = Assert.Single(listing.Problems);
        Assert.Contains("broken", problem);
        Assert.DoesNotContain("very-secret-value", problem);
        Assert.Contains(listing.Tools, t => t.Source == "FileTools");

        ValidationResult result = await ws.Validator.ValidateYamlAsync(ws.Main, """
            name: t
            steps:
              - { id: ask, type: LlmStep, userPrompt: hi, tools: [remote_tool] }
            """);
        string message = Assert.Single(result.Errors).Message;
        Assert.Contains("'remote_tool'", message);
        Assert.Contains("MCP server 'broken'", message);
        Assert.DoesNotContain("very-secret-value", message);
    }

    // ── Confinement of the file tools (roots applied by the Core) ────────────

    private async Task<(string Root, string Extra, string Outside, Func<string, string, Task<string>> Call)> ConfinedAsync()
    {
        string root = Directory.CreateDirectory(Path.Combine(_base, "root")).FullName;
        string extra = Directory.CreateDirectory(Path.Combine(_base, "extra")).FullName;
        string outside = Directory.CreateDirectory(Path.Combine(_base, "outside")).FullName;
        Directory.CreateDirectory(Path.Combine(_base, "root2"));
        await File.WriteAllTextAsync(Path.Combine(root, "in.txt"), "inside");
        await File.WriteAllTextAsync(Path.Combine(extra, "extra.txt"), "extra");
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "secret");
        await File.WriteAllTextAsync(Path.Combine(_base, "root2", "secret.txt"), "secret");

        JsonObject env = new()
        {
            ["FileTools"] = new JsonObject { ["RootDirectory"] = root, ["AdditionalAllowedDirectories"] = new JsonArray(extra) }
        };
        FileToolsScope.Apply(EngineSettings.FileTools(env));
        EngineToolSet set = await new ToolCatalog()
            .ForRunAsync(env, includeMcp: false, CancellationToken.None);

        Task<string> Call(string tool, string argumentsJson)
            => set.Tools.Single(t => t.Tool.Name == tool).Tool.ExecuteAsync(argumentsJson, new LlmPipelineContext(), "test", NullLogger.Instance);

        return (root, extra, outside, Call);
    }

    private static string Json(string path) => System.Text.Json.JsonSerializer.Serialize(path);

    [Fact]
    public async Task File_tools_read_inside_the_root_and_the_additional_folders()
    {
        var (root, extra, _, call) = await ConfinedAsync();

        Assert.Contains("inside", await call("view_file", $$"""{ "AbsolutePath": "in.txt" }"""));
        Assert.Contains("inside", await call("view_file", $$"""{ "AbsolutePath": {{Json(Path.Combine(root, "in.txt"))}} }"""));
        Assert.Contains("extra", await call("view_file", $$"""{ "AbsolutePath": {{Json(Path.Combine(extra, "extra.txt"))}} }"""));
    }

    [Theory]
    [InlineData("../outside/secret.txt")]
    [InlineData("..\\outside\\secret.txt")]
    [InlineData("sub/../../outside/secret.txt")]
    [InlineData("/../outside/secret.txt")]
    [InlineData("../root2/secret.txt")]
    public async Task File_tools_refuse_relative_paths_that_climb_out_of_the_root(string path)
    {
        var (_, _, _, call) = await ConfinedAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => call("view_file", $$"""{ "AbsolutePath": {{Json(path)}} }"""));
    }

    [Fact]
    public async Task File_tools_refuse_absolute_paths_and_folders_outside_the_allowed_ones()
    {
        var (root, _, outside, call) = await ConfinedAsync();
        string sibling = Path.Combine(_base, "root2", "secret.txt");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => call("view_file", $$"""{ "AbsolutePath": {{Json(Path.Combine(outside, "secret.txt"))}} }"""));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => call("view_file", $$"""{ "AbsolutePath": {{Json(sibling)}} }"""));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => call("list_dir", $$"""{ "DirectoryPath": {{Json(outside)}} }"""));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => call("write_to_file",
            $$"""{ "TargetFile": {{Json(Path.Combine(outside, "new.txt"))}}, "CodeContent": "x" }"""));
        Assert.False(File.Exists(Path.Combine(outside, "new.txt")));
        Assert.Equal(root, AITaskAgent.FileTools.FileToolsConfiguration.RootDirectory);
    }

    [Fact]
    public async Task File_tools_refuse_a_junction_inside_the_root_that_points_outside()
    {
        var (root, _, outside, call) = await ConfinedAsync();
        string link = Path.Combine(root, "escape");
        if (!TryCreateDirectoryLink(link, outside))
        {
            return; // The platform does not let this user create directory links: nothing to test here.
        }

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => call("view_file", """{ "AbsolutePath": "escape/secret.txt" }"""));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => call("list_dir", """{ "DirectoryPath": "escape" }"""));
        string listing = await call("list_dir", """{ "DirectoryPath": "" }""");
        Assert.DoesNotContain("secret.txt", listing);
    }

    /// <summary>A junction on Windows (no privilege needed), a symbolic link elsewhere.</summary>
    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using Process process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                })!;
                process.WaitForExit(10_000);
                return Directory.Exists(link);
            }

            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
