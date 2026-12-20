using System.Collections.Concurrent;
using System.Text.Json;
using AITaskAgent.LLM.Conversation.Context;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.ClaudeCode;

/// <summary>One session this service created under <see cref="SessionMode.Conversation"/>.</summary>
/// <param name="Id">Session id (a GUID the service chose).</param>
/// <param name="Created">When the first call that used it succeeded.</param>
/// <param name="LastUsed">When the last call that used it succeeded (refreshed at most every few minutes).</param>
/// <param name="ConfigDir"><c>CLAUDE_CONFIG_DIR</c> the calls ran with; null: the default (<c>~/.claude</c>).</param>
internal sealed record ClaudeCodeIndexedSession(string Id, DateTimeOffset Created, DateTimeOffset LastUsed, string? ConfigDir);

/// <summary>
/// The sessions this service created by conversation, kept in <c>&lt;temp folder&gt;/sessions.json</c> so that only those are ever deleted
/// (never another session of the user). Tolerant: a missing or corrupt file is an empty index (a warning for the corrupt one). Written atomically
/// (temp file and move) under a lock file shared by every process; a lock that cannot be taken in a few seconds skips the operation instead of waiting.
/// Nothing here throws: a failure is a log line.
/// </summary>
internal sealed class ClaudeCodeSessionIndex
{
    public const string FileName = "sessions.json";
    private const string LockFileName = "sessions.json.lock";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SweepEvery = TimeSpan.FromHours(1);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> LastSweeps = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _folder;
    private readonly ILogger? _logger;
    private readonly Func<DateTimeOffset> _now;

    public ClaudeCodeSessionIndex(string folder, ILogger? logger = null, Func<DateTimeOffset>? now = null)
    {
        _folder = folder;
        _logger = logger;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>The folder of the temp files of a call: the setting, or <c>%TEMP%/aitask-claude-code</c>.</summary>
    public static string TempRoot(string? tempDirectory) =>
        tempDirectory is { Length: > 0 } ? tempDirectory : Path.Combine(Path.GetTempPath(), "aitask-claude-code");

    private string IndexPath => Path.Combine(_folder, FileName);

    /// <summary>Records a successful call of the session: adds it, or refreshes its last use when the recorded one is not recent.</summary>
    public void Touch(string id, string? configDir)
    {
        if (!Guid.TryParseExact(id, "D", out _))
            return;
        Run(sessions =>
        {
            var now = _now();
            var at = sessions.FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                sessions.Add(new ClaudeCodeIndexedSession(id, now, now, configDir));
                return true;
            }

            if (now - sessions[at].LastUsed < TouchEvery && sessions[at].ConfigDir == configDir)
                return false;
            sessions[at] = sessions[at] with { LastUsed = now, ConfigDir = configDir };
            return true;
        }, "record the session");
    }

    /// <summary>
    /// Deletes the sessions of the index unused for longer than <paramref name="retention"/> and drops them from it. At most once an hour per
    /// folder and process, and the first time. Only sessions of the index: nothing else in the Claude folder is touched.
    /// </summary>
    public void SweepIfDue(TimeSpan retention, IReadOnlyDictionary<string, string> environment)
    {
        if (retention <= TimeSpan.Zero)
            return;
        var now = _now();
        var key = Path.GetFullPath(_folder);
        if (LastSweeps.TryGetValue(key, out var last) && now - last < SweepEvery)
            return;
        LastSweeps[key] = now;

        Run(sessions =>
        {
            var changed = false;
            for (var i = sessions.Count - 1; i >= 0; i--)
            {
                if (now - sessions[i].LastUsed <= retention)
                    continue;
                if (DeleteFiles(sessions[i], environment))
                {
                    _logger?.LogDebug("claude-code: session {SessionId} deleted (unused since {LastUsed:u}, retention {Retention}).", sessions[i].Id, sessions[i].LastUsed, retention);
                    sessions.RemoveAt(i);
                    changed = true;
                }
            }

            return changed;
        }, "sweep the old sessions");
    }

    /// <summary>Deletes the session now (its file, even when it is not indexed) and drops it from the index. False only when the file could not be deleted.</summary>
    public bool Forget(string id, IReadOnlyDictionary<string, string> environment)
    {
        var deleted = false;
        Run(sessions =>
        {
            var at = sessions.FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            var entry = at >= 0 ? sessions[at] : new ClaudeCodeIndexedSession(id, default, default, null);
            deleted = DeleteFiles(entry, environment);
            if (at < 0 || !deleted)
                return false;
            sessions.RemoveAt(at);
            return true;
        }, "forget the session");
        return deleted;
    }

