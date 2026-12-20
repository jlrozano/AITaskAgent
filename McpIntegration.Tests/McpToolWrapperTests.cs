using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AITaskAgent.Core.Models;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using McpIntegration.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace McpIntegration.Tests;

/// <summary>
/// McpToolWrapper.ExecuteAsync used to read only CallToolResult.Content and ignore IsError,
/// so an MCP server reporting a tool-level failure was still emitted as
/// ToolCompletedEvent { Success = true }. These tests drive the wrapper against a fake
/// ITransport that answers the MCP handshake and a scripted tools/call response, so the
/// assertions exercise the real McpClient wire path rather than a hand-built CallToolResult.
/// </summary>
public class McpToolWrapperTests
{
    /// <summary>
    /// Minimal MCP client transport: answers "initialize" so McpClient.CreateAsync completes,
    /// and answers "tools/call" with whatever CallToolResult the test configured. Every other
    /// request (e.g. tools/list) gets an empty object result, which is enough because the
    /// wrapper is constructed directly with a <see cref="Tool"/> rather than discovered via
    /// ListToolsAsync.
    /// </summary>
    private sealed class FakeMcpTransport : ITransport
    {
        private readonly Channel<JsonRpcMessage> _channel = Channel.CreateUnbounded<JsonRpcMessage>();

        public CallToolResult ToolCallResult { get; set; } = new() { Content = [] };

        /// <summary>When true, tools/call is never answered, like a stdio server stuck in a tool.</summary>
        public bool HangToolCalls { get; set; }

        public int ToolCallCount { get; private set; }

        public JsonNode? LastToolCallArguments { get; private set; }

        public string? SessionId => "test-session";

