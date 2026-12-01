using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// JavaScript hooks in the designer (architecture §18.8, decided 2026-10-23): <c>hooks: { slot: js:&lt;lib&gt;.&lt;fn&gt; }</c> is validated with
/// the same listing and words as the run (unknown library, malformed name, C#-only slot, function not exported, each on the line of
/// <c>hooks:</c>), and a run applies what the function writes. Real worker, no LLM.
/// </summary>
public sealed class JsHookDesignerTests
{
    private static async Task<RunInfo> RunAsync(TestWorkspace ws)
    {
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id });
        return await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task Validation_reports_every_bad_javascript_hook_on_the_line_of_hooks()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveScript("lib", "exports.a = function (args) {};");
        ws.Store.SaveWorkflow("""
            name: v
            steps:
              - id: a
                type: ScriptStep
                script: |
                  return 1;
                hooks:
                  postProcess: js:ghost.f
                  onFinalize: js:nodot
              - id: b
                type: LlmStep
                userPrompt: hi
                systemPrompt: be brief
                hooks:
                  onConversationCreated: js:lib.a
                  postProcess: js:lib.missing
            """);

        ValidationResult result = await ws.Validator.ValidatePackageAsync(ws.Main);

        Assert.Contains(result.Errors, e => e.Code == "js_hook_library_unknown" && e.Message.Contains("hooks.postProcess: 'js:ghost.f'", StringComparison.Ordinal) && e.Line == 7);
        Assert.Contains(result.Errors, e => e.Code == "js_hook_name" && e.Message.Contains("hooks.onFinalize", StringComparison.Ordinal) && e.Line == 7);
        Assert.Contains(result.Errors, e => e.Code == "js_hook_slot" && e.Message.Contains("C#-only", StringComparison.Ordinal) && e.Line == 14);
        Assert.Contains(result.Errors, e => e.Code == "js_hook_function" && e.Message.Contains("the library 'lib' has no function 'missing' (it exports: a).", StringComparison.Ordinal) && e.Line == 14);
        Assert.DoesNotContain(result.Errors, e => e.Message.Contains("is not a registered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Validation_and_run_report_a_function_the_library_does_not_export_with_the_same_words()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveScript("lib", "exports.a = function (args) {};");
        ws.Store.SaveWorkflow("""
            name: v
            steps:
              - id: a
                type: ScriptStep
                script: |
                  return 1;
                hooks:
                  postProcess: js:lib.missing
            """);

        ValidationResult validation = await ws.Validator.ValidatePackageAsync(ws.Main);
        RunInfo run = await RunAsync(ws);

        const string words = "the library 'lib' has no function 'missing' (it exports: a).";
        Assert.Contains(words, Assert.Single(validation.Errors).Message, StringComparison.Ordinal);
        Assert.Equal(RunStatuses.Failed, run.Status);
        Assert.Contains(words, run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_applies_what_a_javascript_postProcess_writes_to_the_result()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveScript("orders", """
            exports.stamp = function (args) {
              args.result.total = args.result.lines.reduce(function (s, l) { return s + l; }, 0);
              args.vars.stamped = true;
            };
            """);
        ws.Store.SaveWorkflow("""
            name: v
            steps:
              - id: a
                type: ScriptStep
                script: |
                  return { lines: [1, 2, 3] };
                hooks:
                  postProcess: js:orders.stamp
            """);

        ValidationResult validation = await ws.Validator.ValidatePackageAsync(ws.Main);
        RunInfo run = await RunAsync(ws);

        Assert.True(validation.Ok, string.Join("\n", validation.Errors.Select(e => e.Message)));
        Assert.True(RunStatuses.Completed == run.Status, run.Error);
        Assert.Equal(6, run.Result?["total"]?.GetValue<int>());
    }

    [Fact]
    public async Task The_picker_lists_the_javascript_functions_for_the_slots_too()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveScript("orders", "exports.stamp = function (args) {};");

        PackageHooksDto hooks = await new HookCatalog(ws.Options).ListForAsync(ws.Main);

        Assert.Contains(hooks.ScriptFunctions, f => f.Name == "js:orders.stamp");
    }
}