    /// <summary>Snapshot of the index (for diagnostics and tests).</summary>
    public IReadOnlyList<ClaudeCodeIndexedSession> Read()
    {
        var sessions = new List<ClaudeCodeIndexedSession>();
        Run(s =>
        {
            sessions.AddRange(s);
            return false;
        }, "read the index");
        return sessions;
    }

    private bool DeleteFiles(ClaudeCodeIndexedSession session, IReadOnlyDictionary<string, string> environment)
    {
        var env = new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase);
        if (session.ConfigDir is { Length: > 0 } dir)
            env["CLAUDE_CONFIG_DIR"] = dir;
        var problems = ClaudeCodeSessionFiles.Delete(session.Id, env);
        foreach (var problem in problems)
            _logger?.LogDebug("claude-code: could not delete the session file of {SessionId}: {Problem}", session.Id, problem);
        return problems.Count == 0;
    }

    /// <summary>Loads the index under the lock, applies <paramref name="change"/> (true: save) and releases. Never throws.</summary>
    private void Run(Func<List<ClaudeCodeIndexedSession>, bool> change, string what)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            using var gate = Acquire();
            if (gate == null)
            {
                _logger?.LogDebug("claude-code: could not {What}: the session index is locked by another process.", what);
                return;
            }

            var sessions = Load();
            if (change(sessions))
                Save(sessions);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "claude-code: could not {What}.", what);
        }
    }

    private FileStream? Acquire()
    {
        var path = Path.Combine(_folder, LockFileName);
        var until = DateTime.UtcNow + LockTimeout;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < until)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow < until)
            {
                Thread.Sleep(25);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private List<ClaudeCodeIndexedSession> Load()
    {
        if (!File.Exists(IndexPath))
            return [];
        try
        {
            var file = JsonSerializer.Deserialize<IndexFile>(File.ReadAllText(IndexPath), Json);
            return file?.Sessions?.Where(s => s is { Id.Length: > 0 }).ToList() ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning("claude-code: the session index {Path} is not readable ({Reason}); it is treated as empty.", IndexPath, ex.Message);
            return [];
        }
    }

    private void Save(List<ClaudeCodeIndexedSession> sessions)
    {
        var temp = IndexPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new IndexFile { Sessions = sessions }, Json));
            File.Move(temp, IndexPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class IndexFile
    {
        public int Version { get; set; } = 1;
        public List<ClaudeCodeIndexedSession>? Sessions { get; set; }
    }
}

/// <summary>Host-facing operations on the sessions the <c>claude-code</c> provider creates under <see cref="SessionMode.Conversation"/>.</summary>
public static class ClaudeCodeSessions
{
    /// <summary>
    /// Deletes now the Claude Code session of a finished conversation: reads the state the provider keeps in
    /// <see cref="ClaudeCodeLlmService.SessionMetadataKey"/>, deletes the session file, drops it from the index and removes the key.
    /// No effect (false) when the conversation has no session state. Best effort: a file that cannot be deleted stays for the retention sweep
    /// and the key is removed anyway (the conversation must not resume a session being discarded).
    /// </summary>
    /// <param name="conversation">The conversation that owned the session.</param>
    /// <param name="tempDirectory">The <c>TempDirectory</c> option the profile ran with; null: the default folder.</param>
    /// <param name="logger">Optional, for the Debug lines.</param>
    public static bool Forget(ConversationContext? conversation, string? tempDirectory = null, ILogger? logger = null)
    {
        if (conversation == null)
            return false;
        var forgotten = Forget(conversation.Metadata.GetValueOrDefault(ClaudeCodeLlmService.SessionMetadataKey) as string, tempDirectory, logger);
        if (forgotten)
            conversation.Metadata.Remove(ClaudeCodeLlmService.SessionMetadataKey);
        return forgotten;
    }

    /// <summary>
    /// The same for a state string a host kept apart from the conversation (the value of <see cref="ClaudeCodeLlmService.SessionMetadataKey"/>):
    /// deletes the session file and drops it from the index. False when the text is not a session state.
    /// </summary>
    public static bool Forget(string? sessionState, string? tempDirectory = null, ILogger? logger = null)
    {
        if (ClaudeCodeSessionState.Parse(sessionState) is not { } state)
            return false;
        try
        {
            var environment = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir
                ? new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = dir }
                : new Dictionary<string, string>();
            new ClaudeCodeSessionIndex(ClaudeCodeSessionIndex.TempRoot(tempDirectory), logger).Forget(state.Id, environment);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "claude-code: could not forget the session {SessionId}.", state.Id);
        }

        return true;
    }
}
