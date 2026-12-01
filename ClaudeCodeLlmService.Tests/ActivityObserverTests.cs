namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>The live activity observer, fed with the stream RECORDED from the real Claude Code 2.1.319.</summary>
public sealed class ActivityObserverTests
{
    private sealed class Recorder : IClaudeCodeActivityObserver
    {
        public List<ClaudeCodeToolUse> Uses { get; } = [];
        public List<ClaudeCodeToolResult> Results { get; } = [];
        public int Texts { get; private set; }

        public void OnToolUse(ClaudeCodeToolUse use) => Uses.Add(use);

        public void OnToolResult(ClaudeCodeToolResult result) => Results.Add(result);

        public void OnAssistantText(string text, bool isThinking, string? parentToolUseId) => Texts++;
    }

    private sealed class Thrower : IClaudeCodeActivityObserver
    {
        public int Calls { get; private set; }

        public void OnToolUse(ClaudeCodeToolUse use)
        {
            Calls++;
            throw new InvalidOperationException("boom");
        }

        public void OnToolResult(ClaudeCodeToolResult result) => Calls++;
    }

    private static ClaudeCodeStreamMonitor Feed(IClaudeCodeActivityObserver observer)
    {
        // No MCP servers in the settings, so the recorded init (which lists none) does not stop the call.
        var monitor = new ClaudeCodeStreamMonitor(new ClaudeCodeSettings { QuotaStopUtilization = 0 }, observer);
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "real-2.1.319-stream-call2.jsonl");
        foreach (var line in File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            monitor.OnLine(line);
        return monitor;
    }

    [Fact]
    public void Each_tool_call_of_the_real_stream_is_paired_with_its_result_once()
    {
        var recorder = new Recorder();
        var monitor = Feed(recorder);

        Assert.Equal(["mcp__graph__graph_health", "Read"], recorder.Uses.Select(u => u.Name));
        Assert.Equal(recorder.Uses.Select(u => u.Id).Distinct().Count(), recorder.Uses.Count);
        Assert.Equal(2, monitor.ToolCallCount);

        Assert.Equal(recorder.Uses.Select(u => u.Id), recorder.Results.Select(r => r.ToolUseId));
        var failed = recorder.Results[0];
        Assert.Equal("mcp__graph__graph_health", failed.Name);
        Assert.True(failed.IsError);
        Assert.Contains("No such tool available", failed.Content);
        var read = recorder.Results[1];
        Assert.Equal("Read", read.Name);
        Assert.False(read.IsError);
        Assert.Contains("HELLO-FROM-ADDDIR-7421", read.Content);
        Assert.Contains("file_path", read.InputJson);
        Assert.Null(read.ParentToolUseId);
        Assert.True(recorder.Texts > 0);
    }

    [Fact]
    public void An_observer_that_throws_does_not_break_the_call_and_is_dropped()
    {
        var thrower = new Thrower();
        var monitor = Feed(thrower);

        Assert.Equal(StreamAbort.None, monitor.Abort);
        Assert.Equal("InvalidOperationException: boom", monitor.ObserverFailure);
        Assert.Equal(1, thrower.Calls);
        Assert.Equal(2, monitor.ToolCallCount);
        Assert.NotNull(monitor.ResultLine);
    }
}
