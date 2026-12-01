using AITaskAgent.ClaudeCode.Mcp;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>The stdio MCP server that exposes read-only framework tools to Claude Code: lifecycle, listing, calls, errors, limits.</summary>
public sealed class ToolMcpServerTests
{
    private sealed class FakeTool(string name, bool readOnly, Func<string, Task<string>> run) : ITool
    {
        public string Name => name;

        public string Description => $"tool {name}";

        public bool IsReadOnly => readOnly;

        public ToolDefinition GetDefinition() => new()
        {
            Name = name,
            Description = Description,
            ParametersJsonSchema = """{"type":"object","properties":{"q":{"type":"string"}},"required":["q"]}"""
        };

        public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken) =>
            run(argumentsJson);
    }

    private static ToolMcpServer Server(bool allowWrite = false, int maxChars = 120_000) => new(
        "graph",
        [
            new FakeTool("echo", true, args => Task.FromResult("eco: " + args)),
            new FakeTool("boom", true, _ => throw new InvalidOperationException("la base de datos no responde")),
            new FakeTool("big", true, _ => Task.FromResult(new string('x', 5_000))),
            new FakeTool("write_file", false, _ => Task.FromResult("escrito"))
        ],
        () => new LlmPipelineContext(),
        allowWriteTools: allowWrite,
        maxResultChars: maxChars);

    private static async Task<Dictionary<string, JObject>> RunAsync(ToolMcpServer server, params string[] lines)
    {
        var input = new StringReader(string.Join("\n", lines) + "\n");
        var output = new StringWriter();
        await server.RunAsync(input, output);
        return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JObject.Parse(l))
            .ToDictionary(o => o["id"]!.Type == JTokenType.Null ? "null" : o["id"]!.ToString());
    }

    [Fact]
    public async Task The_handshake_negotiates_the_protocol_version_and_announces_tools()
    {
        var replies = await RunAsync(Server(),
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"claude","version":"2"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"1999-01-01"}}""",
            """{"jsonrpc":"2.0","id":3,"method":"ping"}""");

        Assert.Equal("2025-03-26", replies["1"]["result"]!["protocolVersion"]!.Value<string>());
        Assert.NotNull(replies["1"]["result"]!["capabilities"]!["tools"]);
        Assert.Equal("graph", replies["1"]["result"]!["serverInfo"]!["name"]!.Value<string>());
        Assert.Equal(ToolMcpServer.LatestProtocolVersion, replies["2"]["result"]!["protocolVersion"]!.Value<string>());
        Assert.Empty(replies["3"]["result"]!.Children());
        Assert.Equal(3, replies.Count); // the notification got no reply
    }

    [Fact]
    public async Task Only_read_only_tools_are_listed_with_their_schema()
    {
        var replies = await RunAsync(Server(), """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");

        var tools = replies["1"]["result"]!["tools"]!.Select(t => t["name"]!.Value<string>()).ToList();
        Assert.Equal(["big", "boom", "echo"], tools);
        var echo = replies["1"]["result"]!["tools"]!.First(t => t["name"]!.Value<string>() == "echo");
        Assert.Equal("object", echo["inputSchema"]!["type"]!.Value<string>());
        Assert.Equal("q", echo["inputSchema"]!["required"]![0]!.Value<string>());
    }

    [Fact]
    public async Task A_host_can_allow_write_tools_explicitly()
    {
        var replies = await RunAsync(Server(allowWrite: true), """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");

        Assert.Contains("write_file", replies["1"]["result"]!["tools"]!.Select(t => t["name"]!.Value<string>()));
    }

    [Fact]
    public async Task A_call_runs_the_tool_and_returns_text_content()
    {
        var replies = await RunAsync(Server(), """{"jsonrpc":"2.0","id":"abc","method":"tools/call","params":{"name":"echo","arguments":{"q":"ñandú \"x\""}}}""");

        var result = replies["abc"]["result"]!;
        Assert.False(result["isError"]!.Value<bool>());
        Assert.Equal("text", result["content"]![0]!["type"]!.Value<string>());
        Assert.Equal("eco: {\"q\":\"ñandú \\\"x\\\"\"}", result["content"]![0]!["text"]!.Value<string>());
    }

    [Fact]
    public async Task A_failing_tool_is_an_answer_for_the_model_not_a_protocol_error()
    {
        var replies = await RunAsync(Server(), """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"boom","arguments":{}}}""");

        Assert.Null(replies["1"]["error"]);
        Assert.True(replies["1"]["result"]!["isError"]!.Value<bool>());
        Assert.Contains("la base de datos no responde", replies["1"]["result"]!["content"]![0]!["text"]!.Value<string>());
    }

    [Fact]
    public async Task Unknown_tools_unknown_methods_and_broken_lines_get_json_rpc_errors()
    {
        var replies = await RunAsync(Server(),
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"write_file","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":2,"method":"sampling/createMessage"}""",
            "this is not json");

        Assert.Equal(-32602, replies["1"]["error"]!["code"]!.Value<int>()); // a write tool is not served, so it is unknown
        Assert.Equal(-32601, replies["2"]["error"]!["code"]!.Value<int>());
        Assert.Equal(-32700, replies["null"]["error"]!["code"]!.Value<int>());
    }

    [Fact]
    public async Task A_large_result_is_cut_with_a_notice()
    {
        var replies = await RunAsync(Server(maxChars: 1_000), """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"big","arguments":{}}}""");

        var text = replies["1"]["result"]!["content"]![0]!["text"]!.Value<string>()!;
        Assert.True(text.Length < 1_200);
        Assert.Contains("truncated: 4000 more characters", text);
    }

    [Fact]
    public async Task Concurrent_requests_all_get_their_reply_and_the_server_ends_at_end_of_input()
    {
        var lines = Enumerable.Range(1, 20).Select(i =>
            "{\"jsonrpc\":\"2.0\",\"id\":" + i + ",\"method\":\"tools/call\",\"params\":{\"name\":\"echo\",\"arguments\":{\"q\":\"" + i + "\"}}}").ToArray();

        var replies = await RunAsync(Server(), lines);

        Assert.Equal(20, replies.Count);
        for (var i = 1; i <= 20; i++)
            Assert.Contains($"\"q\":\"{i}\"", replies[i.ToString()]["result"]!["content"]![0]!["text"]!.Value<string>());
    }
}
