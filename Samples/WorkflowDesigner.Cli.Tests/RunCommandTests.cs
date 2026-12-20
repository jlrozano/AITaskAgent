using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>Real runs of ScriptStep packages (JavaScript in the worker process). No LLM.</summary>
public sealed class RunCommandTests : IDisposable
{
    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private Task<CliResult> Run(params string[] args) => CliSandbox.InvokeAsync([.. args, "--data", _sandbox.Data]);

    [Fact]
    public async Task Run_a_package_prints_the_result_on_stdout_and_text_events_on_stderr()
    {
        var zip = _sandbox.Zip("double.zip", Yaml.Double);

        var result = await Run("run", zip, "--input-json", """{ "n": 21 }""");

        Assert.True(result.ExitCode == ExitCodes.Success, result.Err + result.Out);
        var final = JsonNode.Parse(result.Out)!;
        Assert.Equal("completed", final["status"]!.GetValue<string>());
        Assert.Equal("n=42", final["result"]!["label"]!.GetValue<string>());
        Assert.NotNull(final["runId"]);
        Assert.Equal("double", final["workflow"]!.GetValue<string>());
        Assert.True(PackageFormat.IsValidId(final["packageId"]!.GetValue<string>()));

        Assert.Contains("run.started", result.Err);
        Assert.Contains("step.started", result.Err);
        Assert.Contains("twice", result.Err);
        Assert.Contains("doubling 21", result.Err);
        Assert.Contains("run.completed", result.Err);
    }

    [Fact]
    public async Task Run_reads_the_input_from_a_file()
    {
        var zip = _sandbox.Zip("double.zip", Yaml.Double);
        var input = _sandbox.Write("input.json", """{ "n": 5 }""");

        var result = await Run("run", zip, "--input", input, "--events", "none");

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Equal("n=10", JsonNode.Parse(result.Out)!["result"]!["label"]!.GetValue<string>());
        Assert.Equal(string.Empty, result.Err);
    }

    [Fact]
    public async Task Jsonl_events_go_to_stdout_with_the_result_as_the_last_line_and_stderr_stays_empty()
    {
        var zip = _sandbox.Zip("double.zip", Yaml.Double);

        var result = await Run("run", zip, "--input-json", """{ "n": 1 }""", "--events", "jsonl");

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Equal(string.Empty, result.Err);
        var lines = result.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => JsonNode.Parse(l)!).ToList();

        Assert.Equal("run.started", lines[0]["type"]!.GetValue<string>());
        Assert.Equal("run.completed", lines[^2]["type"]!.GetValue<string>());
        var last = lines[^1];
        Assert.Equal("result", last["type"]!.GetValue<string>());
        Assert.Equal("completed", last["status"]!.GetValue<string>());
        Assert.Equal("n=2", last["result"]!["label"]!.GetValue<string>());

