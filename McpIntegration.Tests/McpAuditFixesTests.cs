using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using McpIntegration.Abstractions;
using McpIntegration.Configuration;
using McpIntegration.Extensions;
using McpIntegration.Providers;
using McpIntegration.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace McpIntegration.Tests;

/// <summary>Medio rows of the 2026-11-15 audit for <see cref="McpToolProvider"/>, the wrapper's content and the DI registration.</summary>
public sealed class McpAuditFixesTests
{
    private static readonly McpServerConfig Stdio = new() { Name = "fake", TransportType = McpTransportType.Stdio, Command = "unused" };

    /// <summary>A server: answers initialize (after <see cref="InitializeGate"/>), pages tools/list and answers tools/call with the configured result.</summary>
    private sealed class FakeServer : ITransport
    {
        private readonly Channel<JsonRpcMessage> _channel = Channel.CreateUnbounded<JsonRpcMessage>();

        public TaskCompletionSource InitializeGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The pages of tools/list; the cursor of page i is "page-i".</summary>
        public List<string[]> ToolPages { get; } = [];

        public CallToolResult ToolCallResult { get; set; } = new() { Content = [] };

        public string? SessionId => "s";

        public ChannelReader<JsonRpcMessage> MessageReader => _channel.Reader;

        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            if (message is not JsonRpcRequest request)
            {
                return;
            }

            // Like a server older than the 2026-07-28 revision: the client's server/discover probe gets MethodNotFound and
            // the client falls back to the initialize handshake (ModelContextProtocol 2.x).
            if (request.Method == RequestMethods.ServerDiscover)
            {
                _channel.Writer.TryWrite(new JsonRpcError
                {
                    Id = request.Id,
                    Error = new JsonRpcErrorDetail { Code = (int)McpErrorCode.MethodNotFound, Message = "Method not found" }
                });
                return;
            }

            JsonNode? result;
            if (request.Method == RequestMethods.Initialize)
            {
                await InitializeGate.Task;
                result = JsonSerializer.SerializeToNode(new InitializeResult
                {
                    ProtocolVersion = "2025-06-18",
                    Capabilities = new ServerCapabilities(),
                    ServerInfo = new Implementation { Name = "fake-server", Version = "1.0.0" }
                }, McpJsonUtilities.DefaultOptions);
            }
            else if (request.Method == RequestMethods.ToolsList)
            {
                string? cursor = request.Params?["cursor"]?.GetValue<string>();
                int page = cursor == null ? 0 : int.Parse(cursor["page-".Length..], System.Globalization.CultureInfo.InvariantCulture);
                result = JsonSerializer.SerializeToNode(new ListToolsResult
                {
                    Tools = [.. ToolPages[page].Select(n => new Tool { Name = n })],
                    NextCursor = page + 1 < ToolPages.Count ? $"page-{page + 1}" : null
                }, McpJsonUtilities.DefaultOptions);
            }
            else if (request.Method == RequestMethods.ToolsCall)
            {
                result = JsonSerializer.SerializeToNode(ToolCallResult, McpJsonUtilities.DefaultOptions);
            }
            else
            {
                result = JsonSerializer.SerializeToNode(new { }, McpJsonUtilities.DefaultOptions);
            }

            _channel.Writer.TryWrite(new JsonRpcResponse { Id = request.Id, Result = result! });
        }

