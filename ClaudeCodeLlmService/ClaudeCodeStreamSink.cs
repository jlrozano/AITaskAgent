using System.Text;
using System.Threading.Channels;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// How the text of one attempt (one process, or one invocation of a live turn) is delivered while it arrives.
/// </summary>
/// <param name="PerMessage">
/// Claude Code has tools of its own in play (built-in tools, MCP servers, the Read of the attachments) or, in process, refuses the framework calls: a
/// message that ends in a tool call is narration and not part of the answer, which is only known when the message closes. The narration goes out as
/// <see cref="LlmStreamChunk.IsThinking"/> when its message closes and the answer in the final chunk.
/// </param>
/// <param name="Tags"><see cref="ToolMode.Tags"/> with framework tools: the live text stops before the first <c>&lt;tool</c> tag (see <see cref="ClaudeCodeTagHoldback"/>).</param>
/// <param name="FrameworkToolPrefix">
/// <see cref="ToolMode.InProcess"/>: the prefix of the framework tools (<c>mcp__&lt;server&gt;__</c>). A message that ends in one of them is the pause of the
/// invocation and its text is part of the answer; null outside that mode.
/// </param>
internal sealed record ClaudeCodeStreamPlan(bool PerMessage, bool Tags, string? FrameworkToolPrefix);

/// <summary>
/// The streaming output of the one core of a call: the stream monitor hands it the <c>stream_event</c> lines that
/// <c>--include-partial-messages</c> adds, and it writes <see cref="LlmStreamChunk"/>s to the channel that
/// <see cref="ClaudeCodeLlmService.InvokeStreamingAsync"/> reads. It only ever emits as content text that is certain to be a prefix of the
/// <see cref="LlmResponse.Content"/> the call returns; the rest goes in the final chunk, which the service builds from the result.
/// </summary>
/// <remarks>
/// <para>
/// Shapes recorded from Claude Code 2.1.325 (2026-11-16): <c>{"type":"stream_event","event":{...},"parent_tool_use_id":null,...}</c>, the event being one of
/// the Messages API stream (<c>message_start</c>, <c>content_block_start</c>, <c>content_block_delta</c> with <c>text_delta</c>, <c>thinking_delta</c>,
/// <c>signature_delta</c> or <c>input_json_delta</c>, <c>content_block_stop</c>, <c>message_delta</c> with <c>stop_reason</c>, <c>message_stop</c>). The
/// <c>assistant</c> line of each block comes before its <c>content_block_stop</c>, and <c>message_delta</c> after the last block. Thinking deltas arrive
/// with empty text.
/// </para>
/// <para>Thread safety: the monitor calls it from the thread that reads stdout; <see cref="Begin"/> from the call's thread. Every member locks.</para>
/// </remarks>
internal sealed class ClaudeCodeStreamSink(ChannelWriter<LlmStreamChunk> writer, ILogger logger)
{
    private readonly Lock _lock = new();
    private readonly StringBuilder _content = new();
    private readonly StringBuilder _message = new();
    private ClaudeCodeStreamPlan _plan = new(PerMessage: true, Tags: false, FrameworkToolPrefix: null);
    private ClaudeCodeTagHoldback? _tags;
    private bool _messageOpen;
    private bool _newTextBlock;
    private bool _attemptHasText;
    private bool _messageHasOtherTool;
    private bool _messageHasFrameworkTool;
    private bool _diverted;
    private bool _thinkingEmitted;
    private int _contentChunks;
    private int _thinkingChunks;

    /// <summary>Whether text already went out as content: from then on the call cannot be repeated without the caller seeing the text twice.</summary>
    public bool HasEmittedContent
    {
        get
        {
            lock (_lock)
                return _content.Length > 0;
        }
    }

    /// <summary>The content emitted so far (the concatenation of the deltas that are not thinking).</summary>
    public string EmittedContent
    {
        get
        {
            lock (_lock)
                return _content.ToString();
        }
    }

    /// <summary>Chunks emitted so far, content and thinking.</summary>
    public (int Content, int Thinking) Chunks
    {
        get
        {
            lock (_lock)
                return (_contentChunks, _thinkingChunks);
        }
    }

    /// <summary>A new attempt (a retry, the second call of the tags mode, a resumed run, an invocation of a live turn): its own message state, same output.</summary>
    public void Begin(ClaudeCodeStreamPlan plan)
    {
        lock (_lock)
        {
            _plan = plan;
            _tags = plan.Tags && !plan.PerMessage ? new ClaudeCodeTagHoldback() : null;
            _message.Clear();
            _messageOpen = false;
            _newTextBlock = false;
            _attemptHasText = false;
            _messageHasOtherTool = false;
            _messageHasFrameworkTool = false;
            _diverted = false;
        }
    }

