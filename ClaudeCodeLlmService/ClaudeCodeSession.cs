using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// What a session by conversation (<see cref="SessionMode.Conversation"/>) remembers between calls, kept in
/// <c>ConversationContext.Metadata</c> as one string (the metadata is persisted as JSON and cloned on the surface, so nothing but a string is safe there):
/// <c>v2|&lt;session id&gt;|&lt;last sent hash&gt;|&lt;last user hash&gt;|&lt;system hash&gt;|&lt;cost&gt;</c>.
/// </summary>
/// <param name="Id">Session id (a GUID the service chose).</param>
/// <param name="LastHash">Fingerprint of the last message sent to the session (any role).</param>
/// <param name="LastUserHash">Fingerprint of the last user message sent to the session; empty when none was ever sent.</param>
/// <param name="SystemHash">Fingerprint of the effective system prompt.</param>
/// <param name="Cost">Cumulative <c>total_cost_usd</c> the session reported at the end of the last call; null when it reported none.</param>
internal sealed record ClaudeCodeSessionState(string Id, string LastHash, string LastUserHash, string SystemHash, decimal? Cost)
{
    private const string Version = "v2";

    public string Serialize() => string.Join('|', Version, Id, LastHash, LastUserHash, SystemHash, Cost?.ToString(CultureInfo.InvariantCulture) ?? "");

