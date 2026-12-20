using System.Collections.Concurrent;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>Names of the Claude Code hook events, as Claude Code writes them. Any other name is passed through as given.</summary>
public static class ClaudeCodeHookEvent
{
    /// <summary>Before a tool runs: deny it, or change its input. Checked with 2.1.325 (Read and in-process tools).</summary>
    public const string PreToolUse = "PreToolUse";

    /// <summary>After a tool ran: replace what the model sees (<c>updatedToolOutput</c>) or add context. Checked with 2.1.325.</summary>
    public const string PostToolUse = "PostToolUse";

    /// <summary>After a tool failed. Not checked with the real CLI.</summary>
    public const string PostToolUseFailure = "PostToolUseFailure";

    /// <summary>When the prompt is submitted: add context, or block it. Checked with 2.1.325 (additional context).</summary>
    public const string UserPromptSubmit = "UserPromptSubmit";

    /// <summary>When the model is about to stop: <c>decision: "block"</c> with a reason makes it go on. Checked with 2.1.325.</summary>
    public const string Stop = "Stop";

    /// <summary>When a sub-agent is about to stop. Not checked with the real CLI.</summary>
    public const string SubagentStop = "SubagentStop";

    /// <summary>Before the conversation is compacted. Not checked with the real CLI.</summary>
    public const string PreCompact = "PreCompact";

    /// <summary>Not checked with the real CLI.</summary>
    public const string Notification = "Notification";

    /// <summary>Not checked with the real CLI.</summary>
    public const string SubagentStart = "SubagentStart";

    /// <summary>Not checked with the real CLI.</summary>
    public const string PermissionRequest = "PermissionRequest";

    /// <summary>The events whose matcher is a tool name.</summary>
    internal static readonly string[] ToolEvents = [PreToolUse, PostToolUse, PostToolUseFailure, PermissionRequest];
}

/// <summary>
/// A hook callback: receives the hook's input (the <c>input</c> object of the CLI's <c>hook_callback</c>, with <c>hook_event_name</c>, <c>tool_name</c>,
/// <c>tool_input</c>, <c>tool_response</c>… depending on the event) and returns the hook's output as Claude Code reads it (<c>hookSpecificOutput</c>,
/// <c>decision</c>, <c>reason</c>, <c>continue</c>…), or null for "no opinion". The token ends when the callback's time is up or the call ends.
/// </summary>
public delegate Task<JObject?> ClaudeCodeHookCallback(JObject input, CancellationToken cancellationToken);

/// <summary>One hook: an event, an optional matcher and the callback.</summary>
/// <remarks>
/// The matcher is Claude Code's (checked with 2.1.325): null, <c>""</c> or <c>"*"</c> match everything; a text with only letters, digits, <c>_</c>,
/// <c>-</c>, spaces, <c>,</c> and <c>|</c> is a list of exact names (<c>Read|Grep</c>; <c>mcp__aitask</c> is NOT a prefix and matches no tool);
/// anything else is an unanchored JavaScript regular expression (<c>mcp__aitask__.*</c>, <c>^Read$</c>). In-process tools are named
/// <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>.
/// </remarks>
public sealed class ClaudeCodeHook
{
    /// <summary>Creates a hook for an event, with an optional matcher and the callback that runs when it fires.</summary>
    /// <param name="hookEvent">The event name (see <see cref="ClaudeCodeHookEvent"/>).</param>
    /// <param name="callback">The callback that runs when the hook fires.</param>
    /// <param name="matcher">The matcher (see Remarks); null matches every tool.</param>
    /// <exception cref="ArgumentException"><paramref name="hookEvent"/> is empty or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="hookEvent"/> or <paramref name="callback"/> is null.</exception>
    public ClaudeCodeHook(string hookEvent, ClaudeCodeHookCallback callback, string? matcher = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hookEvent);
        ArgumentNullException.ThrowIfNull(callback);
        Event = hookEvent;
        Callback = callback;
        Matcher = matcher;
    }

    /// <summary>The event, as Claude Code names it (<see cref="ClaudeCodeHookEvent"/>); an unknown name is passed through.</summary>
    public string Event { get; }

    /// <summary>The matcher, in Claude Code's syntax (see Remarks); null matches every tool.</summary>
    public string? Matcher { get; }

    /// <summary>The callback that runs when the hook fires.</summary>
    public ClaudeCodeHookCallback Callback { get; }
}