        public ChannelReader<JsonRpcMessage> MessageReader => _channel.Reader;

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            if (message is JsonRpcRequest request)
            {
                // Like a server older than the 2026-07-28 revision: the client's server/discover probe gets MethodNotFound and
                // the client falls back to the initialize handshake (ModelContextProtocol 2.x).
                if (request.Method == RequestMethods.ServerDiscover)
                {
                    _channel.Writer.TryWrite(new JsonRpcError
                    {
                        Id = request.Id,
                        Error = new JsonRpcErrorDetail { Code = (int)McpErrorCode.MethodNotFound, Message = "Method not found" }
                    });
                    return Task.CompletedTask;
                }

                if (request.Method == RequestMethods.ToolsCall)
                {
                    ToolCallCount++;
                    LastToolCallArguments = request.Params?["arguments"]?.DeepClone();
                    if (HangToolCalls)
                    {
                        return Task.CompletedTask;
                    }
                }

                JsonNode? result = request.Method switch
                {
                    RequestMethods.Initialize => JsonSerializer.SerializeToNode(new InitializeResult
                    {
                        ProtocolVersion = "2025-06-18",
                        Capabilities = new ServerCapabilities(),
                        ServerInfo = new Implementation { Name = "fake-server", Version = "1.0.0" }
                    }, McpJsonUtilities.DefaultOptions),
                    RequestMethods.ToolsCall => JsonSerializer.SerializeToNode(ToolCallResult, McpJsonUtilities.DefaultOptions),
                    _ => JsonSerializer.SerializeToNode(new { }, McpJsonUtilities.DefaultOptions)
                };

                _channel.Writer.TryWrite(new JsonRpcResponse { Id = request.Id, Result = result! });
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeClientTransport(FakeMcpTransport transport) : IClientTransport
    {
        public string Name => "fake";

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<ITransport>(transport);
    }

    /// <summary>
    /// Captures every event sent through the PipelineContext so tests can assert on the
    /// ToolCompletedEvent the wrapper emits.
    /// </summary>
    private sealed class RecordingEventChannel : IEventChannel
    {
        public List<IProgressEvent> Events { get; } = [];

        public Task SendAsync<TEvent>(TEvent progressEvent, CancellationToken cancellationToken = default)
            where TEvent : IProgressEvent
        {
            Events.Add(progressEvent);
            return Task.CompletedTask;
        }

        public IDisposable Subscribe(Func<IProgressEvent, CancellationToken, Task> handler, string? correlationId = null) =>
            throw new NotSupportedException("Not used by these tests.");

        public IEventSubscription CreateSubscription(int capacity = 100, string? correlationId = null) =>
            throw new NotSupportedException("Not used by these tests.");
    }

    private static async Task<McpClient> CreateClientAsync(FakeMcpTransport transport) =>
        await McpClient.CreateAsync(new FakeClientTransport(transport));

    [Fact]
    public async Task ExecuteAsync_throws_and_reports_failure_when_the_mcp_result_has_IsError_true()
    {
        var transport = new FakeMcpTransport
        {
            ToolCallResult = new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = "boom: the downstream call failed" }]
            }
        };
        var client = await CreateClientAsync(transport);
        var wrapper = new McpToolWrapper(new Tool { Name = "failing_tool" }, client, "test-server");
        var eventChannel = new RecordingEventChannel();
        var context = new PipelineContext(eventChannel);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => wrapper.ExecuteAsync(
            "{}", context, "step", NullLogger.Instance, CancellationToken.None));

        Assert.Contains("boom: the downstream call failed", ex.Message);

        var completed = Assert.Single(eventChannel.Events.OfType<ToolCompletedEvent>());
        Assert.False(completed.Success);
        Assert.Equal("boom: the downstream call failed", completed.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteAsync_reports_success_when_the_mcp_result_has_no_error()
    {
        var transport = new FakeMcpTransport
        {
            ToolCallResult = new CallToolResult
            {
                IsError = false,
                Content = [new TextContentBlock { Text = "all good" }]
            }
        };
        var client = await CreateClientAsync(transport);
        var wrapper = new McpToolWrapper(new Tool { Name = "ok_tool" }, client, "test-server");
        var eventChannel = new RecordingEventChannel();
        var context = new PipelineContext(eventChannel);

        var result = await wrapper.ExecuteAsync("{}", context, "step", NullLogger.Instance, CancellationToken.None);

        Assert.Equal("all good", result);

        var completed = Assert.Single(eventChannel.Events.OfType<ToolCompletedEvent>());
        Assert.True(completed.Success);
        Assert.Null(completed.ErrorMessage);
    }

    [Theory]
    [InlineData("{\"city\": \"Madr")]
    [InlineData("[1,2]")]
    [InlineData("\"texto\"")]
    [InlineData("42")]
    public async Task ExecuteAsync_fails_without_calling_the_tool_when_the_arguments_are_not_a_json_object(string arguments)
    {
        var transport = new FakeMcpTransport
        {
            ToolCallResult = new CallToolResult { Content = [new TextContentBlock { Text = "ran with defaults" }] }
        };
        var client = await CreateClientAsync(transport);
        var wrapper = new McpToolWrapper(new Tool { Name = "some_tool" }, client, "test-server");
        var eventChannel = new RecordingEventChannel();
        var context = new PipelineContext(eventChannel);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => wrapper.ExecuteAsync(
            arguments, context, "step", NullLogger.Instance, CancellationToken.None));

        Assert.Contains("Invalid arguments", ex.Message);
        Assert.Equal(0, transport.ToolCallCount);

        var completed = Assert.Single(eventChannel.Events.OfType<ToolCompletedEvent>());
        Assert.False(completed.Success);
        Assert.Contains("Invalid arguments", completed.ErrorMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task ExecuteAsync_treats_missing_arguments_as_an_empty_object(string? arguments)
    {
        var transport = new FakeMcpTransport
        {
            ToolCallResult = new CallToolResult { Content = [new TextContentBlock { Text = "ok" }] }
        };
        var client = await CreateClientAsync(transport);
        var wrapper = new McpToolWrapper(new Tool { Name = "no_params_tool" }, client, "test-server");
        var context = new PipelineContext(new RecordingEventChannel());

        var result = await wrapper.ExecuteAsync(arguments!, context, "step", NullLogger.Instance, CancellationToken.None);

        Assert.Equal("ok", result);
        Assert.Equal(1, transport.ToolCallCount);
        Assert.True(transport.LastToolCallArguments is null || transport.LastToolCallArguments is JsonObject { Count: 0 });
    }

    /// <summary>
    /// McpServerConfig.TimeoutSeconds was only the HttpClient.Timeout of the HTTP transports, so a call to a stdio
    /// server stuck in a tool waited for the step's timeout. The wrapper now bounds each call with
    /// <see cref="McpToolWrapper.CallTimeout"/> and reports the expiry as a tool error naming the tool and the limit.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_ends_a_call_that_exceeds_its_limit_as_a_tool_error_naming_the_tool_and_the_limit()
    {
        var transport = new FakeMcpTransport { HangToolCalls = true };
        var client = await CreateClientAsync(transport);
        var wrapper = new McpToolWrapper(new Tool { Name = "slow_tool" }, client, "test-server")
        {
            CallTimeout = TimeSpan.FromMilliseconds(200)
        };
        var eventChannel = new RecordingEventChannel();
        var context = new PipelineContext(eventChannel);

        var call = wrapper.ExecuteAsync("{}", context, "step", NullLogger.Instance, CancellationToken.None);
        var finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(call, finished);
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => call);
        Assert.Contains("'slow_tool'", ex.Message);
        Assert.Contains("'test-server'", ex.Message);
        Assert.Contains("0.2 s", ex.Message);
        Assert.Equal(1, transport.ToolCallCount);

        var completed = Assert.Single(eventChannel.Events.OfType<ToolCompletedEvent>());
        Assert.False(completed.Success);
        Assert.Equal(ex.Message, completed.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteAsync_propagates_the_callers_cancellation_as_cancellation_and_not_as_a_timeout()
    {
        var transport = new FakeMcpTransport { HangToolCalls = true };
        var client = await CreateClientAsync(transport);
        var wrapper = new McpToolWrapper(new Tool { Name = "slow_tool" }, client, "test-server")
        {
            CallTimeout = TimeSpan.FromSeconds(30)
        };
        var context = new PipelineContext(new RecordingEventChannel());
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wrapper.ExecuteAsync(
            "{}", context, "step", NullLogger.Instance, caller.Token));
    }
}
