using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Script.Isolation;
using AITaskAgent.Script.Steps;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Script.Tests;

/// <summary>
/// Host side of the worker protocol under hostile or unlucky scripts (audit A6, A7, A8): an unexpected host exception must not
/// leave the run's worker alive with an unread result, <c>context.set</c> and the result have a budget, and script strings
/// are never turned into dates. Real worker, no LLM.
/// </summary>
[Collection("ScriptWorker")]
public sealed class ScriptHostRobustnessTests
{
    private static Task<IStepResult> Run(ScriptStep step, PipelineContext? context = null)
        => ((IStep)step).ExecuteAsync(new JsonStepResult(step, JValue.CreateNull()), context ?? new PipelineContext(), 1, null, CancellationToken.None);

    private static ScriptStep Step(string script, string id) => new(id) { Script = script };

    // ---- A8 -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_iso_date_string_in_the_result_stays_a_string_with_its_offset()
    {
        var result = await Run(Step("""return { at: "2026-11-15T10:00:00+02:00" };""", "a8-result"));

        Assert.False(result.HasError, result.Error?.Message);
        JToken at = ((JObject)(JToken)result.Value!)["at"]!;
        Assert.Equal(JTokenType.String, at.Type);
        Assert.Equal("2026-11-15T10:00:00+02:00", (string?)at);
    }

    [Fact]
    public async Task An_iso_date_string_written_with_context_set_stays_a_string_with_its_offset()
    {
        PipelineContext context = new();

        var result = await Run(Step("""
            context.set('stamp', { at: "2026-11-15T10:00:00+02:00" });
            return 1;
            """, "a8-set"), context);

        Assert.False(result.HasError, result.Error?.Message);
        JToken at = ((JObject)context.Metadata["stamp"]!)["at"]!;
        Assert.Equal(JTokenType.String, at.Type);
        Assert.Equal("2026-11-15T10:00:00+02:00", (string?)at);
    }

    // ---- A6 -------------------------------------------------------------------------------------------------------

    private sealed class ThrowingSetBridge : IScriptHostBridge
    {
        public string? Get(string key) => null;

        public void Set(string key, string json) => throw new InvalidOperationException("boom in the host");

        public void Log(string level, string text)
        {
        }

        public Task<HostCallReply> CallAsync(string function, string argsJson, CancellationToken cancellationToken)
            => Task.FromResult(new HostCallReply(false, null, "none"));
    }

    [Fact]
    public async Task An_unexpected_host_exception_does_not_leak_its_result_into_the_next_call_of_the_run()
    {
        var pieces = new List<AITaskAgent.Script.Protocol.BundlePiece>
        {
            new("a", false, "a", "context.set('k', 1); return 'first';"),
            new("b", false, "b", "return 'second';"),
        };
        (ScriptRunSession? session, _, string? failure, _) = await ScriptRunSession.OpenAsync("a6-leak", pieces, 64, CancellationToken.None);
        Assert.NotNull(session);
        Assert.Null(failure);
        await using (session)
        {
            WorkerResult first = await session.CallAsync("a", new WorkerCall("null", 5000, 64, 512), new ThrowingSetBridge(), CancellationToken.None);
            WorkerResult second = await session.CallAsync("b", new WorkerCall("null", 5000, 64, 512), new ThrowingSetBridge(), CancellationToken.None);

            Assert.NotNull(first.Error);
            Assert.Null(second.Error);
            Assert.Equal("second", (string?)second.Value);
        }
    }

    [Fact]
    public async Task A_context_set_nested_beyond_the_json_depth_fails_the_step_and_the_next_call_gets_its_own_result()
    {
        var pieces = new List<AITaskAgent.Script.Protocol.BundlePiece>
        {
            new("deep", false, "deep", "var o = {}; var p = o; for (var i = 0; i < 400; i++) { p.n = {}; p = p.n; } context.set('deep', o); return 'first';"),
            new("ok", false, "ok", "return 'second';"),
        };
        (ScriptRunSession? session, _, _, _) = await ScriptRunSession.OpenAsync("a6-deep", pieces, 64, CancellationToken.None);
        Assert.NotNull(session);
        await using (session)
        {
            PipelineContext context = new();
            ScriptStep deep = Step("unused", "deep");
            ScriptStep ok = Step("unused", "ok");
            // The real bridge of ScriptStep is private: go through the step with a bundled session instead.
            await using IAsyncDisposable attached = ScriptRunSessions.Attach(
                context, session, new Dictionary<object, string> { [deep] = "deep", [ok] = "ok" });

            var first = await Run(deep, context);
            var second = await Run(ok, context);

            Assert.True(first.HasError);
            Assert.False(second.HasError, second.Error?.Message);
            Assert.Equal("second", (string?)(JToken)second.Value!);
        }
    }

    [Fact]
    public async Task A_timeout_above_the_ceiling_is_a_configuration_error()
    {
        ScriptStep step = Step("return 1;", "a6-timeout");
        step.TimeoutMs = int.MaxValue;

        var result = await Run(step);

        Assert.True(result.HasError);
        Assert.Contains("timeoutMs", result.Error!.Message);
        Assert.Contains("at most", result.Error.Message);
        Assert.Equal(0, ScriptWorkerClient.StartedWorkers("a6-timeout"));
    }

    // ---- A7 -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Context_set_over_the_byte_budget_fails_the_step_and_kills_the_worker()
    {
        PipelineContext context = new();

        // 20 sets of ~1 MB each: over the 16 MB budget of one call.
        var result = await Run(Step("""
            var s = 'x'.repeat(1024 * 1024);
            for (var i = 0; i < 20; i++) { context.set('k' + i, s); }
            return 1;
            """, "a7-bytes"), context);

        Assert.True(result.HasError);
        Assert.Contains("context.set", result.Error!.Message);
        Assert.Contains("budget", result.Error.Message);
        Assert.Equal(0, ScriptWorkerClient.ActiveWorkers("a7-bytes"));
    }

    [Fact]
    public async Task Context_set_over_the_key_budget_fails_the_step()
    {
        var result = await Run(Step("""
            for (var i = 0; i < 1500; i++) { context.set('k' + i, i); }
            return 1;
            """, "a7-keys"));

        Assert.True(result.HasError);
        Assert.Contains("distinct", result.Error!.Message);
        Assert.Contains("budget", result.Error.Message);
        Assert.Equal(0, ScriptWorkerClient.ActiveWorkers("a7-keys"));
    }

    [Fact]
    public async Task Context_set_within_the_budget_keeps_working()
    {
        PipelineContext context = new();

        var result = await Run(Step("""
            var s = 'x'.repeat(1024 * 1024);
            for (var i = 0; i < 5; i++) { context.set('k' + i, s); }
            context.set('k0', 'again');
            return 1;
            """, "a7-ok"), context);

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal("again", (string?)(JToken)context.Metadata["k0"]!);
        Assert.Equal(5, context.Metadata.Keys.Count(k => k.StartsWith('k')));
    }

    [Fact]
    public async Task A_result_over_the_size_budget_fails_the_step_and_kills_the_worker()
    {
        var result = await Run(Step("""
            var s = 'y'.repeat(1024 * 1024);
            var a = [];
            for (var i = 0; i < 20; i++) { a.push(s); }
            return a;
            """, "a7-result"));

        Assert.True(result.HasError);
        Assert.Contains("budget", result.Error!.Message);
        Assert.Equal(0, ScriptWorkerClient.ActiveWorkers("a7-result"));
    }
}
