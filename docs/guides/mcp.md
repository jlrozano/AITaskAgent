# MCP Integration

`McpIntegration` (package `AITaskAgent.Extensions.Llm.Mcp`, project `McpIntegration/McpIntegration.csproj`, namespaces
`McpIntegration.*`) connects to servers
that speak the [Model Context Protocol](https://modelcontextprotocol.io) and exposes each tool they offer as an
`ITool`, so an LLM step can call it like a local tool. It is built on the official MCP C# SDK, client
package only (`ModelContextProtocol.Core` `2.5.0`, without the hosting and DI extensions of `ModelContextProtocol`).

Use it when the tools you need already exist as an MCP server (a local process started over stdio, or a remote HTTP
endpoint). For tools you write yourself in .NET, derive from `LlmTool` instead (see [Tools](tools.md)): you get
the `LlmTool` hooks, which MCP tools do not have (spans and metrics come from the step's tool loop for both).

## Configuring a server

A server is described by `McpServerConfig` (`McpIntegration.Configuration`):

| Property | Default | Meaning |
|---|---|---|
| `Name` | required | Name of the server; also the key of its keyed DI registration. |
| `TransportType` | required (`StreamableHttp` in the builder) | `Stdio`, `StreamableHttp` or `Sse`. |
| `Url` | — | Endpoint for `StreamableHttp` and `Sse`; required for them. |
| `Command`, `Arguments` | — | Process to start for `Stdio`; `Command` is required for it. |
| `WorkingDirectory`, `EnvironmentVariables` | — | Working directory and environment of the stdio process. |
| `Headers` | — | HTTP headers sent on every request (authentication, for instance). |
| `TimeoutSeconds` | 30 | Limit of each tool call, on every transport. On the HTTP transports it is also the `HttpClient.Timeout` of every request (connection and tool listing included), so it must be positive there (`Validate`, run by the provider before connecting, refuses zero or less). Zero or negative means no per-call limit for stdio. |

`Validate()` runs in the `McpToolProvider` constructor and throws `InvalidOperationException` when `Name` is empty,
`Command` is missing for stdio or `Url` is missing for an HTTP transport.

About the transports: `Sse` speaks only the legacy SSE transport; `StreamableHttp` uses the SDK's auto-detection
(`HttpTransportMode.AutoDetect`), which tries Streamable HTTP and falls back to SSE.

## Registration

`AddMcpToolProvider` (`McpIntegration.Extensions`) builds the configuration with a fluent builder and registers it as
an `McpExtension`:

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using McpIntegration.Configuration;
using McpIntegration.Extensions;

// A local server started as a process (stdio)
services.AddMcpToolProvider("everything", b => b
    .WithStdioTransport("npx", "-y", "@modelcontextprotocol/server-everything")
    .WithEnvironmentVariable("LOG_LEVEL", "info"));

// A remote server (StreamableHttp is the builder's default transport)
services.AddMcpToolProvider("remote", b => b
    .WithUrl("https://mcp.example.com/mcp")
    .WithHeader("Authorization", "Bearer <token>")
    .WithTimeout(60));
```

Builder methods: `WithUrl`, `WithTransportType`, `WithStdioTransport(command, params args)`,
`WithWorkingDirectory`, `WithEnvironmentVariable`, `WithHeader`, `WithTimeout(seconds)`. Equivalent without the
builder: `services.AddExtension(new McpExtension(config))`.

What each call registers (`ServiceCollectionExtensions.RegisterProvider`):

- a **keyed** transient `IMcpToolProvider` under the server's `Name`, for every server;
- an **unkeyed** transient `IMcpToolProvider`, added with `TryAddTransient`, so it is always the **first** server
  registered. Later calls do not replace it.

<!-- snippet: context
IServiceProvider sp = null!;
-->
```csharp
var everything = sp.GetRequiredKeyedService<IMcpToolProvider>("everything");
var remote     = sp.GetRequiredKeyedService<IMcpToolProvider>("remote");
var first      = sp.GetRequiredService<IMcpToolProvider>();          // "everything"
var all        = sp.GetKeyedServices<IMcpToolProvider>(KeyedService.AnyKey);
```

Both registrations are **transient**: every resolution creates a new, unconnected `McpToolProvider`. Resolve a
provider once and keep that instance for as long as you use its tools.

The library does not bind any configuration section: if you keep server settings in `appsettings.json`, map them to
the builder yourself, as `Samples/McpIntegrationDemo/Program.cs` does with its `McpServer` section.

## Lifecycle

<!-- snippet: context
IServiceProvider sp = null!;
-->
```csharp
await using var provider = sp.GetRequiredKeyedService<IMcpToolProvider>("everything");
await provider.ConnectAsync();                       // starts the process or opens the HTTP session

IReadOnlyList<ITool> tools = await provider.GetToolsAsync();   // cached after the first call
await provider.RefreshToolsAsync();                  // lists the server's tools again (follows pagination)

await provider.DisconnectAsync();                    // also done by DisposeAsync
```

- `ConnectAsync` throws `InvalidOperationException` if the provider is already connected or connecting; a failed
  connection releases its transport and rethrows.
- `GetToolsAsync` and `RefreshToolsAsync` throw when the provider is not connected.
- `IsConnected` is `true` from a successful `ConnectAsync` until `DisconnectAsync`. It does not notice a server that
  ends on its own; the next request fails instead.
- The provider also disposes its client on process exit.
- The SDK negotiates the protocol revision while connecting: it first asks `server/discover` (revision 2026-07-28) and
  falls back to the `initialize` handshake when the server answers that the method does not exist. A server that
  ignores the unknown request instead of answering it delays the connection by the SDK's discover probe timeout
  (5 s) before the fallback.

## Using MCP tools from LLM steps

Steps find tools by name in the tool registry (`ITools`, implemented by `AvailableTools.Instance`). MCP tools are
only known after connecting, so they cannot be registered as DI services up front: put them in the registry with
`RegisterMcpToolsAsync` (`McpIntegration.Extensions.ToolRegistryExtensions`), an extension on `ITools`:

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using McpIntegration.Abstractions;
using McpIntegration.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton<ILlmService, OpenAILLmService.OpenAILlmService>();   // package AITaskAgent.Extensions.Llm.OpenAI
builder.Services.AddAITaskAgent();
builder.Services.AddMcpToolProvider("everything", b => b
    .WithStdioTransport("npx", "-y", "@modelcontextprotocol/server-everything"));

var host = builder.Build();
host.Services.UseAITaskAgent();

await using var mcp = host.Services.GetRequiredKeyedService<IMcpToolProvider>("everything");
await mcp.ConnectAsync();
int count = await host.Services.GetRequiredService<ITools>().RegisterMcpToolsAsync(mcp);

// Build the step after the tools are registered: TemplateLlmStep resolves its tool names when it is constructed.
var env = host.Services.GetRequiredService<IOptions<LlmEnvironment>>().Value;
var step = new TemplateLlmStep<StepResult<string>, LlmStringStepResult>(
    name: "Assistant",
    agent: env.GetAgent(),
    tools: ["echo", "add"],               // the names the server reports
    promptTemplateString: "{{input}}");

var pipeline = host.Services.GetRequiredService<IPipeline>();
var result = await pipeline.ExecuteAsync("McpDemo", [step], "Add 2 and 3 with the add tool.");
Console.WriteLine(result.HasError ? result.Error?.Message : result.Value);
```

The pipeline must run while the provider is still connected (inside the `await using` scope above).

In YAML pipelines, `YamlLlmStep.ResolveTools` looks names up in the step's `ITool` services, then in the `ITools`
registry, then in the `ToolAlias` services, so tools registered with `RegisterMcpToolsAsync` are found by name there
too.

### Tool names

An MCP tool is registered under the **exact name the server gives it**; `McpToolWrapper.Name` carries no server
prefix. Consequences:

- `AvailableTools` keys tools by name (case-insensitive) and `Register` overwrites: if two servers, or a server and a
  local tool, expose the same name, the last one registered wins and the other is no longer reachable through the
  registry. In a YAML step an `ITool` registered in DI with the same name is found before the registry, so it wins
  over the MCP tool.
- `McpIntegration` does not create qualified names (`server:tool`). The framework's `ToolAlias` record (another lookup
  name for a tool in a YAML step's `tools: [...]`) is a DI service, and MCP tools only exist after the provider is
  built and connected, so the library registers no aliases for them.

Check the names a server exposes (`GetToolsAsync` and its log line "Found N tools from MCP server ...") before you
list them in a step.

### What a call does

- Arguments are the model's JSON object, passed to the server as is (empty arguments mean `{}`; JSON that is not an
  object fails the call).
- Text and embedded text resources are returned as text, joined with new lines. Images, audio and binary resources
  are replaced by a line such as `[image omitted: image/png, 2048 bytes]`; a result with no content but
  `StructuredContent` returns that JSON.
- A server result with `IsError = true` is turned into an exception, so it is reported as a failed call.
- A call that exceeds `TimeoutSeconds` is cancelled and fails with a `TimeoutException` naming the tool and the limit.
  Cancelling the pipeline still propagates as cancellation.
- Failures are returned to the model by the step's tool loop (`Error executing tool: ...`) and the step goes on.

## Observability

`McpToolWrapper` implements `ITool` directly; it does **not** derive from `LlmTool`. What that means:

- It emits `ToolStartedEvent` and `ToolCompletedEvent` (with `AdditionalData["McpServer"]`, `"parameters"` and, on
  success, `"result"`), and supports `DisplayStart`/`DisplayEnd` templates like other tools.
- The step's tool loop opens its `Tool.<name>` span (with `mcp.server`) and records the `aitaskagent.tool.*` metrics, as for
  any `ITool`.
- It has no `LlmTool` hooks (`EnrichStartedEvent`, `EnrichCompletedEvent`, `EnrichActivityBefore`...).

## Pitfalls

- **Tools die with their provider.** Each wrapper keeps the provider's client. After `DisconnectAsync` or disposal the
  tools are still in the registry, but calling them fails. Keep the provider alive for the life of the pipelines
  that use its tools, and do not let it fall out of an `await using` scope early.
- **Transient registration.** Resolving `IMcpToolProvider` twice gives two providers and, once both are connected,
  two server sessions (two processes for stdio).
- **The unkeyed provider is the first server**, not the last; use keyed resolution when there is more than one.
- **Name collisions** are silent (see above).
- **A stdio server is a process started with your user's permissions**; treat its command line as code you run.
- **Headers** (and environment variables) are sent as configured; keep secrets out of source and read them from the
  environment when you build the configuration.

## See also

- [Tools](tools.md) — `ITool`, `LlmTool`, and how steps call tools
- [OpenTelemetry](opentelemetry.md) — the tool spans and metrics, which the step's tool loop records for MCP calls too
- [File tools](file-tools.md) — the built-in file system tools
- [`Samples/McpIntegrationDemo`](../../Samples/McpIntegrationDemo/README_MCP_Walkthrough.md) — connecting to a public test server and calling a tool through two LLM providers
