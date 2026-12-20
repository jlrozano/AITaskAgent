using System.Diagnostics;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>What Claude Code last said about the subscription's rate-limit windows (a <c>rate_limit_event</c> of the stream).</summary>
/// <param name="Status"><c>allowed</c>, <c>allowed_warning</c> or a refusal.</param>
/// <param name="Utilization">The highest utilization (0 to 1) among the windows reported (<c>five_hour</c>, <c>seven_day</c>).</param>
/// <param name="WindowType">Which window that is (<c>five_hour</c>, <c>seven_day</c>).</param>
/// <param name="ResetsAt">When the fullest window resets, if reported.</param>
public sealed record ClaudeCodeRateLimit(string Status, double Utilization, string? WindowType, DateTimeOffset? ResetsAt)
{
    /// <summary>Whether the status is a refusal: any status that does not start with <c>allowed</c>.</summary>
    public bool IsRefusal => !Status.StartsWith("allowed", StringComparison.OrdinalIgnoreCase);

    /// <summary>Formats the window, its utilization in percent, the status and the reset time when reported.</summary>
    /// <returns>The formatted text.</returns>
    public override string ToString() =>
        FormattableString.Invariant($"{WindowType ?? "window"} {Utilization * 100:0}% ({Status}{(ResetsAt is { } r ? $", resets {r:u}" : "")})");
}

/// <summary>Why the monitor stopped a call.</summary>
internal enum StreamAbort
{
    None,
    MaxTurns,
    McpUnavailable,
    QuotaStop
}

