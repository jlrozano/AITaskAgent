using System.Text.Json.Nodes;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>A step's <c>timeout</c> in a package written with a number (an older designer): <c>validate</c> and <c>run</c> take it as seconds and warn.</summary>
public sealed class StepTimeoutTests : IDisposable
{
    private const string Fast = "name: t\nsteps:\n  - id: s\n    type: ScriptStep\n    timeout: 3200\n    script: return 7;\n";
    private const string Slow = "name: t\nsteps:\n  - id: s\n    type: ScriptStep\n    timeout: 1\n    script: |\n      const end = Date.now() + 8000; while (Date.now() < end) { }\n      return 1;\n";

    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    [Fact]
    public async Task Validate_a_package_with_a_numeric_timeout_succeeds_with_a_warning()
    {
        var zip = _sandbox.Zip("legacy.zip", Fast);

        var result = await CliSandbox.InvokeAsync(["validate", zip]);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains("legacy.zip!workflow.yaml: warning: timeout numérico interpretado como segundos; se reescribirá como duración [step 's']", result.Err);
        Assert.Contains("valid", result.Out);
    }

    [Fact]
    public async Task Validate_a_duration_has_no_warning_and_a_value_that_is_not_one_fails_with_its_line()
    {
        var ok = await CliSandbox.InvokeAsync(["validate", _sandbox.Zip("duration.zip", Fast.Replace("timeout: 3200", "timeout: 00:53:20", StringComparison.Ordinal))]);
        Assert.Equal(ExitCodes.Success, ok.ExitCode);
        Assert.DoesNotContain("timeout", ok.Err);

        var bad = await CliSandbox.InvokeAsync(["validate", _sandbox.Zip("bad.zip", Fast.Replace("timeout: 3200", "timeout: soon", StringComparison.Ordinal))]);
        Assert.Equal(ExitCodes.ValidationFailed, bad.ExitCode);
        Assert.Contains("bad.zip!workflow.yaml:5", bad.Err);
        Assert.Contains("timeout", bad.Err);
        Assert.DoesNotContain("could not be created", bad.Err);
    }

    [Fact]
    public async Task Run_a_package_with_a_numeric_timeout_completes_and_says_it_was_taken_as_seconds()
    {
        var zip = _sandbox.Zip("legacy-run.zip", Fast);

        var result = await CliSandbox.InvokeAsync(["run", zip, "--input-json", "{}", "--data", _sandbox.Data]);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var final = JsonNode.Parse(result.Out)!;
        Assert.Equal("completed", final["status"]!.GetValue<string>());
        Assert.Equal(7, final["result"]!.GetValue<int>());
        Assert.Contains("timeout numérico interpretado como segundos", result.Err);
    }

    [Fact]
    public async Task Run_a_slow_step_with_a_numeric_timeout_of_one_second_is_cut_by_it()
    {
        var zip = _sandbox.Zip("legacy-slow.zip", Slow);

        var result = await CliSandbox.InvokeAsync(["run", zip, "--input-json", "{}", "--data", _sandbox.Data]);

        Assert.Equal(ExitCodes.RunFailed, result.ExitCode);
        var final = JsonNode.Parse(result.Out)!;
        Assert.Equal("Timeout", final["errorType"]!.GetValue<string>());
        Assert.Equal("Step s exceeded its limit of 1 s", final["error"]!.GetValue<string>());
    }
}