/// <summary>What a <see cref="ClaudeCodeHooks.BeforeTool"/> callback sees.</summary>
/// <param name="ToolName">As Claude Code names it: <c>Read</c>, <c>mcp__aitask__read_source</c>.</param>
/// <param name="Input">The tool's arguments (a copy: change it and return it with <see cref="ClaudeCodeBeforeTool.ChangeInput"/>).</param>
/// <param name="ToolUseId">The id of the model's <c>tool_use</c>.</param>
/// <param name="Raw">The whole hook input.</param>
public sealed record ClaudeCodeToolCall(string ToolName, JObject Input, string? ToolUseId, JObject Raw);

/// <summary>What a <see cref="ClaudeCodeHooks.AfterTool"/> callback sees.</summary>
/// <param name="ToolName">As Claude Code names it.</param>
/// <param name="Input">The arguments the tool ran with (after any change by a <c>PreToolUse</c> hook).</param>
/// <param name="Output">
/// The tool's structured output (<c>tool_response</c>). For <c>Read</c>:
/// <c>{"type":"text","file":{"filePath","content","numLines","startLine","totalLines"}}</c>; for an MCP or in-process tool, the array of content blocks
/// (<c>[{"type":"text","text":"…"}]</c>). Checked with 2.1.325.
/// </param>
/// <param name="ToolUseId">The id of the model's <c>tool_use</c>.</param>
/// <param name="Raw">The whole hook input.</param>
public sealed record ClaudeCodeToolOutput(string ToolName, JObject Input, JToken? Output, string? ToolUseId, JObject Raw)
{
    /// <summary>
    /// A copy of <see cref="Output"/> with <paramref name="map"/> applied to every string in it (property names untouched), or null when nothing changed:
    /// the way to mask text without knowing each tool's shape (for <c>Read</c> it reaches <c>file.content</c>, and <c>filePath</c> too).
    /// </summary>
    public JToken? MapStrings(Func<string, string> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        if (Output == null)
            return null;
        var copy = Output.DeepClone();
        var changed = false;
        IEnumerable<JToken> tokens = copy is JContainer container ? container.DescendantsAndSelf() : [copy];
        foreach (var value in tokens.OfType<JValue>().Where(v => v.Type == JTokenType.String).ToList())
        {
            var before = value.Value<string>()!;
            var after = map(before);
            if (!string.Equals(before, after, StringComparison.Ordinal))
            {
                value.Value = after;
                changed = true;
            }
        }

        return changed ? copy : null;
    }
}

/// <summary>The decision of a <see cref="ClaudeCodeHooks.BeforeTool"/> callback; null lets the call go on under the normal permission rules.</summary>
/// <remarks>
/// There is no "approve": the hook's <c>permissionDecision: "allow"</c> would skip the permission floor of the provider (<c>dontAsk</c> and its rules).
/// A raw <see cref="ClaudeCodeHook"/> can still return it.
/// </remarks>
public sealed class ClaudeCodeBeforeTool
{
    private ClaudeCodeBeforeTool(string? denyReason, JObject? input)
    {
        DenyReason = denyReason;
        UpdatedInput = input;
    }

    /// <summary>The reason given to the model when the call is denied; null when it is not denied.</summary>
    public string? DenyReason { get; }

    /// <summary>The input the tool runs with instead of the original; null when the input is not changed.</summary>
    public JObject? UpdatedInput { get; }

    /// <summary>The tool does not run; the model gets an error result <c>PreToolUse:&lt;tool&gt; hook error: &lt;reason&gt;</c> (2.1.325).</summary>
    public static ClaudeCodeBeforeTool Deny(string reason) => new(string.IsNullOrWhiteSpace(reason) ? "Denied by the host." : reason, null);

    /// <summary>
    /// The tool runs with this input instead (the whole input object: keep the fields that do not change). The permission rules are checked against
    /// it (2.1.325: a <c>Read</c> redirected to another file inside the allowed folders ran under the same rule).
    /// </summary>
    public static ClaudeCodeBeforeTool ChangeInput(JObject input) => new(null, input ?? throw new ArgumentNullException(nameof(input)));

    internal JObject ToOutput()
    {
        var specific = new JObject { ["hookEventName"] = ClaudeCodeHookEvent.PreToolUse };
        if (DenyReason != null)
        {
            specific["permissionDecision"] = "deny";
            specific["permissionDecisionReason"] = DenyReason;
        }
        else if (UpdatedInput != null)
        {
            specific["updatedInput"] = UpdatedInput;
        }

        return new JObject { ["hookSpecificOutput"] = specific };
    }
}

