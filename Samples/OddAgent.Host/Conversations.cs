using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace OddAgent.Host;

/// <summary>The command the agent asked permission for, as the host remembers it between turns.</summary>
/// <param name="Command">Executable name.</param>
/// <param name="Args">Arguments the agent wanted to pass.</param>
/// <param name="Reason">Why, in the agent's words (untrusted text).</param>
/// <param name="RequestedAt">When it was asked.</param>
public sealed record PendingPermission(string Command, IReadOnlyList<string> Args, string? Reason, DateTimeOffset RequestedAt);

/// <summary>A run stopped by a <c>SuspendStep</c>: its context (live, or only on disk after a restart) and what it asked.</summary>
public sealed class SuspendedRun
{
    /// <summary>The <c>idContexto</c> the client sends to resume: the context's correlation id.</summary>
    public required string ContextId { get; init; }

    /// <summary>The live context; null after a restart until it is restored from disk.</summary>
    public PipelineContext? Context { get; set; }

    /// <summary>The question of the suspension.</summary>
    public string? Question { get; init; }

    /// <summary>What the suspension offers to review (the options), as JSON text.</summary>
    public string? OptionsJson { get; init; }
}

/// <summary>
/// One conversation: the keys the workflow keeps between turns, what is pending (a permission, a suspended run), the accumulated cost and the
/// event feed. One turn runs at a time (<see cref="TryBeginTurn"/>).
/// </summary>
public sealed class Conversation(string id, DateTimeOffset now, int feedCapacity)
{
    private int _busy;

    /// <summary>The <c>idConversacion</c>.</summary>
    public string Id { get; } = id;

    /// <summary>When it was created.</summary>
    public DateTimeOffset CreatedAt { get; init; } = now;

    /// <summary>Last time a turn started or ended; the TTL counts from here.</summary>
    public DateTimeOffset LastActivity { get; set; } = now;

    /// <summary>Cost of all its turns in USD.</summary>
    public decimal CostUsd { get; set; }

    /// <summary>Turns completed.</summary>
    public int Turns { get; set; }

    /// <summary>JSON keys the workflow stored with <c>context.set</c>, carried to the next turn's new context.</summary>
    public Dictionary<string, JToken> Keys { get; set; } = [];

    /// <summary>The permission waiting for an answer; null if none.</summary>
    public PendingPermission? Pending { get; set; }

    /// <summary>Command names the user denied: the denial lasts the whole conversation (it is saved with it) until the user grants that name.</summary>
    public HashSet<string> Denied { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The suspended run waiting for an answer; null if none.</summary>
    public SuspendedRun? Suspended { get; set; }

    /// <summary>The events of the conversation.</summary>
    public EventFeed Feed { get; } = new(feedCapacity);

    /// <summary>True while a turn runs.</summary>
    public bool Busy => Volatile.Read(ref _busy) == 1;

    /// <summary>Claims the conversation for a turn; false when another one is running.</summary>
    public bool TryBeginTurn() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;

    /// <summary>Releases the claim.</summary>
    public void EndTurn() => Volatile.Write(ref _busy, 0);
}

/// <summary>A refusal the HTTP layer turns into a status code and an error body.</summary>
public sealed class HostException(int status, string code, string message, object? extra = null) : Exception(message)
{
    /// <summary>HTTP status.</summary>
    public int Status { get; } = status;

    /// <summary>Stable machine-readable code.</summary>
    public string Code { get; } = code;

    /// <summary>Extra fields for the error body (for example the pending permission).</summary>
    public object? Extra { get; } = extra;
}

/// <summary>
/// The conversations in memory (bounded, with a TTL) and, when a folder is configured, on disk: <c>&lt;id&gt;.json</c> per conversation and
/// <c>&lt;id&gt;.context.json</c> for a suspended run. Nothing live and no secret is written (the context is saved without the allow list,
/// tool options and turn state, which <see cref="OddRuntime.PrepareContext"/> attaches again).
/// </summary>
public sealed partial class ConversationStore
{
    private static readonly string[] LiveKeys = [OddContextKeys.AllowList, OddContextKeys.ToolOptions, OddContextKeys.TurnState];

    private readonly ConcurrentDictionary<string, Conversation> _byId = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly ResolvedHostOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<ConversationStore> _logger;
    private readonly SecretRedactor? _redactor;

    /// <summary>Creates the store; with a persistence folder it loads what an earlier process left there.</summary>
    /// <param name="options">Resolved host options.</param>
    /// <param name="clock">Clock for the TTL.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="redactor">Masks secrets in what is written to disk (the stored context of a suspended run holds step results: model and tool output).</param>
    public ConversationStore(ResolvedHostOptions options, TimeProvider clock, ILogger<ConversationStore> logger, SecretRedactor? redactor = null)
    {
        _options = options;
        _clock = clock;
        _logger = logger;
        _redactor = redactor;
        if (options.PersistenceDir is { } dir)
        {
            Directory.CreateDirectory(dir);
            LoadAll(dir);
        }
    }