        var seqs = lines.Take(lines.Count - 1).Select(l => l["seq"]!.GetValue<long>()).ToList();
        Assert.Equal(Enumerable.Range(1, seqs.Count).Select(i => (long)i), seqs);
    }

    [Fact]
    public async Task Run_a_workspace_package_by_name_and_by_id()
    {
        _sandbox.Zip("ws/workflows/double.zip", Yaml.Double, id: new string('a', 32));

        var byName = await Run("run", "double", "--workspace", _sandbox.PathOf("ws"), "--input-json", """{ "n": 4 }""", "--events", "none");
        var byId = await Run("run", new string('a', 32), "--workspace", _sandbox.PathOf("ws"), "--input-json", """{ "n": 1 }""", "--events", "none");

        Assert.True(byName.ExitCode == ExitCodes.Success, byName.Err);
        var final = JsonNode.Parse(byName.Out)!;
        Assert.Equal("double", final["workflow"]!.GetValue<string>());
        Assert.Equal(new string('a', 32), final["packageId"]!.GetValue<string>());
        Assert.Equal("n=8", final["result"]!["label"]!.GetValue<string>());
        Assert.Equal(ExitCodes.Success, byId.ExitCode);
    }

    [Fact]
    public async Task Run_source_dir_runs_an_unpacked_folder_as_it_is_and_leaves_it_alone()
    {
        var zip = _sandbox.Zip("double.zip", Yaml.Double);
        var folder = _sandbox.PathOf("dump");
        Assert.Equal(0, (await CliSandbox.InvokeAsync(["package", "unpack", zip, "-o", folder])).ExitCode);
        // The Core creates empty schemas/ and prompts/ when it opens a folder; the CLI hands it a copy, so folders count too.
        string[] Tree() => [.. Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(folder, p)).Order()];
        foreach (var empty in new[] { "schemas", "prompts" })
        {
            if (Directory.Exists(Path.Combine(folder, empty)))
            {
                Directory.Delete(Path.Combine(folder, empty), recursive: true);
            }
        }

        var before = Tree();
        Assert.DoesNotContain("schemas", before);
        Assert.DoesNotContain("prompts", before);

        var result = await Run("run", "--source-dir", folder, "--input-json", """{ "n": 3 }""", "--events", "none");

        Assert.True(result.ExitCode == ExitCodes.Success, result.Err);
        Assert.Equal("n=6", JsonNode.Parse(result.Out)!["result"]!["label"]!.GetValue<string>());
        Assert.Equal(before, Tree());
    }

    [Fact]
    public async Task A_failing_script_exits_3_with_the_error_in_the_result()
    {
        var zip = _sandbox.Zip("boom.zip", Yaml.Throws);

        var result = await Run("run", zip, "--events", "none");

        Assert.Equal(ExitCodes.RunFailed, result.ExitCode);
        var final = JsonNode.Parse(result.Out)!;
        Assert.Equal("failed", final["status"]!.GetValue<string>());
        Assert.Contains("kaboom", final["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_workflow_that_does_not_validate_exits_1_without_running_anything()
    {
        var zip = _sandbox.Zip("broken.zip", Yaml.UnknownType);

        var result = await Run("run", zip);

        Assert.Equal(ExitCodes.ValidationFailed, result.ExitCode);
        Assert.Matches(@"broken\.zip!workflow\.yaml:\d+(:\d+)?: error:", result.Err);
        Assert.DoesNotContain("run.started", result.Err);
        Assert.Equal(string.Empty, result.Out);
    }

    [Fact]
    public async Task Cancelling_with_the_token_exits_4_and_reports_cancelled()
    {
        var zip = _sandbox.Zip("endless.zip", Yaml.Endless);
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(4));

        var result = await CliSandbox.InvokeAsync(["run", zip, "--events", "none", "--data", _sandbox.Data], cts.Token);

        Assert.Equal(ExitCodes.Cancelled, result.ExitCode);
        Assert.Equal("cancelled", JsonNode.Parse(result.Out)!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_timeout_cancels_the_run_and_exits_5()
    {
        var zip = _sandbox.Zip("endless.zip", Yaml.Endless);

        var result = await Run("run", zip, "--events", "none", "--timeout", "3");

        Assert.Equal(ExitCodes.TimedOut, result.ExitCode);
        Assert.Equal("cancelled", JsonNode.Parse(result.Out)!["status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("--events", "xml")]
    [InlineData("--timeout", "0")]
    [InlineData("--timeout", "-3")]
    [InlineData("--timeout", "abc")]
    [InlineData("--input-json", "{ not json")]
    [InlineData("--input", "no-such-file.json")]
    [InlineData("--env", "no-such-env.json")]
    [InlineData("--config", "no-such-config.json")]
    [InlineData("--schemas", "no-such-dir")]
    [InlineData("--workspace", "no-such-dir")]
    [InlineData("--key-file", "no-such-key-file")]
    public async Task Bad_option_values_exit_2_before_anything_runs(string option, string value)
    {
        var zip = _sandbox.Zip("double.zip", Yaml.Double);

        var result = await Run("run", zip, option, value);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.DoesNotContain("run.started", result.Err);
        Assert.Equal(string.Empty, result.Out);
    }

    [Fact]
    public async Task Usage_errors_exit_2()
    {
        var zip = _sandbox.Zip("double.zip", Yaml.Double);
        var input = _sandbox.Write("i.json", "{}");

        Assert.Equal(ExitCodes.Usage, (await Run("run")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Run("run", zip, "--input", input, "--input-json", "{}")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Run("run", zip, "--timeout")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Run("run", _sandbox.PathOf("missing.zip"))).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Run("run", "ghost", "--workspace", _sandbox.Root)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Run("run", "../escape", "--workspace", _sandbox.Root)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Run("run", zip, "--source-dir", _sandbox.Root)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Run("run", "--source-dir", _sandbox.PathOf("no-dir"))).ExitCode);
        // --config, --schemas and --prompts go only with a loose YAML.
        var config = _sandbox.Write("config.json", CliSandbox.EmptyConfig);
        Assert.Equal(ExitCodes.Usage, (await Run("run", zip, "--config", config)).ExitCode);
    }

    [Fact]
    public async Task A_name_that_is_not_in_the_workspace_points_to_migrate_when_it_has_loose_yaml()
    {
        _sandbox.Write("ws/workflows/old.yaml", Yaml.Double);

        var result = await Run("run", "old", "--workspace", _sandbox.PathOf("ws"));

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Contains("migrate", result.Err);
    }

    // ── A loose YAML with --config (the old --env) ───────────────────────────

    [Fact]
    public async Task A_loose_yaml_runs_with_the_default_empty_configuration()
    {
        var yaml = _sandbox.Write("double.yaml", Yaml.Double);

        var result = await Run("run", yaml, "--input-json", """{ "n": 21 }""", "--events", "none");

        Assert.True(result.ExitCode == ExitCodes.Success, result.Err);
        Assert.Equal("n=42", JsonNode.Parse(result.Out)!["result"]!["label"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_loose_yaml_that_does_not_validate_reports_the_lines_of_its_own_file()
    {
        var yaml = _sandbox.Write("broken.yaml", Yaml.UnknownType);

        var result = await Run("run", yaml);

        Assert.Equal(ExitCodes.ValidationFailed, result.ExitCode);
        Assert.Matches(@"broken\.yaml:\d+(:\d+)?: error:", result.Err);
        Assert.Equal(string.Empty, result.Out);
    }

    [Fact]
    public async Task The_config_file_is_used_as_a_copy_and_a_literal_key_is_never_printed()
    {
        const string secret = "sk-cli-secret-9876543210";
        var config = _sandbox.Write("config.json", CliSandbox.ProviderConfig(secret, "http://localhost:1"));
        var yaml = _sandbox.Write("double.yaml", Yaml.Double);

        var ok = await Run("run", yaml, "--config", config, "--input-json", """{ "n": 1 }""");
        var bad = await Run("run", _sandbox.Write("broken.yaml", Yaml.UnknownType), "--config", config);

        Assert.Equal(ExitCodes.Success, ok.ExitCode);
        Assert.Equal(ExitCodes.ValidationFailed, bad.ExitCode);
        Assert.DoesNotContain(secret, ok.Out + ok.Err + bad.Out + bad.Err);
        Assert.Contains(secret, await File.ReadAllTextAsync(config));
        // (InvokeAsync already fails the test if a temporary folder is left behind.)
    }

    [Fact]
    public async Task A_loose_yaml_takes_its_schemas_and_prompts_from_the_given_folders()
    {
        _sandbox.Write("schemas/Approval.json", Yaml.ApprovalSchema);
        var yaml = _sandbox.Write("ask.yaml", Yaml.Ask);
        var missing = await Run("run", yaml, "--input-json", """{ "order": 1 }""", "--events", "none");
        Assert.Equal(ExitCodes.ValidationFailed, missing.ExitCode);

        var with = await Run("run", yaml, "--schemas", _sandbox.PathOf("schemas"), "--input-json", """{ "order": 1 }""", "--events", "none");
        Assert.Equal(ExitCodes.Suspended, with.ExitCode);
    }

    [Fact]
    public async Task The_old_env_option_says_what_replaces_it()
    {
        var yaml = _sandbox.Write("double.yaml", Yaml.Double);
        var env = _sandbox.Write("env.json", CliSandbox.EmptyConfig);

        var result = await Run("run", yaml, "--env", env);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Contains("--config", result.Err);
    }

    [Fact]
    public async Task The_mcp_stdio_servers_of_a_package_are_announced_on_stderr_before_it_runs()
    {
        var config = """{ "Providers": {}, "Profiles": {}, "Mcp": [ { "Name": "files", "TransportType": "Stdio", "Command": "node", "Arguments": [ "server.js" ] } ] }""";
        var zip = _sandbox.Zip("double.zip", Yaml.Double, config);

        var result = await Run("run", zip, "--input-json", """{ "n": 1 }""", "--events", "none");

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains("warning: this package starts the MCP server 'files' as a local process: node", result.Err);
    }
}