/// <summary>The decision of a <see cref="ClaudeCodeHooks.AfterTool"/> callback; null leaves the output as it is.</summary>
public sealed class ClaudeCodeAfterTool
{
    private ClaudeCodeAfterTool(JToken? output, string? context)
    {
        ReplacedOutput = output;
        AdditionalContext = context;
    }

    /// <summary>The output the model sees instead of the tool's output; null when the output is not replaced.</summary>
    public JToken? ReplacedOutput { get; }

    /// <summary>Text added to the model's context next to the tool result; null or empty adds nothing.</summary>
    public string? AdditionalContext { get; }

    /// <summary>
    /// The model sees <paramref name="output"/> instead of the tool's output (<c>updatedToolOutput</c>). It must have the tool's shape (see
    /// <see cref="ClaudeCodeToolOutput.Output"/>): for a built-in tool the CLI ignores a shape that does not match its schema and keeps the original.
    /// The tool has already run: only what the model sees changes.
    /// </summary>
    public static ClaudeCodeAfterTool ReplaceOutput(JToken output, string? additionalContext = null) =>
        new(output ?? throw new ArgumentNullException(nameof(output)), additionalContext);

    /// <summary>Text added to the model's context next to the tool result (<c>additionalContext</c>).</summary>
    public static ClaudeCodeAfterTool AddContext(string additionalContext) => new(null, additionalContext);

    internal JObject ToOutput()
    {
        var specific = new JObject { ["hookEventName"] = ClaudeCodeHookEvent.PostToolUse };
        if (ReplacedOutput != null)
            specific["updatedToolOutput"] = ReplacedOutput.DeepClone();
        if (!string.IsNullOrEmpty(AdditionalContext))
            specific["additionalContext"] = AdditionalContext;
        return new JObject { ["hookSpecificOutput"] = specific };
    }
}

/// <summary>
/// Claude Code hooks as callbacks of this process, registered with the CLI over the control protocol of the Agent SDK (<c>initialize</c> with
/// <c>hookCallbackIds</c>, then one <c>hook_callback</c> request per firing). No settings file and no script: the callbacks run here.
/// </summary>
/// <remarks>
/// <para>
/// The hooks travel in <c>LlmRequest.Conversation.Metadata[<see cref="Key"/>]</c>, like the activity observer. It is a live object, not serializable:
/// the host puts it there for the step and removes it when the step ends. Without it (or with no hook in it) nothing changes in any mode.
/// With it, the call runs on the interactive transport (<c>--input-format stream-json</c>, stdin open) in every <see cref="ToolMode"/>, and
/// <c>OutputMode</c> is <see cref="OutputMode.Stream"/>. In <see cref="ToolMode.Tags"/> Claude Code has no tools, so tool hooks never fire.
/// </para>
/// <para>
/// A callback that throws, or that does not answer within <see cref="CallbackTimeout"/>, is answered with "no opinion" (logged as a warning) and the
/// call goes on. Callbacks may run concurrently (one per firing); do not change <see cref="Hooks"/> while a call runs.
/// </para>
/// </remarks>
public sealed class ClaudeCodeHooks
{
    /// <summary>Key of <c>ConversationContext.Metadata</c> that carries the hooks of the call (an instance of this class).</summary>
    public const string Key = "claude-code.hooks";

    /// <summary>The time a hook callback may take by default, before it is answered with "no opinion": 60 seconds.</summary>
    public static readonly TimeSpan DefaultCallbackTimeout = TimeSpan.FromSeconds(60);

    private readonly List<ClaudeCodeHook> _hooks = [];

    /// <summary>The hooks of this instance, in the order they were added.</summary>
    public IReadOnlyList<ClaudeCodeHook> Hooks => _hooks;

    /// <summary>
    /// How long a callback may take before it is answered with "no opinion" (60 s by default). The CLI is told to wait a little longer, so its own
    /// time-out (which would deny a <c>PreToolUse</c> or block a prompt) never comes first.
    /// </summary>
    public TimeSpan CallbackTimeout { get; init; } = DefaultCallbackTimeout;

