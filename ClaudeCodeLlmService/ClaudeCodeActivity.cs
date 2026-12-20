namespace AITaskAgent.ClaudeCode;

/// <summary>Who serves a tool Claude Code called, as seen from the provider.</summary>
public enum ClaudeCodeToolOrigin
{
    /// <summary>A built-in tool of Claude Code (<c>Read</c>, <c>Grep</c>, <c>PowerShell</c>...): Claude Code runs it inside the call.</summary>
    ClaudeCode,

    /// <summary>
    /// A framework tool of the request, served by the in-process server of <c>ToolMode.InProcess</c> (<c>mcp__&lt;server&gt;__&lt;tool&gt;</c>): the provider
    /// returns the call to the framework, whose loop runs it and publishes its own events.
    /// </summary>
    Framework,

    /// <summary>A tool of an external MCP server of the configuration (<c>McpServers</c>, <c>McpConfig</c>): Claude Code runs it inside the call.</summary>
    ExternalMcp,

    /// <summary>
    /// <c>ToolMode.InProcess</c>: the bare name of a framework tool (<c>read_source</c> instead of <c>mcp__aitask__read_source</c>). Claude Code has no tool by
    /// that name and answers with an error; nothing ran.
    /// </summary>
    MisnamedFramework
}

/// <summary>A tool Claude Code started inside a call (a <c>tool_use</c> block of the stream).</summary>
/// <param name="Id">The block id that pairs it with its result.</param>
/// <param name="Name">The tool name as Claude Code reports it (<c>Read</c>, <c>mcp__graph__graph_health</c>).</param>
/// <param name="InputJson">The arguments as compact JSON.</param>
/// <param name="ParentToolUseId">The call of the sub-agent that made this one, null for the main loop.</param>
public sealed record ClaudeCodeToolUse(string Id, string Name, string InputJson, string? ParentToolUseId)
{
    /// <summary>Who serves the tool (see <see cref="ClaudeCodeToolOrigin"/>); <see cref="ClaudeCodeToolOrigin.ClaudeCode"/> when not set.</summary>
    public ClaudeCodeToolOrigin Origin { get; init; }

    /// <summary>With <see cref="ClaudeCodeToolOrigin.ExternalMcp"/>, the name of the MCP server (<c>graph</c> for <c>mcp__graph__graph_health</c>); null otherwise.</summary>
    public string? McpServer { get; init; }

    /// <summary>
    /// <see cref="Origin"/> is <see cref="ClaudeCodeToolOrigin.Framework"/>: the call was returned to the framework, whose loop runs the tool and publishes
    /// its own events (<c>ToolStartedEvent</c>/<c>ToolCompletedEvent</c>), so a host that turns this activity into events can skip it. Setting it sets the origin.
    /// </summary>
    public bool InProcess
    {
        get => Origin == ClaudeCodeToolOrigin.Framework;
        init
        {
            if (value)
                Origin = ClaudeCodeToolOrigin.Framework;
            else if (Origin == ClaudeCodeToolOrigin.Framework)
                Origin = ClaudeCodeToolOrigin.ClaudeCode;
        }
    }

    /// <summary>
    /// <see cref="Origin"/> is <see cref="ClaudeCodeToolOrigin.MisnamedFramework"/>: Claude Code answered with an unknown-tool error and nothing ran, so a host
    /// should not count it as a query. The model usually retries with the right name. Setting it sets the origin.
    /// </summary>
    public bool Misnamed
    {
        get => Origin == ClaudeCodeToolOrigin.MisnamedFramework;
        init
        {
            if (value)
                Origin = ClaudeCodeToolOrigin.MisnamedFramework;
            else if (Origin == ClaudeCodeToolOrigin.MisnamedFramework)
                Origin = ClaudeCodeToolOrigin.ClaudeCode;
        }
    }
}

