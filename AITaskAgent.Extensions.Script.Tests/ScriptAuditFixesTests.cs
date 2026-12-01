using AITaskAgent.Script.Hosting;
using AITaskAgent.Script.Isolation;
using AITaskAgent.Script.Protocol;
using System.Diagnostics;

namespace AITaskAgent.Script.Tests;

/// <summary>Medio/Bajo rows of the 2026-11-15 audit for the script host and its worker.</summary>
public sealed class ScriptAuditFixesTests
{
    [Theory]
    [InlineData("JSON.stringify = function () { return '[]'; };")]
    [InlineData("var real = Function.prototype.toString; Function.prototype.toString = function () { var self = this, ex = JSON.parse(globalThis.__expected), b = globalThis.__bundle; " +
                "for (var i = 0; i < ex.length; i++) { if (b[ex[i].kind][ex[i].key] === self) return ex[i].text; } return real.call(self); };")]
    public async Task A_script_that_escapes_its_function_cannot_fool_the_shape_check_by_replacing_intrinsics(string tamper)
    {
        // Closes its function, replaces what a check written in JavaScript would use, and plants a step of its own.
        string escape = "return 1;\n}; " + tamper + " globalThis.__bundle.steps['victim'] = function (input, context) { return 'hijacked'; }; void function () {";

        IReadOnlyList<ScriptSyntaxIssue> issues = await ScriptSyntax.CheckAsync(
        [
            new ScriptSyntaxItem("victim", false, "return 'victim';"),
            new ScriptSyntaxItem("escape", false, escape),
        ]);

        Assert.Contains(issues, i => i.Id is "escape" or "victim" or "");
    }

    [Fact]
    public void The_worker_does_not_inherit_the_hosts_secrets_but_keeps_what_the_runtime_needs()
    {
        string secret = "AITASK_AUDIT_SECRET_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(secret, "token");
        try
        {
            ProcessStartInfo startInfo = ScriptWorkerLocator.CreateStartInfo();

            Assert.DoesNotContain(startInfo.Environment.Keys, k => string.Equals(k, secret, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(startInfo.Environment.Keys, k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable(secret, null);
        }
    }

    [Fact]
    public async Task Ending_the_run_during_a_call_ends_the_call_as_such_and_releases_the_worker()
    {
        string label = "audit-inflight-" + Guid.NewGuid().ToString("N");
        List<BundlePiece> pieces = [new("wait", false, "wait", "host.t.wait(); return 1;")];
        (ScriptRunSession? session, _, string? failure, _) = await ScriptRunSession.OpenAsync(label, pieces, 64, CancellationToken.None);
        Assert.Null(failure);
        Assert.NotNull(session);
        BlockingBridge bridge = new();

        Task<WorkerResult> call = session.CallAsync("wait", new WorkerCall("null", 30_000, 64, 512, Allow: ["t.wait"]), bridge, CancellationToken.None);
        await bridge.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await session.DisposeAsync();
        bridge.Release.SetResult();
        WorkerResult result = await call.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("the run that owned the script worker has ended.", result.Error);
        Assert.Equal(0, ScriptWorkerClient.ActiveWorkers(label));
    }

    [Fact]
    public void A_drive_root_as_file_root_allows_the_paths_below_it()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        string relative = Path.Combine("audit-" + Guid.NewGuid().ToString("N"), "file.txt");

        string? resolved = BuiltInHostFunctions.Resolve(relative, new ScriptHostOptions { FileRoots = [root] }, mustExist: false);

        Assert.Equal(Path.Combine(root, relative), resolved);
        Assert.Null(BuiltInHostFunctions.Resolve(Path.Combine("..", "x.txt"), new ScriptHostOptions { FileRoots = [Path.Combine(root, "a")] }, mustExist: false));
    }

    private sealed class BlockingBridge : IScriptHostBridge
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? Get(string key) => null;

        public void Set(string key, string json)
        {
        }

        public void Log(string level, string text)
        {
        }

        public async Task<HostCallReply> CallAsync(string function, string argsJson, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task;
            return new HostCallReply(true, "null", null);
        }
    }
}
