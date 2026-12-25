using System.Collections.Concurrent;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Mcp;

/// <summary>
/// A small MCP server over stdio (newline-delimited JSON-RPC 2.0) that exposes framework <see cref="ITool"/>s to Claude
/// Code: <c>initialize</c>, <c>tools/list</c>, <c>tools/call</c>, <c>ping</c> and the cancellation notification. Only
/// read-only tools (<see cref="ITool.IsReadOnly"/>) are served unless the host says otherwise, so what Claude Code can
/// reach through it cannot change anything. The host application is a console program that registers the tools and runs
/// <see cref="RunAsync"/>; Claude Code launches it from the generated <c>--mcp-config</c>.
/// </summary>
/// <remarks>
/// Written by hand rather than on the official <c>ModelContextProtocol</c> package (which is in the repo for the client side
/// in <c>McpIntegration</c>) because the SDK's server needs a host and an <c>AIFunction</c> adapter for each dynamic tool,
/// and the four methods Claude Code uses fit in this file; the lifecycle is checked against the real CLI.
/// </remarks>
public sealed class ToolMcpServer
{
    /// <summary>The protocol version answered when the client asks for one this server does not support: <c>2025-06-18</c>.</summary>
    public const string LatestProtocolVersion = "2025-06-18";

    private static readonly string[] SupportedVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    private readonly string _serverName;
    private readonly string _version;
    private readonly Dictionary<string, ITool> _tools;
    private readonly Func<PipelineContext> _contextFactory;
    private readonly ILogger _logger;
    private readonly int _maxResultChars;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new();
    private readonly Lock _writeLock = new();