    /// <summary>Current time of the store's clock.</summary>
    public DateTimeOffset Now => _clock.GetUtcNow();

    /// <summary>Conversations in memory.</summary>
    public int Count => _byId.Count;

    /// <summary>Creates a conversation, after dropping the expired ones. 503 when the limit is reached.</summary>
    public Conversation Create()
    {
        Purge();
        lock (_gate)
        {
            if (_byId.Count >= _options.MaxConversations)
            {
                throw new HostException(503, "too_many_conversations", $"The host keeps at most {_options.MaxConversations} conversations and all are active; try again later.");
            }

            Conversation conversation = new(Guid.NewGuid().ToString("N"), _clock.GetUtcNow(), _options.MaxEventBuffer);
            _byId[conversation.Id] = conversation;
            return conversation;
        }
    }

    /// <summary>The conversation with that id, or null.</summary>
    public Conversation? Find(string? id) => id is not null && _byId.TryGetValue(id, out Conversation? c) ? c : null;

    /// <summary>The conversation that has a suspended run with that context id, or null.</summary>
    public Conversation? FindByContext(string? contextId)
        => contextId is null ? null : _byId.Values.FirstOrDefault(c => c.Suspended?.ContextId == contextId);

    /// <summary>Drops the conversations idle longer than the TTL (never one with a turn running), with their files. Returns how many.</summary>
    public int Purge()
    {
        DateTimeOffset limit = _clock.GetUtcNow() - _options.ConversationTtl;
        int removed = 0;
        foreach (Conversation conversation in _byId.Values.Where(c => !c.Busy && c.LastActivity < limit).ToList())
        {
            if (Remove(conversation))
            {
                removed++;
            }
        }

        return removed;
    }

    /// <summary>Removes a conversation (memory and disk), closes its feed and releases its suspended context. False if a turn is running.</summary>
    public bool Remove(Conversation conversation)
    {
        if (!conversation.TryBeginTurn())
        {
            return false;
        }

        _byId.TryRemove(conversation.Id, out _);
        conversation.Feed.Complete();
        ReleaseContext(conversation.Suspended);
        conversation.Suspended = null;
        DeleteFiles(conversation.Id);
        return true;
    }

    /// <summary>Closes the event channel of a context the host no longer needs.</summary>
    public static void ReleaseContext(SuspendedRun? run)
    {
        if (run?.Context is { } context)
        {
            ReleaseContext(context);
            run.Context = null;
        }
    }

