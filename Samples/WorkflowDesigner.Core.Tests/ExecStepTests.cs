using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// <c>ExecStep</c> in the designer: category <c>system</c> and the schema the inspector reads, the scan of a workflow for its
/// commands (the base of the trust dialog), and the designer's <c>IExecStepPolicy</c> (deny without trust, confine the working
/// directory). The only program run is the harmless <c>ExecHelper</c> (Tests.ExecHelper). No LLM, no MCP.
/// </summary>
public sealed class ExecStepTests
{
    private static readonly StepCatalog Catalog = StepCatalog.Create(new WorkflowDesignerOptions { Workspace = Path.GetTempPath() });

    private static readonly string Helper = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ExecHelper.exe" : "ExecHelper");

    private static string Yaml(string text) => text.Replace("<HELPER>", Helper.Replace("'", "''"));

    private static JsonObject Properties(string tag)
        => (JsonObject)Assert.Single(Catalog.Catalog.Steps, s => s.Tag == tag).Parameters["properties"]!;

    private static string Trimmed(RunInfo info) => info.Result!.GetValue<string>().Trim();

    [Fact]
    public void ExecStep_is_in_the_system_category_and_the_rest_of_the_core_stays_in_flow()
    {
        Assert.Equal(StepCategories.System, Assert.Single(Catalog.Catalog.Steps, s => s.Tag == "ExecStep").Category);
        Assert.Equal("system", StepCategories.System);
        Assert.Equal("flow", Assert.Single(Catalog.Catalog.Steps, s => s.Tag == "GroupStep").Category);
        Assert.DoesNotContain(Catalog.Catalog.Steps.Where(s => s.Tag != "ExecStep"), s => s.Category == StepCategories.System);
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(Catalog.Catalog.Steps, s => s.Tag == "ExecStep").Description));
    }

    [Fact]
    public void The_schema_describes_lists_a_map_an_enum_and_the_literal_executable()
    {
        JsonObject properties = Properties("ExecStep");

        Assert.Equal("array", properties["args"]!["type"]!.GetValue<string>());
        Assert.Equal("string", properties["args"]!["items"]!["type"]!.GetValue<string>());
        Assert.Equal("array", properties["okExitCodes"]!["type"]!.GetValue<string>());
        Assert.Equal("integer", properties["okExitCodes"]!["items"]!["type"]!.GetValue<string>());
        Assert.Equal("object", properties["env"]!["type"]!.GetValue<string>());
        Assert.Equal("string", properties["env"]!["additionalProperties"]!["type"]!.GetValue<string>());
        Assert.Equal(["minimal", "all"], properties["inheritEnvironment"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(properties["executable"]!["x-literal"]!.GetValue<bool>());
        Assert.False(properties["args"]!.AsObject().ContainsKey("x-literal"));
    }

    [Fact]
    public void A_workflow_is_scanned_for_its_commands_nested_steps_included()
    {
        YamlReader reader = new(Catalog);
        WorkflowDocument document = reader.Read("""
            name: scan
            steps:
              - id: outer
                type: GroupStep
                steps:
                  - id: run
                    type: ExecStep
                    executable: tool.exe
                    args: ["--fixed", "{{ input.name }}", "plain"]
                    workingDirectory: "{{ context.dir }}"
                    env:
                      ZED: "1"
                      API_TOKEN: "super-secret-value"
                    inheritEnvironment: all
                    stdin: "also-secret"
              - id: other
                type: ExecStep
                executable: b.cmd
            """).Document;

        IReadOnlyList<ExecCommand> commands = ExecCommands.Find(document, Catalog);

        Assert.Equal(["run", "other"], commands.Select(c => c.StepId));
        ExecCommand run = commands[0];
        Assert.Equal("tool.exe", run.Executable);
        Assert.Equal([("--fixed", false), ("{{ input.name }}", true), ("plain", false)], run.Args.Select(a => (a.Text, a.Dynamic)));
        Assert.Equal(1, run.DynamicArgumentCount);
        Assert.True(run.WorkingDirectoryDynamic);
        Assert.Equal(["API_TOKEN", "ZED"], run.EnvNames);
        Assert.True(run.InheritsAllEnvironment);
        string json = JsonSerializer.Serialize(commands);
        Assert.DoesNotContain("super-secret-value", json);
        Assert.DoesNotContain("also-secret", json);
        Assert.False(commands[1].InheritsAllEnvironment);
        Assert.Empty(commands[1].Args);
        Assert.Null(commands[1].WorkingDirectory);
        Assert.Empty(ExecCommands.Find(reader.Read("name: n\nsteps:\n  - id: s\n    type: ScriptStep\n    script: return 1;\n").Document, Catalog));
    }

    private static async Task<RunInfo> RunAsync(TestWorkspace ws, bool trusted)
    {
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, ExecTrusted = trusted });
        return await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
    }

    private static void SaveHelperWorkflow(TestWorkspace ws, string args, string? workingDirectory = null)
    {
        string wd = workingDirectory == null ? "" : $"\n    workingDirectory: '{workingDirectory.Replace("'", "''")}'";
        ws.Store.SaveWorkflow(Yaml($"name: w\nsteps:\n  - id: go\n    type: ExecStep\n    executable: '<HELPER>'\n    args: {args}{wd}\n"));
    }

    [Fact]
    public async Task A_run_that_is_not_marked_trusted_denies_the_command_and_does_not_run_it()
    {
        await using TestWorkspace ws = new();
        SaveHelperWorkflow(ws, "[\"args\", \"x\"]");

        RunInfo info = await RunAsync(ws, trusted: false);

        Assert.Equal(RunStatuses.Failed, info.Status);
        Assert.Equal("Exception:ExecStepException", info.ErrorType);
        Assert.Contains("not trusted", info.Error);
    }

    [Fact]
    public async Task A_trusted_run_returns_the_text_of_stdout()
    {
        await using TestWorkspace ws = new();
        SaveHelperWorkflow(ws, "[\"args\", \"one two\", \"three\"]");

        RunInfo info = await RunAsync(ws, trusted: true);

        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal("<one two>\n<three>\n", info.Result!.GetValue<string>());
    }

    [Fact]
    public async Task A_non_zero_exit_reaches_the_run_error_with_code_and_stderr()
    {
        await using TestWorkspace ws = new();
        SaveHelperWorkflow(ws, "[\"err\", \"boom-on-stderr\", \"3\"]");

        RunInfo info = await RunAsync(ws, trusted: true);

        Assert.Equal(RunStatuses.Failed, info.Status);
        Assert.Equal("Exception:ExecStepException", info.ErrorType);
        Assert.Contains("3", info.Error);
        Assert.Contains("boom-on-stderr", info.Error);
    }

    [Fact]
    public async Task Without_a_declared_folder_the_command_runs_in_the_process_directory_and_cannot_leave_it()
    {
        await using TestWorkspace ws = new();
        string outside = Directory.CreateTempSubdirectory("wfd-exec-outside-").FullName;
        try
        {
            SaveHelperWorkflow(ws, "[cwd]");
            RunInfo inside = await RunAsync(ws, trusted: true);
            Assert.Equal(RunStatuses.Completed, inside.Status);
            Assert.Equal(Path.TrimEndingDirectorySeparator(Directory.GetCurrentDirectory()), Trimmed(inside), ignoreCase: OperatingSystem.IsWindows());

            SaveHelperWorkflow(ws, "[cwd]", outside);
            RunInfo denied = await RunAsync(ws, trusted: true);
            Assert.Equal(RunStatuses.Failed, denied.Status);
            Assert.Contains("outside the folders the package allows", denied.Error);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task The_folders_of_FileTools_are_where_the_command_may_run()
    {
        await using TestWorkspace ws = new();
        string root = Directory.CreateTempSubdirectory("wfd-exec-root-").FullName;
        string extra = Directory.CreateTempSubdirectory("wfd-exec-extra-").FullName;
        string sibling = root + "-sibling";
        Directory.CreateDirectory(sibling);
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        try
        {
            ws.Environment.Save(new JsonObject
            {
                ["FileTools"] = new JsonObject { ["Enabled"] = true, ["RootDirectory"] = root, ["AdditionalAllowedDirectories"] = new JsonArray(extra) }
            });

            async Task<RunInfo> RunIn(string? directory)
            {
                SaveHelperWorkflow(ws, "[cwd]", directory);
                return await RunAsync(ws, trusted: true);
            }

            bool ignoreCase = OperatingSystem.IsWindows();
            // No directory: the root. A folder of the list and a relative one inside the root: allowed.
            Assert.Equal(root, Trimmed(await RunIn(null)), ignoreCase);
            Assert.Equal(extra, Trimmed(await RunIn(extra)), ignoreCase);
            Assert.Equal(Path.Combine(root, "sub"), Trimmed(await RunIn("sub")), ignoreCase);

            // A sibling that only shares the prefix, and a path that climbs out with "..": denied.
            Assert.Equal(RunStatuses.Failed, (await RunIn(sibling)).Status);
            Assert.Equal(RunStatuses.Failed, (await RunIn(Path.Combine(root, "..", Path.GetFileName(sibling)))).Status);
        }
        finally
        {
            foreach (string folder in new[] { root, extra, sibling })
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}
