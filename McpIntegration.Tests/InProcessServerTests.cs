using System.IO.Pipelines;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using McpIntegration.Configuration;
using McpIntegration.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpIntegration.Tests;

/// <summary>
/// The provider and the wrapper against a real server of the SDK, run in the same process over two in-memory pipes (no
/// network, no child process): the handshake the SDK negotiates, tools/list and tools/call end to end. The fakes of the
/// other tests answer by hand and only cover what each of them scripts.
/// </summary>
public sealed class InProcessServerTests
{
    [Fact]
    public async Task The_tools_of_a_real_sdk_server_are_listed_and_called_through_the_provider()
    {
        Pipe clientToServer = new();
        Pipe serverToClient = new();
        McpServerOptions options = new()
        {
            ServerInfo = new Implementation { Name = "in-process", Version = "1.0.0" },
            ToolCollection = [McpServerTool.Create((string text) => text.ToUpperInvariant(), new() { Name = "upper", Description = "Upper-cases a text." })]
        };
        await using McpServer server = McpServer.Create(
            new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()), options);
        using CancellationTokenSource stop = new();
        Task running = server.RunAsync(stop.Token);

        McpServerConfig config = new() { Name = "in-process", TransportType = McpTransportType.Stdio, Command = "unused" };
        await using McpToolProvider provider = new(config, NullLogger<McpToolProvider>.Instance,
            () => new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()));
        await provider.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(30));

        IReadOnlyList<ITool> tools = await provider.GetToolsAsync();
        ITool upper = Assert.Single(tools);
        string result = await upper.ExecuteAsync("""{"text":"hola"}""", new PipelineContext(), "step", NullLogger.Instance);

        Assert.Equal("upper", upper.Name);
        Assert.Equal("Upper-cases a text.", upper.Description);
        Assert.Contains("\"text\"", upper.GetDefinition().ParametersJsonSchema, StringComparison.Ordinal);
        Assert.Equal("HOLA", result);

        await provider.DisconnectAsync();
        await stop.CancelAsync();
        await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(5)));
    }
}