    /// <summary>Closes the event channel of a finished context (events already sent are delivered first).</summary>
    public static void ReleaseContext(PipelineContext context)
    {
        if (context.EventChannel is IAsyncDisposable disposable)
        {
            disposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    // ── persistence ──────────────────────────────────────────────────────────

    /// <summary>Saves the conversation (no-op without a persistence folder). Failures are logged: the turn already happened.</summary>
    public void Save(Conversation conversation)
    {
        if (_options.PersistenceDir is not { } dir)
        {
            return;
        }

        try
        {
            JObject keys = [];
            foreach ((string key, JToken value) in conversation.Keys)
            {
                keys[key] = value.DeepClone();
            }

            JObject document = new()
            {
                ["version"] = 1,
                ["id"] = conversation.Id,
                ["createdAt"] = conversation.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
                ["lastActivityAt"] = conversation.LastActivity.ToString("O", CultureInfo.InvariantCulture),
                ["costUsd"] = conversation.CostUsd,
                ["turns"] = conversation.Turns,
                ["denied"] = new JArray(conversation.Denied.Order(StringComparer.OrdinalIgnoreCase)),
                ["keys"] = keys,
                ["pendingPermission"] = conversation.Pending is { } p
                    ? new JObject
                    {
                        ["command"] = p.Command,
                        ["args"] = new JArray(p.Args),
                        ["reason"] = p.Reason,
                        ["requestedAt"] = p.RequestedAt.ToString("O", CultureInfo.InvariantCulture)
                    }
                    : null,
                ["suspended"] = conversation.Suspended is { } s
                    ? new JObject { ["contextId"] = s.ContextId, ["question"] = s.Question, ["options"] = s.OptionsJson }
                    : null
            };
            WriteAtomic(PathOf(dir, conversation.Id, ".json"), _redactor?.Redact(document.ToString()) ?? document.ToString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not save conversation {Id}", conversation.Id);
        }
    }

    /// <summary>Saves the context of a suspended run without live objects. Returns false (and logs) when it cannot be stored.</summary>
    public bool SaveContext(string conversationId, PipelineContext context)
    {
        if (_options.PersistenceDir is not { } dir)
        {
            return false;
        }

        Dictionary<string, object?> removed = [];
        try
        {
            foreach (string key in LiveKeys)
            {
                if (context.Metadata.TryRemove(key, out object? value))
                {
                    removed[key] = value;
                }
            }

            string serialized = PipelineContextSerializer.Serialize(context);
            WriteAtomic(PathOf(dir, conversationId, ".context.json"), _redactor?.Redact(serialized) ?? serialized);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            _logger.LogWarning(e, "Could not save the suspended context of conversation {Id}; it stays in memory only", conversationId);
            return false;
        }
        finally
        {
            foreach ((string key, object? value) in removed)
            {
                context.Metadata[key] = value;
            }
        }
    }

    /// <summary>Restores the suspended context of a conversation from disk onto <paramref name="target"/> (a fresh context of this process); null when there is none or it cannot be read.</summary>
    public PipelineContext? LoadContext(string conversationId, PipelineContext target)
    {
        if (_options.PersistenceDir is not { } dir)
        {
            return null;
        }

        string path = PathOf(dir, conversationId, ".context.json");
        try
        {
            return File.Exists(path) ? PipelineContextSerializer.Deserialize(File.ReadAllText(path), target) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or Newtonsoft.Json.JsonException)
        {
            _logger.LogWarning(e, "Could not restore the suspended context of conversation {Id}", conversationId);
            return null;
        }
    }

    /// <summary>Deletes the stored context of a conversation, if any.</summary>
    public void DeleteContext(string conversationId)
    {
        if (_options.PersistenceDir is { } dir)
        {
            TryDelete(PathOf(dir, conversationId, ".context.json"));
        }
    }

    private void DeleteFiles(string conversationId)
    {
        if (_options.PersistenceDir is { } dir)
        {
            TryDelete(PathOf(dir, conversationId, ".json"));
            TryDelete(PathOf(dir, conversationId, ".context.json"));
        }
    }

    private void LoadAll(string dir)
    {
        foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
        {
            string name = Path.GetFileName(file);
            if (name.EndsWith(".context.json", StringComparison.Ordinal) || !IdPattern().IsMatch(Path.GetFileNameWithoutExtension(file)))
            {
                continue;
            }

            try
            {
                JObject document = JObject.Parse(File.ReadAllText(file));
                string id = (string)document["id"]!;
                if (id != Path.GetFileNameWithoutExtension(file) || _byId.Count >= _options.MaxConversations)
                {
                    continue;
                }

                DateTimeOffset last = DateTimeOffset.Parse((string)document["lastActivityAt"]!, CultureInfo.InvariantCulture);
                if (last < _clock.GetUtcNow() - _options.ConversationTtl)
                {
                    DeleteFiles(id);
                    continue;
                }

                Conversation conversation = new(id, DateTimeOffset.Parse((string)document["createdAt"]!, CultureInfo.InvariantCulture), _options.MaxEventBuffer)
                {
                    LastActivity = last,
                    CostUsd = (decimal)document["costUsd"]!,
                    Turns = (int)document["turns"]!,
                    Keys = ((JObject)document["keys"]!).Properties().ToDictionary(p => p.Name, p => p.Value)
                };
                if (document["denied"] is JArray denied)
                {
                    foreach (JToken deniedName in denied)
                    {
                        conversation.Denied.Add((string)deniedName!);
                    }
                }

                if (document["pendingPermission"] is JObject p)
                {
                    conversation.Pending = new PendingPermission(
                        (string)p["command"]!, [.. ((JArray)p["args"]!).Select(a => (string)a!)], (string?)p["reason"],
                        DateTimeOffset.Parse((string)p["requestedAt"]!, CultureInfo.InvariantCulture));
                }

                if (document["suspended"] is JObject s)
                {
                    conversation.Suspended = new SuspendedRun { ContextId = (string)s["contextId"]!, Question = (string?)s["question"], OptionsJson = (string?)s["options"] };
                }

                _byId[id] = conversation;
            }
            catch (Exception e) when (e is IOException or Newtonsoft.Json.JsonException or FormatException or InvalidCastException or NullReferenceException or ArgumentException)
            {
                _logger.LogWarning(e, "Skipping the unreadable conversation file {File}", name);
            }
        }
    }

    private static string PathOf(string dir, string id, string suffix)
    {
        // Ids are minted by the host; a name that is not one never reaches the file system.
        if (!IdPattern().IsMatch(id))
        {
            throw new ArgumentException("Not a conversation id.", nameof(id));
        }

        return Path.Combine(dir, id + suffix);
    }

    private static void WriteAtomic(string path, string text)
    {
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllText(temp, text);
            if (!OperatingSystem.IsWindows())
            {
                // Owner only where the system has file modes (on Windows the folder inherits the ACL of its parent: keep it in a private location).
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left behind; the next purge or start-up will try again.
        }
    }

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex IdPattern();
}
