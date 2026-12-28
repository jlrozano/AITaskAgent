using System.Collections.Concurrent;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// A <c>tools/call</c> of the in-process server that waits for its result: the provider returns it to the framework as a <see cref="ToolCall"/> and
/// answers it when the framework comes back with the result (<see cref="Answer"/>).
/// </summary>
internal sealed class ClaudeCodePendingCall
{
    public required string RequestId { get; init; }

    /// <summary>The id of the model's <c>tool_use</c> (<c>_meta["claudecode/toolUseId"]</c>): the <see cref="ToolCall.Id"/> the framework sees.</summary>
    public required string ToolUseId { get; init; }

    /// <summary>The tool name as the framework knows it, without the <c>mcp__&lt;server&gt;__</c> prefix.</summary>
    public required string Name { get; init; }

    public required string ArgumentsJson { get; init; }

    /// <summary>Completed with the text that goes back to the model and whether it is an error; cancelled when the CLI cancels the request.</summary>
    public TaskCompletionSource<(string Text, bool IsError)> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ToolCall ToToolCall() => new() { Id = ToolUseId, Name = Name, Arguments = ArgumentsJson };
}

/// <summary>
/// The MCP server of <see cref="ToolMode.InProcess"/>: it answers the <c>control_request</c> lines Claude Code prints on stdout with the
/// <c>control_response</c> lines that go back on its stdin, the control protocol of the Agent SDK (<c>claude-agent-sdk-python</c>,
/// <c>_internal/query.py</c>). Requests of subtype <c>mcp_message</c> carry one JSON-RPC message for the server: <c>initialize</c>,
/// <c>notifications/initialized</c> (and any other notification), <c>ping</c>, <c>tools/list</c> and <c>tools/call</c>; any other subtype gets a
/// well-formed error. Shapes checked with Claude Code 2.1.325 (probe of 2026-11-16).
/// </summary>
/// <remarks>
/// <para>
/// The server runs nothing. Each <c>tools/call</c> becomes a <see cref="ClaudeCodePendingCall"/> handed to <see cref="CallArrived"/>; the request stays
/// open until the provider answers it with the result the framework produced (the CLI waits: <c>MCP_TOOL_TIMEOUT</c> is about 28 hours by default
/// and its idle time-out does not apply to SDK servers). With <see cref="Refusal"/> set, a call is answered at once with that text as an error, and
/// after <see cref="MaxRefusedCalls"/> refusals the server flags <see cref="Runaway"/> so the process is stopped.
/// </para>
/// <para>
/// <c>tools/list</c> offers the tools without <c>readOnlyHint</c>: <see cref="ToolDefinition"/> does not say whether a tool only reads, so the CLI sends
/// the calls one at a time. With a <c>maxResultSizeChars</c> over 0 each tool carries
/// <c>_meta["anthropic/maxResultSizeChars"]</c>, the size of result Claude Code shows to the model instead of saving it to a file.
/// </para>
/// <para>Thread safety: <see cref="HandleAsync"/> may run concurrently; one instance serves one process.</para>
/// </remarks>
internal sealed class ClaudeCodeInProcessServer
{
    public const string ServerVersion = "1.0.0";

    /// <summary>The protocol version answered when the CLI does not say which one it speaks.</summary>
    public const string DefaultProtocolVersion = "2025-06-18";

