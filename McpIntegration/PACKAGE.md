# AITaskAgent.Extensions.Llm.Mcp

Model Context Protocol client for AITaskAgent: connects to MCP servers over stdio, Streamable HTTP or SSE and exposes each
tool they offer as an `ITool`, so an LLM step can call it like a local tool. Built on the official MCP C# SDK
(`ModelContextProtocol.Core`, the client without the hosting extensions).

## Install

```shell
dotnet add package AITaskAgent.Extensions.Llm.Mcp --prerelease
```

It depends on `AITaskAgent.Extensions.Llm` and `ModelContextProtocol.Core` 2.5.0 (which brings
`Microsoft.Extensions.Logging.Abstractions` and `DependencyInjection.Abstractions` 11.0.1).

## Minimal example

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Tools.Abstractions;
using McpIntegration.Abstractions;
using McpIntegration.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddAITaskAgent();
builder.Services.AddMcpToolProvider("everything", b => b
    .WithStdioTransport("npx", "-y", "@modelcontextprotocol/server-everything"));
// A remote server: b.WithUrl("https://mcp.example.com/mcp").WithHeader("Authorization", "Bearer <token>")

var host = builder.Build();
host.Services.UseAITaskAgent();

// MCP tools exist only after connecting: connect, then add them to the tool registry the steps read.
await using var mcp = host.Services.GetRequiredKeyedService<IMcpToolProvider>("everything");
await mcp.ConnectAsync();
int count = await host.Services.GetRequiredService<ITools>().RegisterMcpToolsAsync(mcp);
```

`Host` comes from `Microsoft.Extensions.Hosting`, which this package does not bring: add that package, or use your own
host with an `IConfiguration` and logging registered. Build the steps that use those tools after registering them. Each `GetRequiredKeyedService` call creates a new,
unconnected provider: resolve it once and keep it while its tools are in use.

## Documentation

- [MCP](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/mcp.md)
- [Tools](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/tools.md)

License: MIT.
