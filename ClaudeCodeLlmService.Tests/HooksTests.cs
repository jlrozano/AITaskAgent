using System.Text.RegularExpressions;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// Claude Code hooks as callbacks of this process (<see cref="ClaudeCodeHooks"/>) over the fake <c>claude</c>, which registers them from the
/// <c>initialize</c> and sends <c>hook_callback</c> before and after each tool as the real 2.1.325 did in the probe of 2026-11-16.
/// </summary>
public sealed class HooksTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly string _secret;
    private readonly string _other;

    public HooksTests()
    {
        _secret = Path.Combine(_h.Dir, "secret.txt");
        _other = Path.Combine(_h.Dir, "other.txt");
        File.WriteAllText(_secret, "SECRET=abc123\nOWNER=probe\n");
        File.WriteAllText(_other, "VALUE=zeta42\n");
    }

    public void Dispose() => _h.Dispose();

    private LlmRequest ReadRequest(ClaudeCodeHooks? hooks, object? extra = null)
    {
        var request = _h.Request($"lee el fichero [[fake:hk-read:{_secret}]]", extra);
        if (hooks != null)
            request.Conversation.Metadata[ClaudeCodeHooks.Key] = hooks;
        return request;
    }

    private static readonly ToolDefinition Lookup = new()
    {
        Name = "lookup_code",
        Description = "Returns the code of a key.",
        ParametersJsonSchema = """{"type":"object","properties":{"key":{"type":"string"}},"required":["key"]}"""
    };

    [Fact]
    public async Task A_pre_tool_hook_that_denies_stops_the_tool_and_the_model_sees_the_reason()
    {
        var seen = new List<ClaudeCodeToolCall>();
        var hooks = new ClaudeCodeHooks().BeforeTool("Read", (call, _) =>
        {
            seen.Add(call);
            return Task.FromResult<ClaudeCodeBeforeTool?>(ClaudeCodeBeforeTool.Deny("secret files are off limits"));
        });

        var result = await _h.Service.InvokeAsync(ReadRequest(hooks));

        Assert.True(result.IsSuccess, result.Error?.Message + "\n" + _h.Logger.All);
        Assert.Contains("PreToolUse:Read hook error: secret files are off limits", result.Content);
        Assert.DoesNotContain("abc123", result.Content);
        var call = Assert.Single(seen);
        Assert.Equal("Read", call.ToolName);
        Assert.Equal(_secret, call.Input["file_path"]!.Value<string>());

        // Interactive transport even in Native, and the registration in the shape of the Agent SDK.
        var record = Assert.Single(_h.Calls());
        Assert.Equal("stream-json", Harness.After(Harness.Args(record), "--input-format"));
        var entry = (JObject)record["initialize"]!["PreToolUse"]![0]!;
        Assert.Equal("Read", entry["matcher"]!.Value<string>());
        Assert.Equal("hook_0", entry["hookCallbackIds"]![0]!.Value<string>());
        Assert.Equal(60 + ClaudeCodeHookDispatcher.CliTimeoutMarginSeconds, entry["timeout"]!.Value<int>());
        Assert.True(record["initializedAtMs"]!.Value<long>() <= record["userAtMs"]!.Value<long>());
    }

    [Fact]
    public async Task A_pre_tool_hook_can_change_the_input()
    {
        var hooks = new ClaudeCodeHooks().BeforeTool("Read", (call, _) =>
        {
            call.Input["file_path"] = _other;
            return Task.FromResult<ClaudeCodeBeforeTool?>(ClaudeCodeBeforeTool.ChangeInput(call.Input));
        });

        var result = await _h.Service.InvokeAsync(ReadRequest(hooks));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Contains("VALUE=zeta42", result.Content);
        Assert.DoesNotContain("abc123", result.Content);
    }

    [Fact]
    public async Task A_post_tool_hook_replaces_what_the_model_sees()
    {
        var hooks = new ClaudeCodeHooks().AfterTool("Read", (output, _) =>
            Task.FromResult(output.MapStrings(s => Regex.Replace(s, @"SECRET=\S+", "SECRET=***")) is { } masked
                ? ClaudeCodeAfterTool.ReplaceOutput(masked, "masked by the host")
                : null));

        var result = await _h.Service.InvokeAsync(ReadRequest(hooks));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Contains("1\tSECRET=***", result.Content);
        Assert.Contains("context=masked by the host", result.Content);
        Assert.DoesNotContain("abc123", result.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_callback_that_throws_or_runs_out_of_time_is_no_opinion_and_the_call_goes_on(bool hang)
    {
        var hooks = new ClaudeCodeHooks { CallbackTimeout = TimeSpan.FromMilliseconds(300) }.BeforeTool("Read", async (_, ct) =>
        {
            if (hang)
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("host failure");
        });

        var result = await _h.Service.InvokeAsync(ReadRequest(hooks));

        Assert.True(result.IsSuccess, result.Error?.Message + "\n" + _h.Logger.All);
        Assert.Contains("SECRET=abc123", result.Content);
        Assert.Contains(_h.Logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(hang ? "did not answer within" : "threw (InvalidOperationException: host failure)"));
        var hookCall = (JObject)Assert.Single(_h.Calls())["hookCalls"]![0]!;
        Assert.True(hookCall["ok"]!.Value<bool>());
        Assert.Empty((JObject)hookCall["answer"]!["response"]!);
    }

    [Fact]
    public async Task Without_hooks_nothing_changes_no_initialize_and_native_keeps_its_transport()
    {
        var native = await _h.Service.InvokeAsync(_h.Request("hola [[fake:success]]"));
        var inProcess = _h.Request("dime alfa", new { ToolMode = "InProcess" }, system: "SISTEMA [[fake:ip-call]]") with { Tools = [Lookup] };
        // An empty set is no hooks.
        inProcess.Conversation.Metadata[ClaudeCodeHooks.Key] = new ClaudeCodeHooks();
        var served = (await _h.RunTurnAsync(inProcess, _ => "V"))[^1];

        Assert.True(native.IsSuccess, native.Error?.Message);
        Assert.True(served.IsSuccess, served.Error?.Message);
        var calls = _h.Calls();
        Assert.DoesNotContain("--input-format", Harness.Args(calls[0]));
        Assert.Equal("in-process", calls[1]["mode"]!.Value<string>());
        Assert.Equal(JTokenType.Null, calls[1]["initialize"]!.Type);
        Assert.Equal(-1, calls[1]["initializedAtMs"]!.Value<long>());
    }

    [Fact]
    public async Task Hooks_and_the_in_process_server_work_together_over_every_invocation_of_the_turn()
    {
        var hooks = new ClaudeCodeHooks()
            .BeforeTool("mcp__aitask__.*", (call, _) =>
            {
                call.Input["key"] = "beta";
                return Task.FromResult<ClaudeCodeBeforeTool?>(ClaudeCodeBeforeTool.ChangeInput(call.Input));
            })
            .AfterTool("mcp__aitask__lookup_code", (output, _) =>
                Task.FromResult<ClaudeCodeAfterTool?>(ClaudeCodeAfterTool.ReplaceOutput(output.MapStrings(s => s.Replace("VALUE", "MASKED"))!)))
            // An exact-name list does not match a prefix: this one never fires.
            .BeforeTool("mcp__aitask", (_, _) => Task.FromResult<ClaudeCodeBeforeTool?>(ClaudeCodeBeforeTool.Deny("must not fire")));
        var request = _h.Request("dime alfa", new { ToolMode = "InProcess" }, system: "SISTEMA [[fake:ip-rounds:2]]") with { Tools = [Lookup] };
        request.Conversation.Metadata[ClaudeCodeHooks.Key] = hooks;
        var seen = new List<ToolCall>();

        // Two rounds: three invocations of the provider, one process; the hooks fire before and after each call, also between invocations.
        var parts = await _h.RunTurnAsync(request, call =>
        {
            seen.Add(call);
            return $"VALUE-{call.Name}-{JObject.Parse(call.Arguments)["key"]}";
        });

        var result = parts[^1];
        Assert.True(result.IsSuccess, result.Error?.Message + "\n" + _h.Logger.All);
        Assert.Equal(3, parts.Count);
        Assert.Equal(["beta", "beta"], seen.Select(c => JObject.Parse(c.Arguments)["key"]!.Value<string>()));
        Assert.Equal(2, Regex.Matches(result.Content, @"lookup_code=MASKED-lookup_code-beta \(is_error=false\)").Count);
        Assert.Equal(4, Assert.Single(_h.Calls())["hookCalls"]!.Count());
    }

    [Fact]
    public async Task The_answer_to_initialize_never_reaches_a_log_or_the_native_response()
    {
        var hooks = new ClaudeCodeHooks().AfterTool("Read", (_, _) => Task.FromResult<ClaudeCodeAfterTool?>(null));

        var result = await _h.Service.InvokeAsync(ReadRequest(hooks, new { TracePrompt = true }));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var native = result.NativeResponse is string text ? text : JsonConvert.SerializeObject(result.NativeResponse);
        foreach (var where in new[] { _h.Logger.All, native, result.Content })
        {
            Assert.DoesNotContain("fake-account-secret", where);
            Assert.DoesNotContain("FakeOrgSecret", where);
            Assert.DoesNotContain("hooks_applied", where);
        }
    }

    [Theory]
    [InlineData("FAKE_CLAUDE_HOOKS_APPLIED", "false")]
    [InlineData("FAKE_CLAUDE_INIT_ERROR", "initialize refused")]
    public async Task Hooks_that_are_not_registered_fail_the_call_before_the_prompt(string variable, string value)
    {
        var hooks = new ClaudeCodeHooks().BeforeTool("Read", (_, _) => Task.FromResult<ClaudeCodeBeforeTool?>(ClaudeCodeBeforeTool.Deny("x")));
        var request = ReadRequest(hooks, new { Env = new Dictionary<string, string> { [variable] = value } });

        var result = await _h.Service.InvokeAsync(request);

        Assert.Equal(nameof(ClaudeCodeErrorKind.HooksNotApplied), Harness.Kind(result));
        Assert.False(result.IsRetriable);
    }
}