    /// <summary>Adds a hook and returns this instance, so calls can be chained.</summary>
    /// <param name="hook">The hook to add.</param>
    /// <returns>This instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="hook"/> is null.</exception>
    public ClaudeCodeHooks Add(ClaudeCodeHook hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        _hooks.Add(hook);
        return this;
    }

    /// <summary>Adds a hook for an event, with an optional matcher and its callback.</summary>
    /// <param name="hookEvent">The event name (see <see cref="ClaudeCodeHookEvent"/>); an unknown name is passed through.</param>
    /// <param name="matcher">The matcher (see <see cref="ClaudeCodeHook"/>); null matches every tool.</param>
    /// <param name="callback">The callback that runs when the hook fires.</param>
    /// <returns>This instance.</returns>
    /// <exception cref="ArgumentException"><paramref name="hookEvent"/> is empty or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="hookEvent"/> or <paramref name="callback"/> is null.</exception>
    public ClaudeCodeHooks Add(string hookEvent, string? matcher, ClaudeCodeHookCallback callback) => Add(new ClaudeCodeHook(hookEvent, callback, matcher));

    /// <summary>A <c>PreToolUse</c> hook: deny the call, change its input, or (null) let it go on.</summary>
    public ClaudeCodeHooks BeforeTool(string? matcher, Func<ClaudeCodeToolCall, CancellationToken, Task<ClaudeCodeBeforeTool?>> decide)
    {
        ArgumentNullException.ThrowIfNull(decide);
        return Add(ClaudeCodeHookEvent.PreToolUse, matcher, async (input, ct) =>
        {
            var call = new ClaudeCodeToolCall(
                input["tool_name"]?.Value<string>() ?? "",
                input["tool_input"] is JObject args ? (JObject)args.DeepClone() : [],
                input["tool_use_id"]?.Value<string>(),
                input);
            return (await decide(call, ct))?.ToOutput();
        });
    }

    /// <summary>A <c>PostToolUse</c> hook: replace what the model sees, add context, or (null) leave it.</summary>
    public ClaudeCodeHooks AfterTool(string? matcher, Func<ClaudeCodeToolOutput, CancellationToken, Task<ClaudeCodeAfterTool?>> decide)
    {
        ArgumentNullException.ThrowIfNull(decide);
        return Add(ClaudeCodeHookEvent.PostToolUse, matcher, async (input, ct) =>
        {
            var output = new ClaudeCodeToolOutput(
                input["tool_name"]?.Value<string>() ?? "",
                input["tool_input"] is JObject args ? (JObject)args.DeepClone() : [],
                input["tool_response"],
                input["tool_use_id"]?.Value<string>(),
                input);
            return (await decide(output, ct))?.ToOutput();
        });
    }

    /// <summary>The hooks of a request, or null when it carries none.</summary>
    internal static ClaudeCodeHooks? From(LlmRequest request) =>
        request.Conversation?.Metadata.GetValueOrDefault(Key) is ClaudeCodeHooks { Hooks.Count: > 0 } hooks ? hooks : null;
}

/// <summary>
/// The hooks of one run: builds the <c>initialize</c> request that registers them and answers the CLI's <c>hook_callback</c> requests. One instance per
/// process (the callback ids are the run's). Thread safety: <see cref="HandleAsync"/> and <see cref="Cancel"/> may run concurrently.
/// </summary>
internal sealed class ClaudeCodeHookDispatcher
{
    /// <summary>Seconds the CLI is told to wait beyond <see cref="ClaudeCodeHooks.CallbackTimeout"/>, so this side answers first.</summary>
    internal const int CliTimeoutMarginSeconds = 10;

    private readonly Dictionary<string, ClaudeCodeHook> _byId = new(StringComparer.Ordinal);
    private readonly List<(string Id, ClaudeCodeHook Hook)> _ordered = [];
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _cancelled = new(StringComparer.Ordinal);
    private readonly ILogger _logger;
    private int _calls;
    private int _failures;

    public ClaudeCodeHookDispatcher(ClaudeCodeHooks hooks, ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        CallbackTimeout = hooks.CallbackTimeout > TimeSpan.Zero ? hooks.CallbackTimeout : ClaudeCodeHooks.DefaultCallbackTimeout;
        // A snapshot: a host that changes the list during the call does not change what this run registered.
        foreach (var hook in hooks.Hooks.ToList())
        {
            var id = "hook_" + _ordered.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _byId[id] = hook;
            _ordered.Add((id, hook));
        }
    }

