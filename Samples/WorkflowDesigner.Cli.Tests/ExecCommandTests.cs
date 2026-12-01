using System.Text.Json.Nodes;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>
/// <c>ExecStep</c> in the CLI: <c>package info</c> lists the commands, <c>validate</c> and <c>run</c> announce each one on stderr
/// (no secrets, no question: whoever launches decides) and a run really executes them. The only program run is the
/// harmless <c>ExecHelper</c> (Tests.ExecHelper).
/// </summary>
public sealed class ExecCommandTests : IDisposable
{
    private const string EnvSecret = "cli-exec-env-secret";
    private const string StdinSecret = "cli-exec-stdin-secret";

    private static readonly string Helper = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ExecHelper.exe" : "ExecHelper");

    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private static string ExecYaml() => """
        name: execs
        steps:
          - id: outer
            type: GroupStep
            steps:
              - id: go
                type: ExecStep
                executable: <HELPER>
                args: [args, "{{ input.who }}", fixed]
                workingDirectory: "{{ context.dir }}"
                env:
                  API_TOKEN: <ENVSECRET>
                inheritEnvironment: all
                stdin: <STDINSECRET>
        """
        .Replace("<HELPER>", "'" + Helper.Replace("'", "''") + "'")
        .Replace("<ENVSECRET>", "'" + EnvSecret + "'")
        .Replace("<STDINSECRET>", "'" + StdinSecret + "'");

    private static string RunnableYaml() => """
        name: runs
        steps:
          - id: go
            type: ExecStep
            executable: <HELPER>
            args: [args, "{{ input.who }}"]
        """.Replace("<HELPER>", "'" + Helper.Replace("'", "''") + "'");

    private Task<CliResult> Cli(params string[] args) => CliSandbox.InvokeAsync([.. args, "--data", _sandbox.Data]);

    [Fact]
    public async Task Package_info_lists_each_command_with_dynamic_arguments_and_env_names_but_no_values()
    {
        var zip = _sandbox.Zip("execs.zip", ExecYaml());

        var text = await CliSandbox.InvokeAsync(["package", "info", zip]);

        Assert.True(text.ExitCode == 0, text.Err);
        Assert.Contains($"exec:        step 'go' runs {Helper} (3 argument(s), dynamic: yes (1), workingDirectory dynamic, env: API_TOKEN, inherits the whole environment)", text.Out);
        Assert.Contains("warning: this package runs the external command", text.Out);
        Assert.DoesNotContain(EnvSecret, text.Out + text.Err);
        Assert.DoesNotContain(StdinSecret, text.Out + text.Err);

        var json = await CliSandbox.InvokeAsync(["package", "info", zip, "--json"]);
        var exec = JsonNode.Parse(json.Out)!["exec"]!.AsArray();
        var command = Assert.Single(exec)!;
        Assert.Equal("go", command["stepId"]!.GetValue<string>());
        Assert.Equal(Helper, command["executable"]!.GetValue<string>());
        Assert.True(command["dynamicArgs"]!.GetValue<bool>());
        Assert.Equal([false, true, false], command["args"]!.AsArray().Select(a => a!["dynamic"]!.GetValue<bool>()));
        Assert.True(command["workingDirectoryDynamic"]!.GetValue<bool>());
        Assert.Equal("API_TOKEN", Assert.Single(command["envNames"]!.AsArray())!.GetValue<string>());
        Assert.True(command["inheritsAllEnvironment"]!.GetValue<bool>());
        Assert.DoesNotContain(EnvSecret, json.Out);

        var plain = await CliSandbox.InvokeAsync(["package", "info", _sandbox.Zip("plain.zip", Yaml.Double)]);
        Assert.Contains("exec:        (none)", plain.Out);
        Assert.Empty(JsonNode.Parse((await CliSandbox.InvokeAsync(["package", "info", _sandbox.PathOf("plain.zip"), "--json"])).Out)!["exec"]!.AsArray());
    }

    [Fact]
    public async Task Validate_announces_the_command_on_stderr_without_running_it()
    {
        var result = await CliSandbox.InvokeAsync(["validate", _sandbox.Zip("execs.zip", ExecYaml())]);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains($"warning: this package runs the external command '{Helper}' (step 'go': 3 argument(s), 1 dynamic; sets API_TOKEN; inherits the whole environment)", result.Err);
        Assert.DoesNotContain(EnvSecret, result.Out + result.Err);
        Assert.DoesNotContain(StdinSecret, result.Out + result.Err);
    }

    [Fact]
    public async Task Run_announces_the_command_and_executes_it_without_asking()
    {
        var zip = _sandbox.Zip("runs.zip", RunnableYaml());

        var result = await Cli("run", zip, "--input-json", """{ "who": "ana" }""", "--events", "none");

        Assert.True(result.ExitCode == ExitCodes.Success, result.Err + result.Out);
        Assert.Contains($"warning: this package runs the external command '{Helper}' (step 'go': 2 argument(s), 1 dynamic)", result.Err);
        var final = JsonNode.Parse(result.Out)!;
        Assert.Equal("completed", final["status"]!.GetValue<string>());
        Assert.Equal("<ana>\n", final["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_failing_command_fails_the_run_with_the_exit_code_and_stderr_in_the_message()
    {
        var yaml = """
            name: fails
            steps:
              - id: go
                type: ExecStep
                executable: <HELPER>
                args: [err, "cli-stderr-text", "7"]
            """.Replace("<HELPER>", "'" + Helper.Replace("'", "''") + "'");

        var result = await Cli("run", _sandbox.Zip("fails.zip", yaml), "--events", "none");

        Assert.Equal(ExitCodes.RunFailed, result.ExitCode);
        var final = JsonNode.Parse(result.Out)!;
        Assert.Equal("failed", final["status"]!.GetValue<string>());
        Assert.Equal("Exception:ExecStepException", final["errorType"]!.GetValue<string>());
        Assert.Contains("7", final["error"]!.GetValue<string>());
        Assert.Contains("cli-stderr-text", final["error"]!.GetValue<string>());
    }
}