/// <summary>
/// Reads the <c>stream-json</c> lines of one call while it runs. It keeps the result line, counts assistant messages (the
/// CLI's turns) and tool calls, checks that every configured MCP server connected, and remembers the subscription's
/// utilization; it asks to stop the call when a limit of the configuration is crossed. The stream format was recorded
/// from Claude Code 2.1.319 (<c>system/init</c>, <c>assistant</c>, <c>user</c>, <c>rate_limit_event</c>, <c>result</c>).
/// </summary>
/// <param name="settings">The settings of the call.</param>
/// <param name="observer">Receives the activity, live; null for none.</param>
/// <param name="turnCap">Round trips allowed instead of <see cref="ClaudeCodeSettings.MaxTurns"/> (the resumed run of <see cref="MaxTurnsPolicy.ResumeForAnswer"/>).</param>
internal sealed class ClaudeCodeStreamMonitor(ClaudeCodeSettings settings, IClaudeCodeActivityObserver? observer = null, int? turnCap = null)
{
    private readonly int _turnCap = turnCap ?? settings.MaxTurns;
    private readonly Dictionary<string, ClaudeCodeUsage> _usageByMessage = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Name, string Input, long Started)> _pendingUses = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenUses = new(StringComparer.Ordinal);
    private IClaudeCodeActivityObserver? _observer = observer;
    private readonly Dictionary<string, int> _toolCalls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _misnamedCalls = new(StringComparer.Ordinal);
    private readonly HashSet<string> _messageIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClaudeCodeToolOrigin> _originByName = new(StringComparer.Ordinal);
    private readonly StringBuilder _text = new();
    private int _anonymousMessages;

    /// <summary>Model round trips so far: distinct assistant message ids (the stream prints each content block of a message as its own line).</summary>
    public int AssistantMessages => _messageIds.Count + _anonymousMessages;

    public int PermissionDenials { get; private set; }

    public IReadOnlyDictionary<string, int> ToolCalls => _toolCalls;

    public int ToolCallCount => _toolCalls.Values.Sum();

    /// <summary>
    /// The last <c>result</c> line. A process can print more than one (2.1.325 with a background sub-agent: a premature result, then the real one
    /// after <c>system/task_notification</c>), and the last one is the answer.
    /// </summary>
    public string? ResultLine { get; private set; }

    /// <summary>
    /// Usage of the model requests seen, from the <c>usage</c> of each distinct assistant message id (every line of one message repeats it). This is the
    /// only usage of a run that is stopped, which prints no <c>result</c>.
    /// </summary>
    public ClaudeCodeUsage StreamUsage => _usageByMessage.Values.Aggregate(ClaudeCodeUsage.Zero, (a, b) => a + b);

    /// <summary>The model of the last assistant message seen.</summary>
    public string? LastModel { get; private set; }

    public ClaudeCodeRateLimit? RateLimit { get; private set; }

    public StreamAbort Abort { get; private set; }

    /// <summary>The first exception the activity observer threw (it is not called again in this call), null if none.</summary>
    public string? ObserverFailure { get; private set; }

    public string? AbortDetail { get; private set; }

    /// <summary>The MCP servers as <c>system/init</c> listed them (name, status), null until init is seen.</summary>
    public IReadOnlyList<(string Name, string Status)>? McpServers { get; private set; }

    /// <summary>
    /// Where the <c>stream_event</c> lines of <c>--include-partial-messages</c> go (<see cref="ClaudeCodeLlmService.InvokeStreamingAsync"/>); null
    /// ignores them. A live turn of <see cref="ToolMode.InProcess"/> sets it for each invocation that reads it.
    /// </summary>
    public ClaudeCodeStreamSink? Stream { get; set; }

    /// <summary>Processes one line; returns true when the call must be stopped (see <see cref="Abort"/>).</summary>
    public bool OnLine(string line)
    {
        if (Abort != StreamAbort.None)
            return true;
        if (line.Length == 0 || line[0] != '{')
            return false;

        JObject message;
        try
        {
            message = JObject.Parse(line);
        }
        catch (JsonReaderException)
        {
            return false;
        }

        switch (message["type"]?.Value<string>())
        {
            case "system":
                OnSystem(message);
                break;
            case "assistant":
                OnAssistant(message);
                break;
            case "user":
                OnUser(message);
                break;
            case "rate_limit_event":
                OnRateLimit(message);
                break;
            case "result":
                ResultLine = line;
                break;
            case "stream_event":
                Stream?.OnStreamEvent(message);
                break;
        }

        return Abort != StreamAbort.None;
    }

    private void OnSystem(JObject message)
    {
        switch (message["subtype"]?.Value<string>())
        {
            case "init":
                var servers = new List<(string, string)>();
                if (message["mcp_servers"] is JArray array)
                {
                    foreach (var server in array.OfType<JObject>())
                        servers.Add((server["name"]?.Value<string>() ?? "", server["status"]?.Value<string>() ?? "unknown"));
                }

                McpServers = servers;
                var expected = settings.ToolMode == ToolMode.InProcess
                    ? settings.McpServers.Keys.Append(settings.InProcessServerName)
                    : settings.McpServers.Keys;
                var missing = expected
                    .Where(name => !servers.Any(s => s.Item1 == name && s.Item2 == "connected"))
                    .ToList();
                if (missing.Count > 0)
                {
                    Stop(StreamAbort.McpUnavailable,
                        "MCP server(s) not connected: " + string.Join(", ", missing.Select(name =>
                            $"{name} ({servers.FirstOrDefault(s => s.Item1 == name).Item2 ?? "not listed"})")) +
                        ". The call was stopped before it could run without its tools. Check the server's Command and Args by running it by hand.");
                }

                break;
            case "permission_denied":
                PermissionDenials++;
                break;
        }
    }

    private void OnAssistant(JObject message)
    {
        if (message["message"]?["id"]?.Value<string>() is { Length: > 0 } id)
        {
            _messageIds.Add(id);
            if (message["message"]?["usage"] is JObject usage)
                _usageByMessage[id] = ClaudeCodeReply.ReadUsage(usage);
        }
        else
        {
            _anonymousMessages++;
        }

        if (message["message"]?["model"]?.Value<string>() is { Length: > 0 } model)
            LastModel = model;
        if (message["message"]?["content"] is JArray content)
        {
            var parent = message["parent_tool_use_id"]?.Value<string>();
            foreach (var block in content.OfType<JObject>())
            {
                switch (block["type"]?.Value<string>())
                {
                    case "tool_use":
                        var name = block["name"]?.Value<string>() ?? "?";
                        var (origin, server) = OriginOf(name);
                        var counts = origin == ClaudeCodeToolOrigin.MisnamedFramework ? _misnamedCalls : _toolCalls;
                        counts[name] = counts.GetValueOrDefault(name) + 1;
                        _originByName[name] = origin;
                        NotifyToolUse(block, name, parent, origin, server);
                        break;
                    case "text":
                        var text = block["text"]?.Value<string>();
                        if (parent == null && !string.IsNullOrEmpty(text))
                            _text.Append(_text.Length > 0 ? "\n" : "").Append(text);
                        NotifyText(text, false, parent);
                        break;
                    case "thinking":
                        NotifyText(block["thinking"]?.Value<string>(), true, parent);
                        break;
                }
            }
        }

        if (_turnCap > 0 && AssistantMessages > _turnCap)
        {
            Stop(StreamAbort.MaxTurns,
                $"Claude Code made {AssistantMessages} model round trips, over the limit of {_turnCap} (MaxTurns); the call was stopped. Tools used: {ToolSummary()}.");
        }
    }

    private void NotifyToolUse(JObject block, string name, string? parent, ClaudeCodeToolOrigin origin, string? server)
    {
        // The stream may repeat a block; a tool call is reported once.
        if (_observer == null || block["id"]?.Value<string>() is not { Length: > 0 } id || !_seenUses.Add(id))
            return;

        var input = block["input"]?.ToString(Formatting.None) ?? "{}";
        _pendingUses[id] = (name, input, Stopwatch.GetTimestamp());
        Notify(o => o.OnToolUse(new ClaudeCodeToolUse(id, name, input, parent) { Origin = origin, McpServer = server }));
    }

    /// <summary>
    /// Who serves a tool, by its name: the in-process server of <see cref="ToolMode.InProcess"/> (the framework runs it), the bare name of one of its tools
    /// (rejected by Claude Code), an external MCP server (<c>mcp__&lt;server&gt;__&lt;tool&gt;</c>, with the server's name) or Claude Code itself.
    /// </summary>
    internal (ClaudeCodeToolOrigin Origin, string? McpServer) OriginOf(string name)
    {
        if (settings.ToolMode == ToolMode.InProcess && name.StartsWith(settings.InProcessToolPrefix, StringComparison.Ordinal))
            return (ClaudeCodeToolOrigin.Framework, null);
        if (IsMisnamed(name))
            return (ClaudeCodeToolOrigin.MisnamedFramework, null);
        if (name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            var rest = name["mcp__".Length..];
            var end = rest.IndexOf("__", StringComparison.Ordinal);
            return (ClaudeCodeToolOrigin.ExternalMcp, end > 0 ? rest[..end] : rest);
        }

        return (ClaudeCodeToolOrigin.ClaudeCode, null);
    }

    /// <summary>The text blocks of the main loop since the last call (sub-agents excluded), joined with line breaks; the buffer is emptied.</summary>
    public string TakeText()
    {
        var text = _text.ToString();
        _text.Clear();
        return text;
    }

    /// <summary>
    /// <see cref="ToolMode.InProcess"/>: the bare name of an in-process tool, which Claude Code does not have (unless a built-in tool of the
    /// configuration is called the same): it answers with an unknown-tool error and nothing runs.
    /// </summary>
    private bool IsMisnamed(string name) =>
        settings.ToolMode == ToolMode.InProcess
        && settings.InProcessToolNames.Contains(name, StringComparer.Ordinal)
        && !settings.Tools.Contains(name, StringComparer.Ordinal);

    private void NotifyText(string? text, bool thinking, string? parent)
    {
        if (_observer != null && !string.IsNullOrEmpty(text))
            Notify(o => o.OnAssistantText(text, thinking, parent));
    }

    private void OnUser(JObject message)
    {
        if (_observer == null || message["message"]?["content"] is not JArray content)
            return;

        var parent = message["parent_tool_use_id"]?.Value<string>();
        foreach (var block in content.OfType<JObject>().Where(b => b["type"]?.Value<string>() == "tool_result"))
        {
            var id = block["tool_use_id"]?.Value<string>() ?? "";
            var (name, input, started) = _pendingUses.Remove(id, out var use) ? use : ("", "", 0L);
            var elapsed = started == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(started);
            var (origin, server) = OriginOf(name);
            var result = new ClaudeCodeToolResult(
                id, name, input, ResultText(block["content"]), block["is_error"]?.Value<bool>() ?? false, elapsed, parent)
            { Origin = origin, McpServer = server };
            Notify(o => o.OnToolResult(result));
        }
    }

    private static string ResultText(JToken? content)
    {
        if (content is not JArray blocks)
            return content == null || content.Type == JTokenType.Null ? "" : content.Value<string>() ?? "";

        var text = new StringBuilder();
        foreach (var block in blocks)
        {
            var type = block["type"]?.Value<string>();
            if (text.Length > 0)
                text.Append('\n');
            text.Append(type == "text" ? block["text"]?.Value<string>() ?? "" : $"[{type ?? "unknown"}]");
        }

        return text.ToString();
    }

    /// <summary>An observer is the caller's code: a failure of it must not take the call down, so it is recorded and the observer is dropped.</summary>
    private void Notify(Action<IClaudeCodeActivityObserver> call)
    {
        if (_observer == null)
            return;
        try
        {
            call(_observer);
        }
        catch (Exception ex)
        {
            ObserverFailure = $"{ex.GetType().Name}: {ex.Message}";
            _observer = null;
        }
    }

    private void OnRateLimit(JObject message)
    {
        if (message["rate_limit_info"] is not JObject info)
            return;

        var status = info["status"]?.Value<string>() ?? "unknown";
        var best = (Utilization: info["utilization"]?.Value<double>() ?? 0, Type: info["rateLimitType"]?.Value<string>(), Resets: info["resetsAt"]?.Value<long>());
        if (info["unifiedWindows"] is JObject windows)
        {
            foreach (var window in windows.Properties().Where(p => p.Value is JObject))
            {
                var utilization = window.Value["utilization"]?.Value<double>() ?? 0;
                if (utilization > best.Utilization)
                    best = (utilization, window.Name, window.Value["resetsAt"]?.Value<long>());
            }
        }

        RateLimit = new ClaudeCodeRateLimit(
            status, best.Utilization, best.Type, best.Resets is { } r ? DateTimeOffset.FromUnixTimeSeconds(r) : null);

        if (RateLimit.IsRefusal
            || (settings.QuotaStopUtilization > 0 && best.Utilization >= settings.QuotaStopUtilization))
        {
            Stop(StreamAbort.QuotaStop, FormattableString.Invariant(
                $"The subscription's usage is at {RateLimit} and the configured stop is {settings.QuotaStopUtilization * 100:0}% (QuotaStopUtilization); the call was stopped to protect the quota."));
        }
    }

    /// <summary>Calls by the bare name of a framework tool (see <see cref="IsMisnamed"/>): not in <see cref="ToolCalls"/>, nothing ran.</summary>
    public IReadOnlyDictionary<string, int> MisnamedCalls => _misnamedCalls;

    /// <summary>
    /// The calls seen, by name. In <see cref="ToolMode.InProcess"/> the two classes go apart: <c>framework: ...</c> (returned to the framework) and
    /// <c>Claude Code: ...</c> (built-in tools and external MCP servers, run by Claude Code alone), with the rejected bare names last.
    /// </summary>
    public string ToolSummary()
    {
        static IEnumerable<string> Counts(IEnumerable<KeyValuePair<string, int>> calls) =>
            calls.OrderByDescending(t => t.Value).Select(t => $"{t.Key} x{t.Value}");
        var misnamed = _misnamedCalls.OrderByDescending(t => t.Value).Select(t => $"{t.Key} x{t.Value} (no prefix, rejected)");
        if (settings.ToolMode != ToolMode.InProcess)
        {
            var parts = Counts(_toolCalls).Concat(misnamed).ToList();
            return parts.Count == 0 ? "none" : string.Join(", ", parts);
        }

        var framework = Counts(_toolCalls.Where(t => _originByName.GetValueOrDefault(t.Key) == ClaudeCodeToolOrigin.Framework)).ToList();
        var own = Counts(_toolCalls.Where(t => _originByName.GetValueOrDefault(t.Key) != ClaudeCodeToolOrigin.Framework)).ToList();
        var groups = new List<string>();
        if (framework.Count > 0)
            groups.Add("framework: " + string.Join(", ", framework));
        if (own.Count > 0)
            groups.Add("Claude Code: " + string.Join(", ", own));
        groups.AddRange(misnamed);
        return groups.Count == 0 ? "none" : string.Join("; ", groups);
    }

    private void Stop(StreamAbort kind, string detail)
    {
        Abort = kind;
        AbortDetail = detail;
    }
}
