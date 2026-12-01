using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// The parser and the stream monitor over output RECORDED from the real Claude Code 2.1.319 (three small calls on
/// 2026-11-06, sanitized: no paths of the user, no signatures, no credential expiry). They pin the shapes the fake imitates.
/// </summary>
public sealed class RealFixtureTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static ClaudeCodeStreamMonitor Feed(ClaudeCodeSettings settings, string fixture)
    {
        var monitor = new ClaudeCodeStreamMonitor(settings);
        foreach (var line in Fixture(fixture).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (monitor.OnLine(line))
                break;
        }

        return monitor;
    }

    private static ClaudeCodeSettings WithGraph(int maxTurns = 10, double stop = 0.95) => new()
    {
        MaxTurns = maxTurns,
        QuotaStopUtilization = stop,
        McpServers = new Dictionary<string, ClaudeCodeMcpServer> { ["graph"] = new() { Command = "graph.exe" } }
    };

    [Fact]
    public void The_json_result_of_a_minimal_call_parses()
    {
        var reply = ClaudeCodeReply.Parse(Fixture("real-2.1.319-result-call1.json"));

        Assert.Equal("OK", reply.Text);
        Assert.False(reply.IsError);
        Assert.Equal("success", reply.Subtype);
        Assert.Equal(1, reply.NumTurns);
        Assert.Equal(0.003212m, reply.CostUsd);
        // 2 new tokens + 792 written to the cache: the whole fixed overhead of a call without tools under --safe-mode.
        Assert.Equal(new ClaudeCodeUsage(2, 792, 0, 4), reply.Usage);
        Assert.Equal(794, reply.Usage.Prompt);
        Assert.Equal("claude-sonnet-5-5", reply.Model);
        Assert.Equal(1_000_000, reply.ContextWindow);
        Assert.Null(reply.ApiErrorStatus);
        Assert.Equal("end_turn", reply.StopReason);
    }

    [Fact]
    public void The_stream_of_a_call_with_mcp_tools_and_denied_writes_is_read_end_to_end()
    {
        var monitor = Feed(WithGraph(), "real-2.1.319-stream-call3.jsonl");

        Assert.Equal(StreamAbort.None, monitor.Abort);
        Assert.Equal([("graph", "connected")], monitor.McpServers);
        // Two model round trips (one message with six tool calls, then the answer), although the stream prints a line per content block.
        Assert.Equal(2, monitor.AssistantMessages);
        Assert.Equal(6, monitor.ToolCallCount);
        Assert.Equal(4, monitor.ToolCalls["Write"]);
        Assert.Equal(1, monitor.ToolCalls["Read"]);
        Assert.Equal(1, monitor.ToolCalls["mcp__graph__graph_health"]);
        Assert.Equal(4, monitor.PermissionDenials);
        var limit = monitor.RateLimit!;
        Assert.Equal("allowed_warning", limit.Status);
        Assert.Equal(0.86, limit.Utilization, 3);
        Assert.Equal("seven_day", limit.WindowType);

        var reply = ClaudeCodeReply.Parse(monitor.ResultLine!);
        Assert.StartsWith("graph_health succeeded", reply.Text);
        Assert.Equal(new ClaudeCodeUsage(4, 12850, 10848, 585), reply.Usage);
        Assert.Equal("claude-haiku-5-5", reply.Model);
        Assert.Equal(4, reply.PermissionDenials);
        Assert.Equal(0.00297138m, reply.CostUsd);
    }

    [Fact]
    public void Real_call_where_the_mcp_server_did_not_load_is_stopped_at_init()
    {
        // This is what --safe-mode does to --mcp-config: init lists no servers. The call burned a model turn in the real run; the monitor stops it before.
        var monitor = Feed(WithGraph(), "real-2.1.319-stream-call2.jsonl");

        Assert.Equal(StreamAbort.McpUnavailable, monitor.Abort);
        Assert.Contains("graph (not listed)", monitor.AbortDetail);
        Assert.Equal(0, monitor.AssistantMessages);
    }

    [Fact]
    public void The_turn_limit_counts_model_round_trips_not_stream_lines()
    {
        var within = Feed(WithGraph(maxTurns: 2), "real-2.1.319-stream-call3.jsonl");
        var over = Feed(WithGraph(maxTurns: 1), "real-2.1.319-stream-call3.jsonl");

        Assert.Equal(StreamAbort.None, within.Abort);
        Assert.Equal(StreamAbort.MaxTurns, over.Abort);
        Assert.Contains("over the limit of 1", over.AbortDetail);
    }

    [Fact]
    public void The_utilization_stop_fires_on_the_real_event_when_the_threshold_is_below_it()
    {
        var protecting = Feed(WithGraph(stop: 0.80), "real-2.1.319-stream-call3.jsonl");

        Assert.Equal(StreamAbort.QuotaStop, protecting.Abort);
        Assert.Contains("86%", protecting.AbortDetail);
    }

    [Fact]
    public void The_utilization_of_the_fullest_window_wins()
    {
        var monitor = new ClaudeCodeStreamMonitor(new ClaudeCodeSettings { QuotaStopUtilization = 0 });
        monitor.OnLine("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","utilization":0.1,"unifiedWindows":{"five_hour":{"utilization":0.63,"resetsAt":1794003600,"status":"allowed"},"seven_day":{"utilization":0.30,"resetsAt":1794067200}}}}""");

        Assert.Equal("five_hour", monitor.RateLimit!.WindowType);
        Assert.Equal(0.63, monitor.RateLimit.Utilization, 3);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1794003600), monitor.RateLimit.ResetsAt);
    }

    [Theory]
    [InlineData("Claude AI usage limit reached|1794067200", "QuotaExhausted", false)]
    [InlineData("You've hit your limit · resets 3pm", "QuotaExhausted", false)]
    [InlineData("Credit balance is too low", "QuotaExhausted", false)]
    [InlineData("Invalid API key · Please run /login", "AuthRequired", false)]
    [InlineData("API Error: 529 Overloaded", "Transient", true)]
    [InlineData("socket hang up", "Transient", true)]
    [InlineData("something odd happened", "Error", false)]
    public void Error_text_is_classified(string text, string kind, bool retriable)
    {
        var (found, canRetry) = ClaudeCodeErrors.Classify(text);

        Assert.Equal(kind, found.ToString());
        Assert.Equal(retriable, canRetry);
    }

    [Fact]
    public void An_api_status_classifies_when_the_text_does_not()
    {
        Assert.Equal((ClaudeCodeErrorKind.Transient, true), ClaudeCodeErrors.Classify("x", "success", 529));
        Assert.Equal((ClaudeCodeErrorKind.AuthRequired, false), ClaudeCodeErrors.Classify("x", "success", 401));
        Assert.Equal((ClaudeCodeErrorKind.MaxTurns, false), ClaudeCodeErrors.Classify("", "error_max_turns"));
    }

    [Fact]
    public void Output_without_a_result_object_is_an_error_that_shows_how_it_starts()
    {
        var ex = Assert.Throws<FormatException>(() => ClaudeCodeReply.Parse("Segmentation fault"));

        Assert.Contains("Segmentation fault", ex.Message);
        Assert.Throws<FormatException>(() => ClaudeCodeReply.Parse(""));
    }

    [Fact]
    public void An_array_of_messages_is_accepted_and_its_result_used()
    {
        var reply = ClaudeCodeReply.Parse("""[{"type":"system"},{"type":"result","subtype":"success","is_error":false,"result":"hola","usage":{"input_tokens":1,"output_tokens":2}}]""");

        Assert.Equal("hola", reply.Text);
        Assert.Equal(new ClaudeCodeUsage(1, 0, 0, 2), reply.Usage);
        Assert.IsType<JObject>(reply.Raw);
    }

    [Fact]
    public void Usage_falls_back_to_the_per_model_figures_when_the_top_level_has_none()
    {
        var reply = ClaudeCodeReply.Parse("""{"type":"result","result":"x","modelUsage":{"claude-a":{"inputTokens":1,"outputTokens":10,"cacheReadInputTokens":5,"cacheCreationInputTokens":2,"contextWindow":200000},"claude-b":{"inputTokens":3,"outputTokens":1}}}""");

        Assert.Equal(new ClaudeCodeUsage(4, 2, 5, 11), reply.Usage);
        Assert.Equal("claude-a", reply.Model); // the one that produced most output
        Assert.Equal(200000, reply.ContextWindow);
    }
}
