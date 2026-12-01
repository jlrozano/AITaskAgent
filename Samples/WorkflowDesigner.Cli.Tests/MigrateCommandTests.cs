using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Cli.Tests;

/// <summary><c>migrate --workspace &lt;dir&gt; [--dry-run]</c> over a workspace of loose workflows (the old layout).</summary>
public sealed class MigrateCommandTests : IDisposable
{
    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private const string AskWorkflow = """
        name: ask
        steps:
          - id: ask
            type: SuspendStep
            message: "Approve?"
            outputSchema: Approval
        """;

    private string LegacyWorkspace()
    {
        _sandbox.Write("ws/workflows/double.yaml", Yaml.Double);
        _sandbox.Write("ws/workflows/ask.yaml", AskWorkflow);
        _sandbox.Write("ws/environment.json", CliSandbox.EmptyConfig);
        _sandbox.Write("ws/schemas/Approval.json", Yaml.ApprovalSchema);
        _sandbox.Write("ws/prompts/unused.md", "hello");
        return _sandbox.PathOf("ws");
    }

    [Fact]
    public async Task A_dry_run_reports_what_it_would_do_and_changes_nothing()
    {
        var ws = LegacyWorkspace();

        var result = await CliSandbox.InvokeAsync(["migrate", "--workspace", ws, "--dry-run"]);

        Assert.True(result.ExitCode == 0, result.Err);
        Assert.Contains("would create", result.Out);
        Assert.Contains("double.zip", result.Out);
        Assert.Contains("dry run: nothing was written", result.Out);
        Assert.True(File.Exists(Path.Combine(ws, "workflows", "double.yaml")));
        Assert.True(File.Exists(Path.Combine(ws, "environment.json")));
        Assert.Empty(Directory.GetFiles(Path.Combine(ws, "workflows"), "*.zip"));
        Assert.False(Directory.Exists(Path.Combine(ws, "legacy")));
        Assert.False(Directory.Exists(Path.Combine(ws, "library")));
    }

    [Fact]
    public async Task A_dry_run_over_a_folder_with_only_an_environment_json_creates_no_folder()
    {
        _sandbox.Write("only-env/environment.json", CliSandbox.EmptyConfig);
        var ws = _sandbox.PathOf("only-env");

        var result = await CliSandbox.InvokeAsync(["migrate", "--workspace", ws, "--dry-run"]);

        Assert.True(result.ExitCode == 0, result.Err);
        Assert.Equal(Path.Combine(ws, "environment.json"), Assert.Single(Directory.GetFileSystemEntries(ws)));
    }

    [Fact]
    public async Task Migrating_creates_valid_packages_and_the_default_configuration_and_keeps_the_originals()
    {
        var ws = LegacyWorkspace();

        var result = await CliSandbox.InvokeAsync(["migrate", "--workspace", ws]);

        Assert.True(result.ExitCode == 0, result.Err);
        Assert.Contains("created", result.Out);
        var double_ = Path.Combine(ws, "workflows", "double.zip");
        var ask = Path.Combine(ws, "workflows", "ask.zip");
        Assert.True(File.Exists(double_) && File.Exists(ask));
        Assert.True(File.Exists(Path.Combine(ws, "library", "configs", "default.zip")));
        Assert.False(File.Exists(Path.Combine(ws, "workflows", "double.yaml")));
        var legacy = Directory.GetDirectories(Path.Combine(ws, "legacy")).Single();
        Assert.True(File.Exists(Path.Combine(legacy, "workflows", "double.yaml")));
        Assert.True(File.Exists(Path.Combine(legacy, "environment.json")));

        Assert.Equal(new[] { "Approval" }, PackageArchive.Read(ask).SchemaNames);
        Assert.Equal(0, (await CliSandbox.InvokeAsync(["validate", double_])).ExitCode);
        Assert.Equal(0, (await CliSandbox.InvokeAsync(["validate", ask])).ExitCode);

        // The migrated package runs with the workspace's data folder.
        var run = await CliSandbox.InvokeAsync(["run", "double", "--workspace", ws, "--input-json", """{ "n": 4 }""", "--events", "none"]);
        Assert.True(run.ExitCode == 0, run.Err);
        Assert.Equal("n=8", JsonNode.Parse(run.Out)!["result"]!["label"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_second_migration_has_nothing_to_do()
    {
        var ws = LegacyWorkspace();
        await CliSandbox.InvokeAsync(["migrate", "--workspace", ws]);
        var snapshot = Snapshot(ws);

        var again = await CliSandbox.InvokeAsync(["migrate", "--workspace", ws]);

        Assert.Equal(0, again.ExitCode);
        Assert.Contains("nothing to migrate", again.Out);
        Assert.Equal(snapshot, Snapshot(ws));
    }

    [Fact]
    public async Task Json_output_is_the_report_of_the_core()
    {
        var ws = LegacyWorkspace();

        var result = await CliSandbox.InvokeAsync(["migrate", "--workspace", ws, "--dry-run", "--json"]);

        Assert.Equal(0, result.ExitCode);
        var report = JsonNode.Parse(result.Out)!;
        Assert.True(report["dryRun"]!.GetValue<bool>());
        Assert.True(report["needed"]!.GetValue<bool>());
        Assert.Equal(2, report["packages"]!.AsArray().Count);
    }

    [Fact]
    public async Task A_workflow_that_cannot_be_converted_exits_1_and_the_others_are_still_converted()
    {
        var ws = LegacyWorkspace();
        _sandbox.Write("ws/workflows/broken.yaml", "name: x\nsteps:\n  - id: a\n    type: [ScriptStep\n");

        var result = await CliSandbox.InvokeAsync(["migrate", "--workspace", ws]);

        Assert.Equal(ExitCodes.ValidationFailed, result.ExitCode);
        Assert.Contains("broken", result.Err);
        Assert.True(File.Exists(Path.Combine(ws, "workflows", "double.zip")));
        Assert.True(File.Exists(Path.Combine(ws, "workflows", "broken.yaml")));
    }

    [Fact]
    public async Task Usage_errors_exit_2()
    {
        LegacyWorkspace();

        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["migrate"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["migrate", "--workspace", _sandbox.PathOf("nope")])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["migrate", "extra", "--workspace", _sandbox.PathOf("ws")])).ExitCode);
        Assert.False(Directory.Exists(_sandbox.PathOf("nope")));
    }

    private static string[] Snapshot(string root)
        => [.. Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p) + (File.Exists(p) ? ":" + new FileInfo(p).Length : string.Empty))
            .Order()];
}
