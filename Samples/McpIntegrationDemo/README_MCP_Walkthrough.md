# McpIntegrationDemo

Console sample that connects to an MCP server, registers its tools in the framework's tool registry and has two LLM
providers call one of them. The library itself is documented in [MCP integration](../../docs/guides/mcp.md); this
page only describes the sample.

## What it does

`Program.cs`:

1. Loads `appsettings.json`, expanding `${VARIABLE}` placeholders with its own regular expression before building the
   configuration (the framework would expand them under `AITaskAgent:LlmProviders` by itself; the sample predates
   that).
2. Registers `OpenAILlmService` and `GeminiLlmService` as `ILlmService`, calls `AddAITaskAgent()`, and maps the
   `McpServer` section by hand onto `AddMcpToolProvider` (name, transport, URL, timeout and headers). The library does
   not bind that section itself.
3. Resolves the unkeyed `IMcpToolProvider` (with a single server it is that server), connects it, and calls
   `ITools.RegisterMcpToolsAsync(provider)`, which puts the server's tools into `AvailableTools.Instance`.
4. For each role, `openrouter-role` and then `gemini-role`, sends one request asking the model to add
   `[10, 20, 30, 40, 50]` with `calculate_sum`, runs the tool call the model returns against the MCP server, adds the
   result to the conversation and sends a follow-up request. It calls `ILlmService.InvokeAsync` directly; it does not
   use an LLM step or a pipeline.

The shipped configuration points at a public test server, `https://test.kukapay.com/api/mcp`, with
`TransportType: StreamableHttp` (which, in the library, tries Streamable HTTP and falls back to SSE).

## Configuration

`appsettings.json`:

```json
"McpServer": {
  "Name": "KukapayTestServer",
  "TransportType": "StreamableHttp",
  "Url": "https://test.kukapay.com/api/mcp",
  "TimeoutSeconds": 30,
  "Headers": {
    "Authorization": "Bearer sample-token",
    "X-Custom-Header": "custom-value"
  }
}
```

The `AITaskAgent:LlmProviders` section defines the `OpenRouter` provider (`ServiceType: openai`) and the `Gemini`
provider, and the two roles. Set `OPENROUTER_API_KEY` and `GEMINI_API_KEY` before running.

## Run

```bash
dotnet run --project Samples/McpIntegrationDemo
```

## How registration works

`AddMcpToolProvider(name, configure)` adds an `McpExtension`. For each server it registers a **keyed** transient
`IMcpToolProvider` under the server's name, plus an **unkeyed** one with `TryAddTransient`, which therefore stays the
**first** server registered. With several servers, resolve them by name:

```csharp
services.AddMcpToolProvider("local", b => b.WithStdioTransport("npx", "-y", "@modelcontextprotocol/server-everything"));
services.AddMcpToolProvider("remote", b => b.WithUrl("https://mcp.example.com/mcp").WithHeader("Authorization", "Bearer <token>"));

await using var remote = sp.GetRequiredKeyedService<IMcpToolProvider>("remote");
await remote.ConnectAsync();                       // RegisterMcpToolsAsync throws if the provider is not connected
int count = await sp.GetRequiredService<ITools>().RegisterMcpToolsAsync(remote);
```

Every resolution creates a new, unconnected provider, and the registered tools stop working once their provider is
disconnected or disposed: keep the instance you connected for as long as you use its tools.

## Notes

- MCP tool names carry no server prefix: a tool with the same name as another registered tool replaces it in
  `AvailableTools`.
- `McpToolWrapper` emits `ToolStartedEvent`/`ToolCompletedEvent` itself. The `Tool.<name>` span and the tool metrics
  come from `ToolInvoker`, which an LLM step's tool loop uses for every `ITool`; this sample calls `ITool.ExecuteAsync`
  directly, so its tool calls get neither.
- SDK: `ModelContextProtocol.Core` `2.5.0` (client only).

## See also

- [MCP integration](../../docs/guides/mcp.md)
- [Tools](../../docs/guides/tools.md)