    /// <summary>Creates a server that serves the given tools. Tools that are not read-only are skipped unless <paramref name="allowWriteTools"/> is true.</summary>
    /// <param name="serverName">The server name, sent in the <c>initialize</c> answer and passed to each tool call.</param>
    /// <param name="tools">The framework tools to serve.</param>
    /// <param name="contextFactory">Creates the pipeline context of each tool call.</param>
    /// <param name="logger">The logger; null for none.</param>
    /// <param name="allowWriteTools">Whether tools that are not read-only are served too.</param>
    /// <param name="maxResultChars">The maximum length of a tool result in characters (default 120,000; at least 1,000); longer results are cut.</param>
    /// <param name="version">The version sent in the <c>initialize</c> answer.</param>
    public ToolMcpServer(
        string serverName, IEnumerable<ITool> tools, Func<PipelineContext> contextFactory,
        ILogger? logger = null, bool allowWriteTools = false, int maxResultChars = 120_000, string version = "1.0.0")
    {
        _serverName = serverName;
        _version = version;
        _contextFactory = contextFactory;
        _logger = logger ?? NullLogger.Instance;
        _maxResultChars = Math.Max(1_000, maxResultChars);
        _tools = new Dictionary<string, ITool>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (!tool.IsReadOnly && !allowWriteTools)
            {
                _logger.LogWarning("Tool {Tool} is not read-only and is not served.", tool.Name);
                continue;
            }

            _tools[tool.Name] = tool;
        }
    }

    /// <summary>The names of the tools this server serves.</summary>
    public IReadOnlyCollection<string> ToolNames => _tools.Keys;

    /// <summary>Serves requests until the input ends or <paramref name="cancellationToken"/> is cancelled.</summary>
    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        var pending = new List<Task>();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(cancellationToken);
            if (line == null)
                break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            JObject message;
            try
            {
                message = JObject.Parse(line);
            }
            catch (JsonReaderException)
            {
                Write(output, Error(null, -32700, "Parse error"));
                continue;
            }

            // Each request runs on its own: a slow tool must not block ping or another call.
            pending.Add(Task.Run(async () =>
            {
                var response = await HandleAsync(message, cancellationToken);
                if (response != null)
                    Write(output, response);
            }, CancellationToken.None));
            pending.RemoveAll(t => t.IsCompleted);
        }

        await Task.WhenAll(pending);
    }

    /// <summary>Answers one message; null for a notification.</summary>
    internal async Task<JObject?> HandleAsync(JObject message, CancellationToken cancellationToken)
    {
        var id = message["id"];
        var method = message["method"]?.Value<string>();
        var parameters = message["params"] as JObject;

        if (method == null)
            return null; // a response to something we never asked

        if (id == null)
        {
            if (method == "notifications/cancelled" && parameters?["requestId"] is { } requestId
                && _inFlight.TryGetValue(requestId.ToString(Formatting.None), out var source))
                await source.CancelAsync();
            return null;
        }

        try
        {
            return method switch
            {
                "initialize" => Result(id, Initialize(parameters)),
                "ping" => Result(id, new JObject()),
                "tools/list" => Result(id, ListTools()),
                "tools/call" => await CallToolAsync(id, parameters, cancellationToken),
                "resources/list" => Result(id, new JObject { ["resources"] = new JArray() }),
                "prompts/list" => Result(id, new JObject { ["prompts"] = new JArray() }),
                _ => Error(id, -32601, $"Method not found: {method}")
            };
        }
        catch (OperationCanceledException)
        {
            return Error(id, -32800, "Request cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in MCP method {Method}", method);
            return Error(id, -32603, "Internal error: " + ex.Message);
        }
    }

    private JObject Initialize(JObject? parameters)
    {
        var requested = parameters?["protocolVersion"]?.Value<string>();
        return new JObject
        {
            ["protocolVersion"] = requested != null && SupportedVersions.Contains(requested) ? requested : LatestProtocolVersion,
            ["capabilities"] = new JObject { ["tools"] = new JObject { ["listChanged"] = false } },
            ["serverInfo"] = new JObject { ["name"] = _serverName, ["version"] = _version }
        };
    }

    private JObject ListTools()
    {
        var tools = new JArray();
        foreach (var tool in _tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var definition = tool.GetDefinition();
            JObject schema;
            try
            {
                schema = JObject.Parse(definition.ParametersJsonSchema);
            }
            catch (JsonReaderException)
            {
                schema = new JObject { ["type"] = "object", ["properties"] = new JObject() };
            }

            schema["type"] ??= "object";
            tools.Add(new JObject { ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = schema });
        }

        return new JObject { ["tools"] = tools };
    }

    private async Task<JObject> CallToolAsync(JToken id, JObject? parameters, CancellationToken cancellationToken)
    {
        var name = parameters?["name"]?.Value<string>();
        if (name == null || !_tools.TryGetValue(name, out var tool))
            return Error(id, -32602, $"Unknown tool: {name}");

        var arguments = parameters?["arguments"] is JObject a ? a.ToString(Formatting.None) : "{}";
        var key = id.ToString(Formatting.None);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _inFlight[key] = source;
        try
        {
            var text = await ToolInvoker.InvokeAsync(tool, arguments, _contextFactory(), _serverName, _logger, source.Token);
            return Result(id, ToolResult(Truncate(text), isError: false));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A failing tool is an answer for the model (isError), not a protocol error: it can read it and try something else.
            _logger.LogWarning(ex, "Tool {Tool} failed", name);
            return Result(id, ToolResult($"Tool {name} failed: {ex.Message}", isError: true));
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private string Truncate(string? text)
    {
        text ??= "";
        return text.Length <= _maxResultChars
            ? text
            : text[.._maxResultChars] + $"\n[truncated: {text.Length - _maxResultChars} more characters; narrow the query]";
    }

    private static JObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError
    };

    private static JObject Result(JToken id, JObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };

    private static JObject Error(JToken? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone() ?? JValue.CreateNull(),
        ["error"] = new JObject { ["code"] = code, ["message"] = message }
    };

    private void Write(TextWriter output, JObject message)
    {
        // One JSON document per line, no embedded newlines (Formatting.None escapes them).
        var line = message.ToString(Formatting.None);
        lock (_writeLock)
        {
            output.Write(line);
            output.Write('\n');
            output.Flush();
        }
    }
}