    /// <summary>The state in a metadata value, or null when there is none or it is not one this version wrote (a <c>v1</c> state included).</summary>
    public static ClaudeCodeSessionState? Parse(object? value)
    {
        if (value is not string text)
            return null;
        var parts = text.Split('|');
        if (parts.Length != 6 || parts[0] != Version || !Guid.TryParseExact(parts[1], "D", out _) || parts[2].Length == 0 || parts[4].Length == 0)
            return null;
        decimal? cost = null;
        if (parts[5].Length > 0)
        {
            if (!decimal.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return null;
            cost = parsed;
        }

        return new ClaudeCodeSessionState(parts[1], parts[2], parts[3], parts[4], cost);
    }

    /// <summary>Stable hash of one message: role, content, name, tool call id and the calls (id, name, arguments).</summary>
    public static string Fingerprint(Message message)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        void Add(string? text)
        {
            var bytes = text == null ? [] : Encoding.UTF8.GetBytes(text);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, text == null ? -1 : bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        Add(message.Role);
        Add(message.Content);
        Add(message.Name);
        Add(message.ToolCallId);
        Add((message.ToolCalls?.Count ?? -1).ToString(CultureInfo.InvariantCulture));
        foreach (var call in message.ToolCalls ?? [])
        {
            Add(call.Id);
            Add(call.Name);
            Add(call.Arguments);
        }

        // Only when there are attachments, so the fingerprint of a message without them is the one earlier versions wrote.
        foreach (var attachment in message.Attachments ?? [])
        {
            Add(attachment.MediaType);
            Add(HashText(attachment.DataBase64));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>The decision of one call under <see cref="SessionMode.Conversation"/>: which session, resumed or new, and what goes on stdin.</summary>
internal sealed class ClaudeCodeSessionRun
{
    private ClaudeCodePrompt.Built _built;
    private readonly ClaudeCodeSessionState? _previous;
    private int _sentFrom;

    private ClaudeCodeSessionRun(ClaudeCodePrompt.Built built, ClaudeCodeSessionState? previous, string id, bool resumed, string prompt, int sentFrom, decimal? priorCost)
    {
        _built = built;
        _previous = previous;
        Id = id;
        Resumed = resumed;
        Prompt = prompt;
        _sentFrom = sentFrom;
        PriorCost = priorCost;
    }

    public string Id { get; private set; }

    /// <summary>The call is a <c>--resume</c> of a session that holds the history up to the new messages.</summary>
    public bool Resumed { get; private set; }

    /// <summary>What goes on stdin: the new messages when resumed, the whole prompt otherwise.</summary>
    public string Prompt { get; private set; }

    /// <summary>Messages of the history that travel in this call.</summary>
    public int Sent => (_built.Turns?.Count ?? 0) - _sentFrom;

    /// <summary>The messages that travel in this call (the attachments of those are saved as files; a resumed session already saw the earlier ones).</summary>
    public IReadOnlyList<Message> SentTurns => [.. (_built.Turns ?? []).Skip(_sentFrom)];

    /// <summary>The cumulative cost the session had reported before this call; null when unknown.</summary>
    public decimal? PriorCost { get; private set; }

    /// <summary>The cumulative cost the session reports after this call (set when the call succeeds).</summary>
    public decimal? ReportedCost { get; set; }

    /// <summary>
    /// Resumes when the history holds a message the session already received followed by an assistant message, and something comes after that
    /// assistant message: first the last message sent (rounds inside a turn), else the last user message sent (between turns, once the framework
    /// compacted the tool traffic away). The session holds more than the history, never less, so only what follows the anchor is sent.
    /// No anchor, nothing new, no state or another system prompt is a new session with the whole prompt.
    /// </summary>
    public static ClaudeCodeSessionRun Decide(ClaudeCodeSessionState? state, ClaudeCodePrompt.Built built, bool tags, ILogger? logger = null)
    {
        var turns = built.Turns ?? [];
        if (state != null)
        {
            if (ClaudeCodeSessionState.HashText(built.System) != state.SystemHash)
            {
                logger?.LogInformation(
                    "claude-code: the system prompt changed since the session {SessionId} was opened; starting a new session with the whole history.", state.Id);
                return New(built, state);
            }

            var anchor = Find(turns, state.LastHash, userOnly: false);
            if (anchor < 0 && state.LastUserHash.Length > 0)
                anchor = Find(turns, state.LastUserHash, userOnly: true);
            if (anchor >= 0 && anchor + 2 < turns.Count)
            {
                var from = anchor + 2; // the assistant message after the anchor is not sent
                var tail = turns.Skip(from).ToList();
                return new ClaudeCodeSessionRun(built, state, state.Id, resumed: true, ClaudeCodePrompt.RenderPrompt(tail, tags, turns, built.Attachments), from, state.Cost);
            }
        }

        return New(built, state);
    }

    /// <summary>The last position whose message has the fingerprint (and is a user message when asked) and is followed by an assistant message; -1 when none.</summary>
    private static int Find(IReadOnlyList<Message> turns, string hash, bool userOnly)
    {
        for (var i = turns.Count - 2; i >= 0; i--)
            if ((!userOnly || turns[i].Role == LlmConstants.MessageRoles.User)
                && turns[i + 1].Role == LlmConstants.MessageRoles.Assistant
                && ClaudeCodeSessionState.Fingerprint(turns[i]) == hash)
                return i;
        return -1;
    }

    private static ClaudeCodeSessionRun New(ClaudeCodePrompt.Built built, ClaudeCodeSessionState? previous) =>
        new(built, previous, Guid.NewGuid().ToString(), resumed: false, built.Prompt, sentFrom: 0, priorCost: null);

    /// <summary>
    /// A live turn of <see cref="ToolMode.InProcess"/> went on over later invocations: the history it ended with (the start plus the tool traffic and
    /// any user message delivered with the results) is what the session received, so the state is written from it.
    /// </summary>
    public void AdvanceTo(ClaudeCodePrompt.Built built) => _built = built;

    /// <summary>The session could not be resumed: a new one with the whole prompt.</summary>
    public void RestartAsNew()
    {
        var fresh = New(_built, _previous);
        Id = fresh.Id;
        Resumed = false;
        Prompt = fresh.Prompt;
        _sentFrom = 0;
        PriorCost = null;
    }

    /// <summary>The state to keep after a successful call: the last message sent and the last user message among those sent (the earlier one when none was).</summary>
    public ClaudeCodeSessionState NextState()
    {
        var turns = _built.Turns ?? [];
        var last = turns.Count > 0 ? ClaudeCodeSessionState.Fingerprint(turns[^1]) : ClaudeCodeSessionState.HashText("");
        var lastUser = Resumed ? _previous?.LastUserHash ?? "" : "";
        for (var i = turns.Count - 1; i >= _sentFrom; i--)
            if (turns[i].Role == LlmConstants.MessageRoles.User)
            {
                lastUser = ClaudeCodeSessionState.Fingerprint(turns[i]);
                break;
            }

        return new ClaudeCodeSessionState(Id, last, lastUser, ClaudeCodeSessionState.HashText(_built.System), ReportedCost);
    }
}