    /// <summary>One <c>stream_event</c> line of the main loop (those of a sub-agent are left to the activity observer).</summary>
    public void OnStreamEvent(JObject line)
    {
        if (line["parent_tool_use_id"] is { Type: not JTokenType.Null })
            return;
        if (line["event"] is not JObject e)
            return;

        lock (_lock)
        {
            switch (e["type"]?.Value<string>())
            {
                case "message_start":
                    // Live, an attempt has one message (no tools of Claude Code; in process the pause or the end close it). Another one after text went
                    // out (a background sub-agent that prints a second result, a retry inside Claude Code) may replace the answer: it goes by message.
                    if (!_plan.PerMessage && !_diverted && _content.Length > 0)
                        Divert(_messageOpen ? "a new message started before the previous one closed" : "a second message started after text went out");
                    _messageOpen = true;
                    _message.Clear();
                    _messageHasOtherTool = false;
                    _messageHasFrameworkTool = false;
                    break;
                case "content_block_start":
                    switch (e["content_block"]?["type"]?.Value<string>())
                    {
                        case "text":
                            _newTextBlock = true;
                            break;
                        case "tool_use":
                            var name = e["content_block"]?["name"]?.Value<string>() ?? "";
                            if (_plan.FrameworkToolPrefix != null && name.StartsWith(_plan.FrameworkToolPrefix, StringComparison.Ordinal))
                                _messageHasFrameworkTool = true;
                            else
                                _messageHasOtherTool = true;
                            break;
                    }

                    break;
                case "content_block_delta":
                    switch (e["delta"]?["type"]?.Value<string>())
                    {
                        case "text_delta":
                            OnText(e["delta"]?["text"]?.Value<string>());
                            break;
                        case "thinking_delta":
                            // Empty in every stream seen so far: nothing is invented.
                            if (e["delta"]?["thinking"]?.Value<string>() is { Length: > 0 } thinking)
                                EmitThinking(thinking);
                            break;
                    }

                    break;
                case "message_delta":
                    if (e["delta"]?["stop_reason"]?.Value<string>() is { } stop)
                        OnMessageEnd(stop);
                    break;
            }
        }
    }

    private void OnText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        // The blocks of the main loop are joined with a line break, as the monitor joins them for the text of a pause (ClaudeCodeStreamMonitor.TakeText).
        if (_newTextBlock)
        {
            _newTextBlock = false;
            if (_attemptHasText)
                text = "\n" + text;
            _attemptHasText = true;
        }

        if (_plan.PerMessage || _diverted)
        {
            _message.Append(text);
            return;
        }

        var live = _tags == null ? text : _tags.Push(text);
        if (live.Length > 0)
            EmitContent(live);
    }

    private void OnMessageEnd(string stopReason)
    {
        _messageOpen = false;
        var pauses = stopReason == "tool_use" && _messageHasFrameworkTool && !_messageHasOtherTool;
        if (_plan.PerMessage || _diverted)
        {
            // Narration: a message that ends in a call Claude Code runs itself (or a refused one, or a misnamed one) is not part of the answer.
            // The text of the message that pauses or ends the call is the answer, which goes in the final chunk.
            if (stopReason == "tool_use" && !pauses && _message.Length > 0)
                EmitThinking(_message.ToString().TrimStart('\n'));
            _message.Clear();
            return;
        }

        if (stopReason == "tool_use" && !pauses)
            Divert("a message ended in a call that does not pause the call");
    }

    private void Divert(string why)
    {
        _diverted = true;
        logger.LogDebug("claude-code (streaming): {Why}; the rest of the text of this attempt is delivered by message.", why);
    }

    private void EmitContent(string text)
    {
        _content.Append(text);
        _contentChunks++;
        writer.TryWrite(new LlmStreamChunk { Delta = text });
    }

    private void EmitThinking(string text)
    {
        if (text.Length == 0)
            return;
        _thinkingChunks++;
        writer.TryWrite(new LlmStreamChunk { Delta = _thinkingEmitted ? "\n\n" + text : text, IsThinking = true });
        _thinkingEmitted = true;
    }
}

/// <summary>
/// <see cref="ToolMode.Tags"/>: lets through the text that comes before the first tool tag, which is a prefix of the answer the provider returns
/// (<see cref="ClaudeCodeToolTags.Parse"/> trims it and removes the tags). It holds back leading and trailing white space (trimmed from the answer) and
/// any <c>&lt;</c> that may still become <c>&lt;tool</c> once the next piece arrives; once a tag opens (<c>&lt;tool</c> not followed by a word
/// character, the reader's <c>&lt;tool\b</c>) nothing more goes out live.
/// </summary>
internal sealed class ClaudeCodeTagHoldback
{
    private const string Opening = "<tool";
    private readonly StringBuilder _pending = new();
    private bool _started;

    /// <summary>A tag opened: nothing more is let through.</summary>
    public bool Stopped { get; private set; }

    /// <summary>Adds a piece of text and returns what can go out now (possibly empty).</summary>
    public string Push(string text)
    {
        if (Stopped)
            return "";
        _pending.Append(text);
        var pending = _pending.ToString();
        if (!_started)
        {
            pending = pending.TrimStart();
            if (pending.Length == 0)
            {
                _pending.Clear();
                return "";
            }

            _started = true;
        }

        var safe = pending.Length;
        for (var i = pending.IndexOf('<'); i >= 0; i = pending.IndexOf('<', i + 1))
        {
            var rest = pending.Length - i;
            if (rest <= Opening.Length)
            {
                if (Opening.StartsWith(pending[i..], StringComparison.OrdinalIgnoreCase))
                {
                    safe = i; // may still become a tag
                    break;
                }

                continue;
            }

            if (string.Compare(pending, i, Opening, 0, Opening.Length, StringComparison.OrdinalIgnoreCase) == 0
                && pending[i + Opening.Length] is var next && !(char.IsLetterOrDigit(next) || next == '_'))
            {
                Stopped = true;
                safe = i;
                break;
            }
        }

        var emit = pending[..safe].TrimEnd();
        _pending.Clear();
        if (!Stopped)
            _pending.Append(pending, emit.Length, pending.Length - emit.Length);
        return emit;
    }
}