    private readonly IReadOnlyList<ToolDefinition> _tools;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);
    private string? _refusal;
    private int _calls;
    private int _refused;
    private int _runaway;
    private int _anonymous;

    private readonly int _maxResultSizeChars;

    public ClaudeCodeInProcessServer(string name, IReadOnlyList<ToolDefinition> tools, ILogger? logger = null, int maxResultSizeChars = 0)
    {
        _maxResultSizeChars = maxResultSizeChars;
        Name = name;
        _tools = tools;
        _logger = logger ?? NullLogger.Instance;
    }

    public string Name { get; }

    /// <summary>Receives each <c>tools/call</c> that waits for the framework (called on the task that serves the request).</summary>
    public Action<ClaudeCodePendingCall>? CallArrived { get; set; }

    /// <summary>When set, every <c>tools/call</c> is answered at once with this text as an error (the framework allows no more tool calls).</summary>
    public string? Refusal
    {
        get => Volatile.Read(ref _refusal);
        set => Volatile.Write(ref _refusal, value);
    }

    /// <summary>Calls answered with <see cref="Refusal"/> before the run is cut as a runaway (the model ignores the refusal).</summary>
    internal static int MaxRefusedCalls { get; set; } = 10;

    /// <summary><c>tools/call</c> requests handed to the framework.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary><c>tools/call</c> requests answered with <see cref="Refusal"/>.</summary>
    public int Refused => Volatile.Read(ref _refused);

    /// <summary>The model went on calling after <see cref="MaxRefusedCalls"/> refusals: the process must be stopped (the runner kills it).</summary>
    public bool Runaway => Volatile.Read(ref _runaway) == 1;

    /// <summary>Whether a line of stdout is for this server rather than for the stream monitor.</summary>
    public static bool IsControlLine(JObject line) => line["type"]?.Value<string>() is "control_request" or "control_cancel_request";

    /// <summary>
    /// Handles one control line. Returns the <c>control_response</c> line to write on stdin (compact JSON), or null when nothing is to be written
    /// (a <c>control_cancel_request</c>). Throws only <see cref="OperationCanceledException"/>, when <paramref name="cancellationToken"/> ends the process.
    /// </summary>
    public async Task<string?> HandleAsync(JObject line, CancellationToken cancellationToken)
    {
        var requestId = line["request_id"]?.Value<string>() ?? "";
        if (line["type"]?.Value<string>() == "control_cancel_request")
        {
            if (_inFlight.TryGetValue(requestId, out var running))
            {
                _logger.LogDebug("claude-code (in process): the CLI cancelled the control request {RequestId}.", requestId);
                TryCancel(running);
            }

            return null;
        }

        if (line["request"] is not JObject request)
            return Error(requestId, "The control request has no 'request' object.");

        var subtype = request["subtype"]?.Value<string>();
        if (subtype != "mcp_message")
        {
            _logger.LogDebug("claude-code (in process): unsupported control request {Subtype} answered with an error.", subtype);
            return Error(requestId, $"Unsupported control request subtype: {subtype ?? "(none)"}");
        }

        var serverName = request["server_name"]?.Value<string>();
        if (!string.Equals(serverName, Name, StringComparison.Ordinal))
            return Error(requestId, $"Unknown in-process MCP server '{serverName}'.");
        if (request["message"] is not JObject message)
            return Error(requestId, "The mcp_message request has no 'message' object.");

        var response = await HandleMcpAsync(requestId, message, cancellationToken);
        return Success(requestId, new JObject { ["mcp_response"] = response });
    }

    private async Task<JObject> HandleMcpAsync(string requestId, JObject message, CancellationToken cancellationToken)
    {
        var method = message["method"]?.Value<string>();
        var id = message["id"];
        switch (method)
        {
            case "initialize":
                return Result(id, new JObject
                {
                    ["protocolVersion"] = message["params"]?["protocolVersion"]?.Value<string>() is { Length: > 0 } version ? version : DefaultProtocolVersion,
                    ["capabilities"] = new JObject { ["tools"] = new JObject() },
                    ["serverInfo"] = new JObject { ["name"] = Name, ["version"] = ServerVersion }
                });
            case "tools/list":
                return Result(id, new JObject { ["tools"] = ListTools() });
            case "tools/call":
                return await CallAsync(requestId, id, message["params"] as JObject, cancellationToken);
        }

        // A notification (no id) gets an empty result, as the Agent SDK answers: the CLI waits for a control_response even then.
        if (id == null || id.Type == JTokenType.Null)
            return new JObject { ["jsonrpc"] = "2.0", ["result"] = new JObject() };
        if (method == "ping")
            return Result(id, new JObject());
        return new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["error"] = new JObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" }
        };
    }

    internal JArray ListTools()
    {
        var list = new JArray();
        foreach (var tool in _tools)
        {
            var entry = new JObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description ?? "",
                ["inputSchema"] = Schema(tool)
            };
            if (_maxResultSizeChars > 0)
                entry["_meta"] = new JObject { ["anthropic/maxResultSizeChars"] = _maxResultSizeChars };
            list.Add(entry);
        }

        return list;
    }

    private JObject Schema(ToolDefinition tool)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(tool.ParametersJsonSchema) && JToken.Parse(tool.ParametersJsonSchema) is JObject schema)
            {
                // The Messages API wants an object schema; a framework schema may leave the type out ("{}").
                if (schema["type"] == null)
                    schema["type"] = "object";
                return schema;
            }
        }
        catch (JsonReaderException ex)
        {
            _logger.LogWarning("claude-code (in process): the parameter schema of {Tool} is not valid JSON ({Problem}); it is offered without parameters.", tool.Name, ex.Message);
        }

        return new JObject { ["type"] = "object", ["properties"] = new JObject() };
    }

    private async Task<JObject> CallAsync(string requestId, JToken? id, JObject? parameters, CancellationToken cancellationToken)
    {
        if (Refusal is { } refusal)
        {
            if (Interlocked.Increment(ref _refused) > MaxRefusedCalls && Interlocked.Exchange(ref _runaway, 1) == 0)
                _logger.LogWarning("claude-code (in process): the model made {Count} tool calls after being told that no more are allowed; the run is cut.", Refused);
            return ToolResult(id, refusal, isError: true);
        }

        var pending = new ClaudeCodePendingCall
        {
            RequestId = requestId,
            ToolUseId = parameters?["_meta"]?["claudecode/toolUseId"]?.Value<string>() is { Length: > 0 } useId
                ? useId
                : "cc_inproc_" + Interlocked.Increment(ref _anonymous).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Name = parameters?["name"]?.Value<string>() ?? "",
            ArgumentsJson = parameters?["arguments"] is JObject a ? a.ToString(Formatting.None) : "{}"
        };

        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _inFlight[requestId] = call;
        try
        {
            Interlocked.Increment(ref _calls);
            CallArrived?.Invoke(pending);
            var (text, isError) = await pending.Answer.Task.WaitAsync(call.Token);
            return ToolResult(id, text, isError);
        }
        catch (OperationCanceledException) when (call.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The CLI cancelled this request (control_cancel_request); whatever the framework answers later goes nowhere.
            pending.Answer.TrySetCanceled();
            return ToolResult(id, "Cancelled.", isError: true);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested && pending.Answer.Task.IsCanceled)
        {
            return ToolResult(id, "Cancelled.", isError: true);
        }
        finally
        {
            _inFlight.TryRemove(requestId, out _);
        }
    }

    private static JObject ToolResult(JToken? id, string text, bool isError)
    {
        var result = new JObject { ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }) };
        if (isError)
            result["isError"] = true;
        return Result(id, result);
    }

    private static void TryCancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // the call finished meanwhile
        }
    }

    private static JObject Result(JToken? id, JObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result
    };

    internal static string Success(string requestId, JObject response) => new JObject
    {
        ["type"] = "control_response",
        ["response"] = new JObject { ["subtype"] = "success", ["request_id"] = requestId, ["response"] = response }
    }.ToString(Formatting.None);

    internal static string Error(string requestId, string error) => new JObject
    {
        ["type"] = "control_response",
        ["response"] = new JObject { ["subtype"] = "error", ["request_id"] = requestId, ["error"] = error }
    }.ToString(Formatting.None);

    /// <summary>The line that carries the prompt: one user message of the stream-json input.</summary>
    public static string UserMessage(string text) => new JObject
    {
        ["type"] = "user",
        ["session_id"] = "",
        ["message"] = new JObject { ["role"] = "user", ["content"] = text },
        ["parent_tool_use_id"] = null
    }.ToString(Formatting.None);
}
