using System.Text.Json.Nodes;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>The <c>Timeouts</c> section of a package's config.json applies to the CLI, and a failure says its type (no LLM).</summary>
public sealed class RunTimeoutTests : IDisposable
{
    private const string SlowYaml = "name: slow\nsteps:\n  - id: slow\n    type: ScriptStep\n    timeoutMs: 60000\n    script: |\n      const end = Date.now() + 8000; while (Date.now() < end) { }\n      return 1;\n";
    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    [Fact]
    public async Task A_step_cut_by_its_type_limit_fails_with_the_timeout_in_the_result_and_in_the_text_events()
    {
        var zip = _sandbox.Zip("slow.zip", SlowYaml, """{ "Providers": {}, "Profiles": {}, "Timeouts": { "Steps": { "ScriptStep": 1 } } }""");

        var result = await CliSandbox.InvokeAsync(["run", zip, "--input-json", "{}", "--data", _sandbox.Data]);

        Assert.Equal(ExitCodes.RunFailed, result.ExitCode);
        var final = JsonNode.Parse(result.Out)!;
        Assert.Equal("failed", final["status"]!.GetValue<string>());
        Assert.Equal("Timeout", final["errorType"]!.GetValue<string>());
        Assert.Equal("Step slow exceeded its limit of 1 s", final["error"]!.GetValue<string>());
        Assert.Contains("exceeded its limit of 1 s (Timeout)", result.Err);
    }

    [Fact]
    public async Task An_invalid_limit_in_the_package_is_refused_before_running()
    {
        var zip = _sandbox.Zip("bad.zip", SlowYaml, """{ "Providers": {}, "Profiles": {}, "Timeouts": { "DefaultStepTimeout": 0 } }""");
        var result = await CliSandbox.InvokeAsync(["validate", zip]);
        Assert.NotEqual(ExitCodes.Success, result.ExitCode);
        Assert.Contains("Timeouts.DefaultStepTimeout", result.Out + result.Err);
    }
}