/// <summary>The result of a tool Claude Code ran inside a call (a <c>tool_result</c> block of the stream), complete and untruncated.</summary>
/// <param name="ToolUseId">The id of the paired <see cref="ClaudeCodeToolUse"/>.</param>
/// <param name="Name">Name of the paired call; empty when the call was not seen.</param>
/// <param name="InputJson">Arguments of the paired call; empty when the call was not seen.</param>
/// <param name="Content">The text of the result; array content is joined with line breaks and non-text blocks appear as <c>[type]</c>.</param>
/// <param name="IsError">Whether Claude Code flagged the result as an error (denied permission, unknown tool, failure).</param>
/// <param name="Elapsed">Time between seeing the call and seeing its result in the stream (for a framework tool, the framework's round included).</param>
/// <param name="ParentToolUseId">The call of the sub-agent that produced it, null for the main loop.</param>
public sealed record ClaudeCodeToolResult(
    string ToolUseId, string Name, string InputJson, string Content, bool IsError, TimeSpan Elapsed, string? ParentToolUseId)
{
    /// <summary>Who served the tool (see <see cref="ClaudeCodeToolUse.Origin"/>).</summary>
    public ClaudeCodeToolOrigin Origin { get; init; }

    /// <summary>With <see cref="ClaudeCodeToolOrigin.ExternalMcp"/>, the name of the MCP server; null otherwise.</summary>
    public string? McpServer { get; init; }

    /// <summary>The result of a framework tool (see <see cref="ClaudeCodeToolUse.InProcess"/>). Setting it sets the origin.</summary>
    public bool InProcess
    {
        get => Origin == ClaudeCodeToolOrigin.Framework;
        init
        {
            if (value)
                Origin = ClaudeCodeToolOrigin.Framework;
            else if (Origin == ClaudeCodeToolOrigin.Framework)
                Origin = ClaudeCodeToolOrigin.ClaudeCode;
        }
    }

    /// <summary>The result of a call by the bare name of a framework tool (see <see cref="ClaudeCodeToolUse.Misnamed"/>): Claude Code's error. Setting it sets the origin.</summary>
    public bool Misnamed
    {
        get => Origin == ClaudeCodeToolOrigin.MisnamedFramework;
        init
        {
            if (value)
                Origin = ClaudeCodeToolOrigin.MisnamedFramework;
            else if (Origin == ClaudeCodeToolOrigin.MisnamedFramework)
                Origin = ClaudeCodeToolOrigin.ClaudeCode;
        }
    }
}

/// <summary>Receives, live, what Claude Code does inside one call. See <see cref="ClaudeCodeActivity"/> for the conditions.</summary>
public interface IClaudeCodeActivityObserver
{
    /// <summary>Called when Claude Code starts a tool inside a call (a <c>tool_use</c> block of the stream).</summary>
    /// <param name="use">The tool call.</param>
    void OnToolUse(ClaudeCodeToolUse use);

    /// <summary>Called when a tool that Claude Code ran inside a call returns its result (a <c>tool_result</c> block of the stream).</summary>
    /// <param name="result">The result, with the name and arguments of the paired call.</param>
    void OnToolResult(ClaudeCodeToolResult result);

    /// <summary>Called for every non-empty <c>text</c> or <c>thinking</c> block of an assistant line. Optional: the default does nothing.</summary>
    void OnAssistantText(string text, bool isThinking, string? parentToolUseId) { }
}

/// <summary>
/// How a caller observes the tools Claude Code runs inside a call, without the provider depending on the framework core.
/// The observer travels in <c>LlmRequest.Conversation.Metadata[<see cref="ObserverKey"/>]</c>. It is called synchronously on the
/// thread that reads the process output, so it must be fast and must not block. There is activity only with
/// <c>OutputMode.Stream</c> and <c>ToolMode.Native</c> or <c>ToolMode.InProcess</c>; each call carries its <see cref="ClaudeCodeToolOrigin"/>.
/// In <c>ToolMode.InProcess</c> the observer of the request that starts a turn sees the whole turn, also what happens between the invocations of
/// the framework's loop. An observer that throws is dropped for that call (one warning is logged); the call itself is not affected. The provider
/// publishes no framework events: a host adapter does that.
/// </summary>
public static class ClaudeCodeActivity
{
    /// <summary>The key of the observer in <c>LlmRequest.Conversation.Metadata</c>; the value is the observer.</summary>
    public const string ObserverKey = "claude-code.activity-observer";
}