        public ValueTask DisposeAsync()
        {
            _channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeClientTransport(FakeServer server, bool fail = false) : IClientTransport, IAsyncDisposable
    {
        public string Name => "fake";

        public int Connects { get; private set; }

        public bool Disposed { get; private set; }

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
        {
            Connects++;
            return fail ? Task.FromException<ITransport>(new IOException("the server is down")) : Task.FromResult<ITransport>(server);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static McpToolProvider Provider(Func<IClientTransport> transport)
        => new(Stdio, NullLogger<McpToolProvider>.Instance, transport);

    [Fact]
    public async Task Every_page_of_tools_list_is_registered()
    {
        FakeServer server = new();
        server.InitializeGate.SetResult();
        server.ToolPages.Add(["a", "b"]);
        server.ToolPages.Add(["c"]);
        await using McpToolProvider provider = Provider(() => new FakeClientTransport(server));
        await provider.ConnectAsync();

        IReadOnlyList<ITool> tools = await provider.GetToolsAsync();

        Assert.Equal(["a", "b", "c"], tools.Select(t => t.Name));
    }

    [Fact]
    public async Task A_second_connect_while_the_first_is_connecting_is_refused_instead_of_opening_a_second_session()
    {
        FakeServer server = new();
        server.ToolPages.Add([]);
        List<FakeClientTransport> transports = [];
        await using McpToolProvider provider = Provider(() =>
        {
            FakeClientTransport transport = new(server);
            transports.Add(transport);
            return transport;
        });

        Task first = provider.ConnectAsync();
        // Bounded: before the fix the second call joined the handshake (and waited for the gate) instead of being refused.
        InvalidOperationException second = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        server.InitializeGate.SetResult();
        await first;

        Assert.Contains("connecting", second.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(transports);
        Assert.True(provider.IsConnected);
    }

    [Fact]
    public async Task The_transport_is_released_when_connecting_fails_and_when_disconnecting()
    {
        FakeServer server = new();
        server.InitializeGate.SetResult();
        FakeClientTransport failing = new(server, fail: true);
        McpToolProvider broken = Provider(() => failing);

        await Assert.ThrowsAnyAsync<Exception>(() => broken.ConnectAsync());
        Assert.True(failing.Disposed);
        Assert.False(broken.IsConnected);

        FakeClientTransport working = new(server);
        McpToolProvider provider = Provider(() => working);
        await provider.ConnectAsync();
        Assert.False(working.Disposed);
        await provider.DisconnectAsync();
        Assert.True(working.Disposed);
    }

    [Theory]
    [InlineData(McpTransportType.Sse, HttpTransportMode.Sse)]
    [InlineData(McpTransportType.StreamableHttp, HttpTransportMode.AutoDetect)]
    public void Sse_and_streamable_http_configure_different_transport_modes(McpTransportType type, HttpTransportMode expected)
    {
        McpServerConfig config = new() { Name = "remote", TransportType = type, Url = "https://example.invalid/mcp" };

        Assert.Equal(expected, McpToolProvider.HttpOptions(config).TransportMode);
    }

    [Fact]
    public async Task Binary_content_reaches_the_model_as_a_description_not_as_base64()
    {
        string image = Convert.ToBase64String(new byte[3000]);
        FakeServer server = new();
        server.InitializeGate.SetResult();
        server.ToolCallResult = new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = "chart:" },
                new ImageContentBlock { Data = System.Text.Encoding.UTF8.GetBytes(image), MimeType = "image/png" },
                new EmbeddedResourceBlock { Resource = new BlobResourceContents { Uri = "file:///r.bin", MimeType = "application/octet-stream", Blob = System.Text.Encoding.UTF8.GetBytes(Convert.ToBase64String(new byte[10])) } },
                new EmbeddedResourceBlock { Resource = new TextResourceContents { Uri = "file:///r.txt", Text = "inline text" } },
            ]
        };
        McpClient client = await McpClient.CreateAsync(new FakeClientTransport(server));
        McpToolWrapper wrapper = new(new Tool { Name = "render" }, client, "fake");

        string text = await wrapper.ExecuteAsync("{}", new PipelineContext(), "step", NullLogger.Instance, CancellationToken.None);

        Assert.DoesNotContain(image[..100], text, StringComparison.Ordinal);
        Assert.Contains("chart:", text, StringComparison.Ordinal);
        Assert.Contains("[image omitted: image/png, 3000 bytes]", text, StringComparison.Ordinal);
        Assert.Contains("[resource file:///r.bin omitted: application/octet-stream, 10 bytes]", text, StringComparison.Ordinal);
        Assert.Contains("inline text", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_registered_server_is_reachable_by_name_and_the_unkeyed_one_is_the_first()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddMcpToolProvider("first", b => b.WithStdioTransport("cmd-a"));
        services.AddMcpToolProvider("second", b => b.WithStdioTransport("cmd-b"));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Equal("first", provider.GetRequiredKeyedService<IMcpToolProvider>("first").ServerName);
        Assert.Equal("second", provider.GetRequiredKeyedService<IMcpToolProvider>("second").ServerName);
        Assert.Equal("first", provider.GetRequiredService<IMcpToolProvider>().ServerName);
        Assert.Equal(["first", "second"], provider.GetKeyedServices<IMcpToolProvider>(KeyedService.AnyKey).Select(p => p.ServerName).Order());
    }
}