    public TimeSpan CallbackTimeout { get; }

    public int Count => _ordered.Count;

    /// <summary><c>hook_callback</c> requests answered.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Of <see cref="Calls"/>, those answered with "no opinion" because the callback threw or ran out of time.</summary>
    public int Failures => Volatile.Read(ref _failures);

    /// <summary>
    /// The <c>initialize</c> control request: one matcher entry per hook, each with its own callback id and a <c>timeout</c> (seconds) a little longer than
    /// <see cref="CallbackTimeout"/>. The shape of the Agent SDK (<c>_internal/query.py</c>), checked with 2.1.325.
    /// </summary>
    public string InitializeRequest(string requestId)
    {
        var timeout = (int)Math.Ceiling(CallbackTimeout.TotalSeconds) + CliTimeoutMarginSeconds;
        var config = new JObject();
        foreach (var (id, hook) in _ordered)
        {
            if (config[hook.Event] is not JArray entries)
                config[hook.Event] = entries = [];
            entries.Add(new JObject
            {
                ["matcher"] = hook.Matcher,
                ["hookCallbackIds"] = new JArray(id),
                ["timeout"] = timeout
            });
        }

        return new JObject
        {
            ["type"] = "control_request",
            ["request_id"] = requestId,
            ["request"] = new JObject { ["subtype"] = "initialize", ["hooks"] = config }
        }.ToString(Formatting.None);
    }

    /// <summary>
    /// Answers a <c>hook_callback</c> request: the callback's output, or <c>{}</c> ("no opinion") when it returns null, throws or runs out of time.
    /// Returns null when the CLI cancelled the request (nobody reads the answer); throws <see cref="OperationCanceledException"/> only when
    /// <paramref name="cancellationToken"/> ends the call.
    /// </summary>
    public async Task<string?> HandleAsync(string requestId, JObject request, CancellationToken cancellationToken)
    {
        var callbackId = request["callback_id"]?.Value<string>() ?? "";
        if (!_byId.TryGetValue(callbackId, out var hook))
            return ClaudeCodeInProcessServer.Error(requestId, $"No hook callback found for ID: {callbackId}");

        var input = request["input"] as JObject ?? [];
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        call.CancelAfter(CallbackTimeout);
        _inFlight[requestId] = call;
        var cancelledByCli = false;
        JObject? output = null;
        try
        {
            output = await hook.Callback(input, call.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_cancelled.ContainsKey(requestId))
        {
            cancelledByCli = true;
        }
        catch (OperationCanceledException) when (call.IsCancellationRequested)
        {
            Interlocked.Increment(ref _failures);
            _logger.LogWarning("claude-code (hooks): the {Event} callback {CallbackId} did not answer within {Seconds} s; answered with no opinion.",
                hook.Event, callbackId, CallbackTimeout.TotalSeconds);
        }
        catch (Exception ex)
        {
            // Only the event, the id and the message: the input may carry what the tool read.
            Interlocked.Increment(ref _failures);
            _logger.LogWarning("claude-code (hooks): the {Event} callback {CallbackId} threw ({Error}: {Message}); answered with no opinion.",
                hook.Event, callbackId, ex.GetType().Name, ex.Message);
        }
        finally
        {
            _inFlight.TryRemove(requestId, out _);
            _cancelled.TryRemove(requestId, out _);
        }

        if (cancelledByCli)
            return null;
        Interlocked.Increment(ref _calls);
        return ClaudeCodeInProcessServer.Success(requestId, output ?? []);
    }

    /// <summary>A <c>control_cancel_request</c> (the CLI's own time-out): cancels the callback of that request if it is still running.</summary>
    public bool Cancel(string requestId)
    {
        if (!_inFlight.TryGetValue(requestId, out var running))
            return false;
        _cancelled[requestId] = true;
        try
        {
            running.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // it finished meanwhile
        }

        _logger.LogDebug("claude-code (hooks): the CLI cancelled the hook callback request {RequestId}.", requestId);
        return true;
    }

    /// <summary>Whether any hook is for a tool event (they never fire in <see cref="ToolMode.Tags"/>).</summary>
    public static bool HasToolHooks(ClaudeCodeHooks hooks) =>
        hooks.Hooks.Any(h => ClaudeCodeHookEvent.ToolEvents.Contains(h.Event, StringComparer.Ordinal));
}
