using System.Diagnostics;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// <c>ToolMode: "InProcess"</c> over the fake <c>claude</c>, which speaks the control protocol as the real 2.1.325 did in the probe of 2026-11-16. The
/// framework tools are served from this process; a call of the model comes back as a tool call while the process waits, and the next invocation with
/// the result continues the same process. These tests play the framework's loop by hand (<see cref="Harness.RunTurnAsync"/>); the real loop is in
/// <see cref="FrameworkIntegrationTests"/>.
/// </summary>
public sealed class InProcessToolsTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private static readonly ToolDefinition Lookup = new()
    {
        Name = "lookup_code",
        Description = "Returns the code of a key.",
        ParametersJsonSchema = """{"type":"object","properties":{"key":{"type":"string"}},"required":["key"]}"""
    };

    private sealed class Recorder : IClaudeCodeActivityObserver
    {
        private readonly Lock _gate = new();
        public List<ClaudeCodeToolUse> Uses { get; } = [];
        public List<ClaudeCodeToolResult> Results { get; } = [];

        public void OnToolUse(ClaudeCodeToolUse use)
        {
            lock (_gate)
                Uses.Add(use);
        }

        public void OnToolResult(ClaudeCodeToolResult result)
        {
            lock (_gate)
                Results.Add(result);
        }
    }

    private LlmRequest Request(string scenario, object? extra = null, ToolDefinition[]? tools = null, ConversationContext? conversation = null)
    {
        var options = JObject.FromObject(new { ToolMode = "InProcess" });
        if (extra != null)
            options.Merge(JObject.FromObject(extra));
        var request = _h.Request("dime el código de alfa", options, system: $"SISTEMA [[fake:{scenario}]]");
        return request with
        {
            Conversation = conversation ?? request.Conversation,
            Tools = tools ?? [Lookup]
        };
    }

    private static string Value(ToolCall call) => $"VALUE-{call.Name}-{JObject.Parse(call.Arguments)["key"]}";

    private JObject OnlyCall()
    {
        var call = Assert.Single(_h.Calls());
        Assert.Equal("in-process", call["mode"]!.Value<string>());
        return call;
    }

    [Fact]
    public async Task A_framework_call_comes_back_as_a_tool_call_and_its_result_continues_the_same_process()
    {
        var observer = new Recorder();
        var request = Request("ip-call");
        request.Conversation.Metadata[ClaudeCodeActivity.ObserverKey] = observer;

        var first = await _h.Service.InvokeAsync(request);

        Assert.True(first.IsSuccess, first.Error?.Message + "\n" + _h.Logger.All);
        var call = Assert.Single(first.Candidates[0].ToolCalls!);
        Assert.Equal("lookup_code", call.Name); // without the mcp__aitask__ prefix
        Assert.Equal("toolu_fake_0", call.Id); // the id of Claude's tool_use
        Assert.Equal("alfa", JObject.Parse(call.Arguments)["key"]!.Value<string>());
        Assert.Equal(FinishReason.ToolCalls, first.FinishReason);
        Assert.Equal("PRE alfa", first.Content); // the assistant text before the call
        Assert.Equal(0m, first.CostUsd);
        Assert.IsType<string>(request.Conversation.Metadata[ClaudeCodeLlmService.LiveTurnMetadataKey]);
        Assert.True(ClaudeCodeLiveTurns.IsParked(request.Conversation));
        Assert.Empty(_h.Calls()); // the process is alive, waiting

        request.Conversation.AddAssistantMessageWithToolCalls([call], first.Content);
        request.Conversation.AddToolMessage(call.Id, Value(call));
        var final = await _h.Service.InvokeAsync(request);

        Assert.True(final.IsSuccess, final.Error?.Message + "\n" + _h.Logger.All);
        Assert.Contains("lookup_code=VALUE-lookup_code-alfa (is_error=false)", final.Content);
        Assert.Null(final.Candidates[0].ToolCalls);
        Assert.False(request.Conversation.Metadata.ContainsKey(ClaudeCodeLlmService.LiveTurnMetadataKey));
        Assert.Equal(1, _h.FakeStarts());

        var record = OnlyCall();
        var argv = Harness.Args(record);
        Assert.Equal("stream-json", Harness.After(argv, "--input-format"));
        Assert.Equal("", Harness.After(argv, "--tools"));
        Assert.Contains("mcp__aitask", Harness.After(argv, "--allowedTools")!.Split(','));
        Assert.DoesNotContain("--max-turns", argv);
        Assert.Contains("--safe-mode", argv);
        Assert.Equal("sdk", JObject.Parse(Assert.Single(record["mcpConfigs"]!)!.Value<string>()!)["mcpServers"]!["aitask"]!["type"]!.Value<string>());
        Assert.Contains("mcp__aitask__<name>", record["systemText"]!.Value<string>());
        Assert.Equal("dime el código de alfa", record["stdinHead"]!.Value<string>());
        var handshake = (JArray)record["handshake"]!;
        Assert.Equal("aitask", handshake[0]!["mcp_response"]!["result"]!["serverInfo"]!["name"]!.Value<string>());
        var listed = Assert.Single((JArray)record["toolsListed"]!);
        Assert.Equal("lookup_code", listed["name"]!.Value<string>());
        Assert.Null(listed["annotations"]); // ToolDefinition does not say whether a tool only reads
        Assert.True(record["stdinClosedAfterResult"]!.Value<bool>());

        var use = Assert.Single(observer.Uses);
        Assert.Equal("mcp__aitask__lookup_code", use.Name);
        Assert.Equal(ClaudeCodeToolOrigin.Framework, use.Origin);
        Assert.True(use.InProcess);
        var seen = Assert.Single(observer.Results);
        Assert.Equal(ClaudeCodeToolOrigin.Framework, seen.Origin);
        Assert.Equal("VALUE-lookup_code-alfa", seen.Content);
        Assert.Contains("framework: mcp__aitask__lookup_code x1", _h.Logger.All);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0, null)]
    [InlineData(500_000, 500_000)]
    public async Task The_listed_tools_declare_the_result_size_only_when_the_option_sets_it(int? option, int? declared)
    {
        var request = Request("ip-call", option is null ? null : new { InProcessMaxResultSizeChars = option });

        await _h.RunTurnAsync(request, Value);

        var listed = Assert.Single((JArray)OnlyCall()["toolsListed"]!);
        Assert.Equal(declared, listed["_meta"]?["anthropic/maxResultSizeChars"]?.Value<int>());
    }

    [Fact]
    public async Task Two_rounds_are_three_invocations_of_one_process_and_their_usage_adds_up_to_the_result()
    {
        var request = Request("ip-rounds:2");

        var parts = await _h.RunTurnAsync(request, Value);

        Assert.Equal(3, parts.Count);
        Assert.Equal("toolu_fake_0", Assert.Single(parts[0].Candidates[0].ToolCalls!).Id);
        Assert.Equal("k0", JObject.Parse(parts[0].Candidates[0].ToolCalls![0].Arguments)["key"]!.Value<string>());
        Assert.Equal("toolu_fake_1", Assert.Single(parts[1].Candidates[0].ToolCalls!).Id);
        var final = parts[2];
        Assert.True(final.IsSuccess, final.Error?.Message);
        Assert.Contains("lookup_code=VALUE-lookup_code-k0", final.Content);
        Assert.Contains("lookup_code=VALUE-lookup_code-k1", final.Content);
        Assert.Equal(1, _h.FakeStarts());

        // Three assistant messages (two with calls, the final one): the result reports their sum, and so do the three invocations together.
        Assert.Equal(2, OnlyCall()["calls"]!.Count());
        Assert.Equal(3 * (2 + 792 + 1000), parts.Sum(p => p.PromptTokens));
        Assert.Equal(3 * 40, parts.Sum(p => p.CompletionTokens));
        Assert.Equal(3 * 1000, parts.Sum(p => p.CachedPromptTokens));
        Assert.All(parts.Take(2), p => Assert.Equal(1794, p.PromptTokens));
        Assert.Equal(0.01m, parts.Sum(p => p.CostUsd));
        var meter = _h.Service.Meter.Snapshot();
        Assert.Equal(1, meter.Calls);
        Assert.Equal(parts.Sum(p => p.PromptTokens), meter.Usage.Prompt);
    }

    [Fact]
    public async Task A_live_turn_keeps_its_attachment_files_until_it_ends_and_then_deletes_them()
    {
        var context = new ConversationContext();
        context.AddUserMessage("mira [[fake:ip-call]]", [MessageAttachment.FromBytes(AttachmentKind.Pdf, "text/plain", System.Text.Encoding.UTF8.GetBytes("vivo"))]);
        var request = Request("ip-call", conversation: context);
        var root = Path.Combine(_h.Dir, "tmp", "attachments");

        var first = await _h.Service.InvokeAsync(request);

        var call = Assert.Single(first.Candidates[0].ToolCalls!);
        var folder = Assert.Single(Directory.GetDirectories(root)); // the process is parked: the files are still there
        Assert.Equal("vivo", File.ReadAllText(Path.Combine(folder, "att-1.txt")));
        request.Conversation.AddAssistantMessageWithToolCalls([call], first.Content);
        request.Conversation.AddToolMessage(call.Id, Value(call));

        var final = await _h.Service.InvokeAsync(request);

        Assert.True(final.IsSuccess, final.Error?.Message);
        var args = Harness.Args(OnlyCall());
        Assert.Equal("Read", Harness.After(args, "--tools")); // in process there are no built-in tools unless named: Read comes with the attachments
        Assert.Contains(folder, args);
        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task An_abandoned_live_turn_deletes_its_attachment_files()
    {
        var context = new ConversationContext();
        context.AddUserMessage("mira", [MessageAttachment.FromBytes(AttachmentKind.Pdf, "text/plain", System.Text.Encoding.UTF8.GetBytes("vivo"))]);
        var request = Request("ip-call", new { InProcessIdleTimeoutSeconds = 0.5 }, conversation: context);
        var root = Path.Combine(_h.Dir, "tmp", "attachments");

        await _h.Service.InvokeAsync(request);
        Assert.Single(Directory.GetDirectories(root));

        Assert.True(await Harness.EventuallyAsync(() => !ClaudeCodeLiveTurns.IsParked(request.Conversation), TimeSpan.FromSeconds(10)));
        Assert.True(await Harness.EventuallyAsync(() => Directory.GetDirectories(root).Length == 0, TimeSpan.FromSeconds(10)));
        _h.AssertNoFakeAlive();
    }

    [Fact]
    public async Task When_the_final_invocation_fails_the_meter_still_records_the_tokens_the_stream_showed()
    {
        var request = Request("ip-failfinal");

        var parts = await _h.RunTurnAsync(request, Value);

        Assert.False(parts[^1].IsSuccess);
        var meter = _h.Service.Meter.Snapshot();
        Assert.Equal(1, meter.Calls);
        Assert.Equal(1, meter.Failures);
        Assert.Equal(1794, meter.Usage.Prompt); // the one assistant message of the stream: the failed result reports no usage
        Assert.Equal(1, meter.ToolCalls);
    }

    [Fact]
    public async Task Each_pause_has_a_new_key_and_a_stale_copy_of_the_conversation_does_not_reach_the_turn()
    {
        var request = Request("ip-rounds:2");

        var first = await _h.Service.InvokeAsync(request);
        var call0 = Assert.Single(first.Candidates[0].ToolCalls!);
        var key0 = (string)request.Conversation.Metadata[ClaudeCodeLlmService.LiveTurnMetadataKey]!;
        request.Conversation.AddAssistantMessageWithToolCalls([call0], first.Content);
        request.Conversation.AddToolMessage(call0.Id, Value(call0));

        var second = await _h.Service.InvokeAsync(request);
        var call1 = Assert.Single(second.Candidates[0].ToolCalls!);
        var key1 = (string)request.Conversation.Metadata[ClaudeCodeLlmService.LiveTurnMetadataKey]!;
        Assert.NotEqual(key0, key1);

        // A branch cloned at the first pause comes back with the old key: it falls back to a new call and the live turn is not touched.
        var stale = Request("ip-call").Conversation;
        stale.Metadata[ClaudeCodeLlmService.LiveTurnMetadataKey] = key0;
        Assert.False(ClaudeCodeLiveTurns.Abandon(stale));
        Assert.True(ClaudeCodeLiveTurns.IsParked(request.Conversation));

        request.Conversation.AddAssistantMessageWithToolCalls([call1], second.Content);
        request.Conversation.AddToolMessage(call1.Id, Value(call1));
        var final = await _h.Service.InvokeAsync(request);
        Assert.True(final.IsSuccess, final.Error?.Message + "\n" + _h.Logger.All);
        Assert.Contains("lookup_code=VALUE-lookup_code-k1", final.Content);
        Assert.Equal(1, _h.FakeStarts());
    }

    [Fact]
    public async Task Calls_that_arrive_together_go_back_in_one_batch()
    {
        var request = Request("ip-parallel:force");

        var parts = await _h.RunTurnAsync(request, Value);

        Assert.Equal(2, parts.Count);
        var calls = parts[0].Candidates[0].ToolCalls!;
        Assert.Equal(["alfa", "beta"], calls.Select(c => JObject.Parse(c.Arguments)["key"]!.Value<string>()).Order());
        Assert.Contains("VALUE-lookup_code-alfa", parts[1].Content);
        Assert.Contains("VALUE-lookup_code-beta", parts[1].Content);
        Assert.True(OnlyCall()["together"]!.Value<bool>());
    }

    [Fact]
    public async Task A_built_in_tool_runs_inside_claude_code_and_only_the_framework_call_comes_back_each_with_its_origin()
    {
        var file = Path.Combine(_h.Dir, "data.txt");
        File.WriteAllText(file, "DATA=42\n");
        var observer = new Recorder();
        var request = Request($"ip-mixed:{file}", new { Tools = "Read" });
        request.Conversation.Metadata[ClaudeCodeActivity.ObserverKey] = observer;

        var parts = await _h.RunTurnAsync(request, Value);

        Assert.Equal(2, parts.Count);
        Assert.Equal("lookup_code", Assert.Single(parts[0].Candidates[0].ToolCalls!).Name);
        Assert.Contains("DATA=42", parts[1].Content);
        Assert.Contains("lookup_code=VALUE-lookup_code-alfa", parts[1].Content);
        Assert.Equal(ClaudeCodeToolOrigin.ClaudeCode, Assert.Single(observer.Uses, u => u.Name == "Read").Origin);
        Assert.Equal(ClaudeCodeToolOrigin.ClaudeCode, Assert.Single(observer.Results, r => r.Name == "Read").Origin);
        Assert.Equal(ClaudeCodeToolOrigin.Framework, Assert.Single(observer.Uses, u => u.Name == "mcp__aitask__lookup_code").Origin);
        Assert.Contains("framework: mcp__aitask__lookup_code x1; Claude Code: Read x1", _h.Logger.All);
        Assert.Equal("Read", Harness.After(Harness.Args(OnlyCall()), "--tools"));
    }

    [Fact]
    public void The_origin_of_a_tool_follows_its_name()
    {
        var monitor = new ClaudeCodeStreamMonitor(new ClaudeCodeSettings { ToolMode = ToolMode.InProcess, InProcessToolNames = ["lookup_code"], Tools = ["Read"] });

        Assert.Equal((ClaudeCodeToolOrigin.Framework, (string?)null), monitor.OriginOf("mcp__aitask__lookup_code"));
        Assert.Equal((ClaudeCodeToolOrigin.ExternalMcp, "graph"), monitor.OriginOf("mcp__graph__graph_search"));
        Assert.Equal((ClaudeCodeToolOrigin.ClaudeCode, (string?)null), monitor.OriginOf("Read"));
        Assert.Equal((ClaudeCodeToolOrigin.MisnamedFramework, (string?)null), monitor.OriginOf("lookup_code"));
        var use = new ClaudeCodeToolUse("1", "x", "{}", null) { InProcess = true };
        Assert.Equal(ClaudeCodeToolOrigin.Framework, use.Origin);
        Assert.True(new ClaudeCodeToolResult("1", "x", "{}", "", true, TimeSpan.Zero, null) { Misnamed = true }.Misnamed);
    }

    [Fact]
    public async Task A_conversation_that_does_not_continue_the_turn_stops_it_and_starts_a_new_call_without_failing()
    {
        var request = Request("ip-call");
        var first = await _h.Service.InvokeAsync(request);
        Assert.NotNull(first.Candidates[0].ToolCalls);

        // The results never came: the history goes on with other messages.
        request.Conversation.AddAssistantMessage("otra respuesta");
        request.Conversation.AddUserMessage("otra pregunta");
        var second = await _h.Service.InvokeAsync(request);

        Assert.True(second.IsSuccess, second.Error?.Message + "\n" + _h.Logger.All);
        Assert.NotNull(second.Candidates[0].ToolCalls); // the new process asks again
        Assert.Contains(_h.Logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("cannot go on"));
        Assert.Equal(2, _h.FakeStarts());
        Assert.True(ClaudeCodeLiveTurns.Abandon(request.Conversation));
        _h.AssertNoFakeAlive();
    }

    [Fact]
    public async Task A_turn_that_no_longer_exists_falls_back_to_a_new_call_with_the_whole_history()
    {
        var request = Request("ip-call");
        var first = await _h.Service.InvokeAsync(request);
        var call = Assert.Single(first.Candidates[0].ToolCalls!);
        var key = (string)request.Conversation.Metadata[ClaudeCodeLlmService.LiveTurnMetadataKey]!;
        // As after a restart of the host: the key is in the (persisted) conversation, the process is gone.
        Assert.True(ClaudeCodeLiveTurns.Abandon(request.Conversation));
        request.Conversation.Metadata[ClaudeCodeLlmService.LiveTurnMetadataKey] = key;
        request.Conversation.AddAssistantMessageWithToolCalls([call], first.Content);
        request.Conversation.AddToolMessage(call.Id, Value(call));

        var parts = await _h.RunTurnAsync(request, Value);

        Assert.True(parts[^1].IsSuccess, parts[^1].Error?.Message);
        Assert.Contains(_h.Logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("no longer exists"));
        var record = OnlyCall(); // the first process was killed and logged nothing
        Assert.StartsWith(ClaudeCodePrompt.TranscriptHeader, record["stdinHead"]!.Value<string>());
        Assert.Contains("[assistant tool call: lookup_code", ClaudeCodePrompt.Build(request).Prompt);
    }

    [Fact]
    public async Task A_parked_turn_nobody_comes_back_to_is_killed_after_its_idle_time_out()
    {
        var request = Request("ip-call", new { InProcessIdleTimeoutSeconds = 0.5 });

        var first = await _h.Service.InvokeAsync(request);

        Assert.NotNull(first.Candidates[0].ToolCalls);
        Assert.True(await Harness.EventuallyAsync(() => !ClaudeCodeLiveTurns.IsParked(request.Conversation), TimeSpan.FromSeconds(10)));
        _h.AssertNoFakeAlive();
        Assert.Contains("nobody came back to the live turn", _h.Logger.All);
        var meter = _h.Service.Meter.Snapshot();
        Assert.Equal(1, meter.Failures);
        Assert.Equal(1794, meter.Usage.Prompt); // what the stream showed before the pause
    }

    [Fact]
    public async Task Abandon_kills_the_live_turn_at_once()
    {
        var request = Request("ip-call");
        await _h.Service.InvokeAsync(request);
        Assert.True(ClaudeCodeLiveTurns.IsParked(request.Conversation));

        Assert.True(ClaudeCodeLiveTurns.Abandon(request.Conversation));

        Assert.False(request.Conversation.Metadata.ContainsKey(ClaudeCodeLlmService.LiveTurnMetadataKey));
        _h.AssertNoFakeAlive();
        Assert.False(ClaudeCodeLiveTurns.Abandon(request.Conversation));
    }

    [Fact]
    public async Task When_the_framework_allows_no_more_tools_the_instruction_reaches_the_model_and_later_calls_are_refused()
    {
        var request = Request("ip-rounds:3");
        var first = await _h.Service.InvokeAsync(request);
        var call = Assert.Single(first.Candidates[0].ToolCalls!);
        request.Conversation.AddAssistantMessageWithToolCalls([call], first.Content);
        request.Conversation.AddToolMessage(call.Id, Value(call));
        // What the step's loop does after its iteration limit with an onToolLimit hook.
        request.Conversation.AddUserMessage("Answer now without tools.");
        request.Options["tool_choice"] = "none";

        var final = await _h.Service.InvokeAsync(request);

        Assert.True(final.IsSuccess, final.Error?.Message + "\n" + _h.Logger.All);
        Assert.Null(final.Candidates[0].ToolCalls);
        Assert.Contains("VALUE-lookup_code-k0\n\n[Message from the user]\nAnswer now without tools. (is_error=false)", final.Content);
        Assert.Contains("lookup_code=Not executed: no more tool calls are allowed", final.Content);
        Assert.Equal(1, _h.FakeStarts());
    }

    [Fact]
    public async Task A_loop_cut_before_the_calls_ran_answers_them_as_not_executed_with_the_instruction()
    {
        var request = Request("ip-rounds:2");
        var first = await _h.Service.InvokeAsync(request);
        Assert.NotNull(first.Candidates[0].ToolCalls);
        // The repeat detector cut the loop: the calls are not in the conversation, the final-answer prompt is.
        request.Conversation.AddUserMessage("Stop and answer.");
        request.Options["tool_choice"] = "none";

        var final = await _h.Service.InvokeAsync(request);

        Assert.True(final.IsSuccess, final.Error?.Message + "\n" + _h.Logger.All);
        Assert.True(final.Content.Contains("lookup_code=Not executed: the host ended the tool loop before running this call.\n\n[Message from the user]\nStop and answer. (is_error=true)"), final.Content);
        Assert.Equal(1, _h.FakeStarts());
    }

    [Fact]
    public async Task A_model_that_keeps_calling_after_the_refusal_is_cut()
    {
        var request = Request("ip-runaway:30");
        request.Options["tool_choice"] = "none";

        var result = await _h.Service.InvokeAsync(request);

        Assert.Equal("MaxTurns", Harness.Kind(result));
        Assert.Contains("no more are allowed", result.Error!.Message);
        _h.AssertNoFakeAlive();
    }

    [Fact]
    public async Task Streaming_returns_the_calls_as_tool_call_updates()
    {
        var request = Request("ip-call");

        var chunks = new List<LlmStreamChunk>();
        await foreach (var chunk in _h.Service.InvokeStreamingAsync(request))
            chunks.Add(chunk);

        // The text of the pause streams first (StreamingTests); the calls come in the final chunk.
        Assert.Equal("PRE alfa", string.Concat(chunks.Select(c => c.Delta)));
        var update = Assert.Single(chunks[^1].ToolCallUpdates!);
        Assert.Equal("toolu_fake_0", update.ToolCallId);
        Assert.Equal("lookup_code", update.FunctionName);
        Assert.Equal(FinishReason.ToolCalls, chunks[^1].FinishReason);
        Assert.True(ClaudeCodeLiveTurns.Abandon(request.Conversation));
    }

    [Fact]
    public async Task Without_tools_the_call_is_a_plain_one()
    {
        var request = Request("text:PLAIN") with { Tools = null };

        var result = await _h.Service.InvokeAsync(request);

        Assert.Equal("PLAIN", result.Content);
        Assert.DoesNotContain("--input-format", Harness.Args(Assert.Single(_h.Calls())));
    }

    [Fact]
    public async Task Explicit_tools_and_max_turns_are_kept_and_the_configured_hints_win()
    {
        var parts = await _h.RunTurnAsync(Request("ip-call", new { Tools = "Read", MaxTurns = 4, ToolNameHints = new { lookup_code = "mcp__aitask__lookup_code" } }), Value);

        Assert.True(parts[^1].IsSuccess, parts[^1].Error?.Message);
        var call = OnlyCall();
        var argv = Harness.Args(call);
        Assert.Equal("Read", Harness.After(argv, "--tools"));
        Assert.Equal("4", Harness.After(argv, "--max-turns"));
        Assert.Equal(["Read", "mcp__aitask"], Harness.After(argv, "--allowedTools")!.Split(','));
        Assert.DoesNotContain("mcp__aitask__<name>", call["systemText"]!.Value<string>());
        Assert.Contains("`lookup_code` -> `mcp__aitask__lookup_code`", call["systemText"]!.Value<string>());
    }

    [Fact]
    public async Task The_server_name_is_configurable_and_validated()
    {
        var ok = await _h.RunTurnAsync(Request("ip-call", new { InProcessServerName = "fw" }), Value);
        Assert.True(ok[^1].IsSuccess, ok[^1].Error?.Message);
        var call = OnlyCall();
        Assert.Equal("fw", call["server"]!.Value<string>());
        Assert.Contains("mcp__fw", Harness.After(Harness.Args(call), "--allowedTools")!.Split(','));

        var bad = await _h.Service.InvokeAsync(Request("ip-call", new { InProcessServerName = "bad name" }));
        Assert.Equal("InvalidSettings", Harness.Kind(bad));
        var clash = await _h.Service.InvokeAsync(Request("ip-call", new { McpServers = new { aitask = new { Command = "x" } } }));
        Assert.Equal("InvalidSettings", Harness.Kind(clash));
    }

    [Fact]
    public async Task A_session_by_conversation_is_written_when_the_turn_ends_and_the_next_turn_resumes_it()
    {
        var configDir = Path.Combine(_h.Dir, "claude-config");
        var extra = new { SessionMode = "Conversation", Env = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = configDir } };
        var context = new ConversationContext();
        context.AddUserMessage("primera");

        var first = await _h.RunTurnAsync(Request("ip-call", extra, conversation: context), Value);
        Assert.True(first[^1].IsSuccess, first[^1].Error?.Message);
        Assert.True(context.Metadata.ContainsKey(ClaudeCodeLlmService.SessionMetadataKey));

        // What FinalizeAsync leaves: the canonical pair of the turn, then the next user message.
        var next = new ConversationContext();
        next.Metadata[ClaudeCodeLlmService.SessionMetadataKey] = context.Metadata[ClaudeCodeLlmService.SessionMetadataKey];
        next.AddUserMessage("primera");
        next.AddAssistantMessage(first[^1].Content);
        next.AddUserMessage("segunda");
        var second = await _h.RunTurnAsync(Request("ip-call", extra, conversation: next), Value);

        Assert.True(second[^1].IsSuccess, second[^1].Error?.Message + "\n" + _h.Logger.All);
        Assert.StartsWith("IP-OK run 2", second[^1].Content);
        var calls = _h.Calls();
        Assert.Equal(2, calls.Count);
        var id = Harness.After(Harness.Args(calls[0]), "--session-id");
        Assert.NotNull(id);
        Assert.Equal(id, Harness.After(Harness.Args(calls[1]), "--resume"));
        Assert.Equal("segunda", calls[1]["stdinHead"]!.Value<string>());
        Assert.Equal(0.01m, second.Sum(p => p.CostUsd)); // cumulative 0.02 minus the 0.01 the session had
    }

    [Fact]
    public async Task A_cli_that_never_answers_is_killed_on_timeout()
    {
        // The request timeout is a wall clock that starts with the call: under load it can end before the fake has started and
        // recorded its pid, and then there is no process to prove anything about. Each run must time out; the first run whose fake
        // had started decides. A longer limit is only tried when the precondition was missing, never after a survivor.
        foreach (var seconds in new[] { 2, 10, 30 })
        {
            var before = _h.FakeStarts();
            var result = await _h.Service.InvokeAsync(Request("ip-hang", new { RetryMaxAttempts = 1 }) with { RequestTimeoutSeconds = seconds });

            Assert.Equal("Timeout", Harness.Kind(result));
            if (_h.FakeStarts() > before)
            {
                _h.AssertNoFakeAlive();
                return;
            }
        }

        Assert.Fail("the fake never started before the request timed out, even with 30 s");
    }

    [Fact]
    public async Task A_cancelled_call_propagates_and_leaves_nothing_running()
    {
        using var cts = new CancellationTokenSource();
        var call = _h.Service.InvokeAsync(Request("ip-hang"), cts.Token);

        // Cancel once the fake runs (it records its pid first thing), not after a fixed time: under load the fake may not have started
        // after 1.5 s, and then there is no process to prove anything about and no pid file to read.
        Assert.True(await Harness.EventuallyAsync(() => _h.FakeStarts() > 0 || call.IsCompleted, TimeSpan.FromSeconds(30)), "the fake never started");
        Assert.False(call.IsCompleted, "the call ended before it was cancelled");
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        _h.AssertNoFakeAlive();
    }

    [Fact]
    public async Task The_server_answers_ping_notifications_unknown_methods_and_other_control_requests()
    {
        var server = new ClaudeCodeInProcessServer("aitask", [Lookup]);
        async Task<JObject> HandleAsync(string json) => JObject.Parse((await server.HandleAsync(JObject.Parse(json), CancellationToken.None))!);

        var ping = await HandleAsync("""{"type":"control_request","request_id":"r1","request":{"subtype":"mcp_message","server_name":"aitask","message":{"jsonrpc":"2.0","id":7,"method":"ping"}}}""");
        Assert.Equal("success", ping["response"]!["subtype"]!.Value<string>());
        Assert.Equal(7, ping["response"]!["response"]!["mcp_response"]!["id"]!.Value<int>());
        Assert.Empty((JObject)ping["response"]!["response"]!["mcp_response"]!["result"]!);

        var note = await HandleAsync("""{"type":"control_request","request_id":"r2","request":{"subtype":"mcp_message","server_name":"aitask","message":{"jsonrpc":"2.0","method":"notifications/cancelled"}}}""");
        Assert.Equal("r2", note["response"]!["request_id"]!.Value<string>());
        Assert.NotNull(note["response"]!["response"]!["mcp_response"]!["result"]);

        var unknown = await HandleAsync("""{"type":"control_request","request_id":"r3","request":{"subtype":"mcp_message","server_name":"aitask","message":{"jsonrpc":"2.0","id":8,"method":"resources/list"}}}""");
        Assert.Equal(-32601, unknown["response"]!["response"]!["mcp_response"]!["error"]!["code"]!.Value<int>());

        var other = await HandleAsync("""{"type":"control_request","request_id":"r4","request":{"subtype":"can_use_tool","tool_name":"Bash"}}""");
        Assert.Equal("error", other["response"]!["subtype"]!.Value<string>());
        Assert.Contains("can_use_tool", other["response"]!["error"]!.Value<string>());

        var otherServer = await HandleAsync("""{"type":"control_request","request_id":"r5","request":{"subtype":"mcp_message","server_name":"graph","message":{"jsonrpc":"2.0","id":9,"method":"tools/list"}}}""");
        Assert.Equal("error", otherServer["response"]!["subtype"]!.Value<string>());

        Assert.Null(await server.HandleAsync(JObject.Parse("""{"type":"control_cancel_request","request_id":"r9"}"""), CancellationToken.None));
    }

    [Fact]
    public async Task A_tools_call_waits_for_its_answer_and_a_cancel_of_the_cli_ends_it()
    {
        var server = new ClaudeCodeInProcessServer("aitask", [Lookup]);
        var arrived = new List<ClaudeCodePendingCall>();
        server.CallArrived = arrived.Add;
        const string Call = """{"type":"control_request","request_id":"c1","request":{"subtype":"mcp_message","server_name":"aitask","message":{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"lookup_code","arguments":{"key":"alfa"},"_meta":{"claudecode/toolUseId":"toolu_x"}}}}}""";

        var answered = server.HandleAsync(JObject.Parse(Call), CancellationToken.None);
        var pending = Assert.Single(arrived);
        Assert.False(answered.IsCompleted);
        Assert.Equal("toolu_x", pending.ToToolCall().Id);
        pending.Answer.SetResult(("V", false));
        var response = JObject.Parse((await answered)!);
        Assert.Equal("V", response["response"]!["response"]!["mcp_response"]!["result"]!["content"]![0]!["text"]!.Value<string>());

        var cancelled = server.HandleAsync(JObject.Parse(Call.Replace("\"c1\"", "\"c2\"")), CancellationToken.None);
        await server.HandleAsync(JObject.Parse("""{"type":"control_cancel_request","request_id":"c2"}"""), CancellationToken.None);
        var error = JObject.Parse((await cancelled)!);
        Assert.True(error["response"]!["response"]!["mcp_response"]!["result"]!["isError"]!.Value<bool>());
        Assert.True(arrived[1].Answer.Task.IsCanceled);
    }

    [Fact]
    public void The_monitor_stops_a_run_whose_in_process_server_did_not_connect()
    {
        var monitor = new ClaudeCodeStreamMonitor(new ClaudeCodeSettings { ToolMode = ToolMode.InProcess, MaxTurns = 0, QuotaStopUtilization = 0 });

        var stop = monitor.OnLine("""{"type":"system","subtype":"init","mcp_servers":[{"name":"aitask","status":"failed","source":"sdk"}]}""");

        Assert.True(stop);
        Assert.Equal(StreamAbort.McpUnavailable, monitor.Abort);
    }

    private LlmRequest NamingRequest(object? extra = null)
    {
        var options = JObject.FromObject(new { ToolMode = "InProcess" });
        if (extra != null)
            options.Merge(JObject.FromObject(extra));
        var request = _h.Request("dime el código de alfa", options, system: "SISTEMA [[fake:ip-naming]] Usa `lookup_code` para leer; lookup_code acepta key.");
        return request with { Tools = [Lookup] };
    }

    [Fact]
    public async Task The_tool_names_of_the_system_prompt_get_their_prefix_and_the_model_calls_the_tool_at_once()
    {
        var observer = new Recorder();
        var request = NamingRequest();
        request.Conversation.Metadata[ClaudeCodeActivity.ObserverKey] = observer;

        var parts = await _h.RunTurnAsync(request, Value);

        Assert.True(parts[^1].IsSuccess, parts[^1].Error?.Message + Environment.NewLine + _h.Logger.All);
        Assert.Contains("first=prefixed", parts[^1].Content);
        var system = OnlyCall()["systemText"]!.Value<string>()!;
        Assert.Contains("Usa `mcp__aitask__lookup_code` para leer; mcp__aitask__lookup_code acepta key.", system);
        Assert.Equal("dime el código de alfa", OnlyCall()["stdinHead"]!.Value<string>());
        Assert.DoesNotContain(observer.Uses, u => u.Misnamed);
        Assert.Equal(2, parts.Count);
    }

    [Fact]
    public async Task Without_the_prefix_the_bare_call_is_flagged_as_misnamed_and_not_counted()
    {
        var observer = new Recorder();
        var request = NamingRequest(new { InProcessQualifyToolNames = false });
        request.Conversation.Metadata[ClaudeCodeActivity.ObserverKey] = observer;

        var parts = await _h.RunTurnAsync(request, Value);

        Assert.True(parts[^1].IsSuccess, parts[^1].Error?.Message + Environment.NewLine + _h.Logger.All);
        Assert.Contains("first=bare", parts[^1].Content);
        Assert.Equal(2, parts.Count); // the bare call never reached the server: only one call came back
        var bare = Assert.Single(observer.Uses, u => u.Name == "lookup_code");
        Assert.True(bare.Misnamed);
        Assert.Equal(ClaudeCodeToolOrigin.MisnamedFramework, bare.Origin);
        Assert.False(bare.InProcess);
        var rejected = Assert.Single(observer.Results, r => r.ToolUseId == bare.Id);
        Assert.True(rejected.Misnamed);
        Assert.True(rejected.IsError);
        Assert.False(Assert.Single(observer.Uses, u => u.Name == "mcp__aitask__lookup_code").Misnamed);
        Assert.Contains("lookup_code x1 (no prefix, rejected)", _h.Logger.All);
        Assert.Contains("by their bare name (lookup_code)", _h.Logger.All);
        Assert.Equal(1, _h.Service.Meter.Snapshot().ToolCalls);
    }

    [Fact]
    public void Qualifying_tool_names_leaves_longer_identifiers_paths_prefixed_names_and_plain_words_in_prose_alone()
    {
        const string prefix = "mcp__aitask__";
        var text = "Use `read_source` or read_source(path), not read_source_all, src/read_source.cs, read_source.md, mcp__aitask__read_source; " +
                   "`include` it, include in prose, `graph-get` and graph-get, include_archived.";

        var qualified = ClaudeCodeHints.QualifyToolNames(text, ["read_source", "include", "graph-get"], prefix);

        Assert.Equal(
            "Use `mcp__aitask__read_source` or mcp__aitask__read_source(path), not read_source_all, src/read_source.cs, read_source.md, mcp__aitask__read_source; " +
            "`mcp__aitask__include` it, include in prose, `mcp__aitask__graph-get` and mcp__aitask__graph-get, include_archived.",
            qualified);
        Assert.Equal(qualified, ClaudeCodeHints.QualifyToolNames(qualified, ["read_source", "include", "graph-get"], prefix));
    }

    [Fact]
    public void A_schema_without_type_is_listed_as_an_object_schema()
    {
        var bare = new ToolDefinition { Name = "bare", Description = "d", ParametersJsonSchema = """{"properties":{"q":{"type":"string"}}}""" };
        var server = new ClaudeCodeInProcessServer("aitask", [bare]);

        var schema = (JObject)Assert.Single(server.ListTools())["inputSchema"]!;

        Assert.Equal("object", schema["type"]!.Value<string>());
        Assert.NotNull(schema["properties"]!["q"]);
    }

    [Fact]
    public void A_failed_run_is_classified_by_stderr_and_the_lines_that_are_not_conversation()
    {
        var stdout = string.Join('\n',
            """{"type":"system","subtype":"init","tools":["mcp__aitask__network_probe"]}""",
            """{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","rateLimitType":"five_hour"}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","content":"// usage limit reached; HTTP 500, try again"}]}}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"429 too many requests in the file"}]}}""");

        var pertinent = ClaudeCodeErrors.PertinentOutput(stdout);

        Assert.Equal("", pertinent);
        Assert.Equal(ClaudeCodeErrorKind.Error, ClaudeCodeErrors.Classify("node crashed " + pertinent).Kind);
        Assert.Equal(ClaudeCodeErrorKind.Transient, ClaudeCodeErrors.Classify(ClaudeCodeErrors.PertinentOutput("API Error: 529 overloaded" + '\n' + stdout)).Kind);
    }
}
