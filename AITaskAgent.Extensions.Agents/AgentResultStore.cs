using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AITaskAgent.Agents;

/// <summary>
/// Where the coordinator keeps the processes of each conversation (<see cref="AgentConversation"/>) beyond the flow
/// that ran them: a later flow of the same conversation lists and reads the finished ones (read-only), and every
/// process id of the conversation comes from its counter here, so no two flows of it give the same id.
/// </summary>
/// <remarks>
/// <para>
/// The coordinator uses it only when the run has a conversation key set with <see cref="AgentConversation.SetKey"/>;
/// without one, the conversation is the flow and nothing is kept beyond it. It takes the store of
/// <see cref="AgentCoordinatorOptions.ResultStore"/>, else the one of the run's services. A store that fails is logged
/// and the flow goes on as if it had none.
/// </para>
/// <para>
/// Every write (<see cref="SaveAsync"/>, <see cref="NextProcessNumberAsync"/>, <see cref="TouchAsync"/>) is activity of
/// the conversation; <see cref="PurgeAsync"/> removes the conversations without activity since a moment (see
/// <see cref="AgentResultPurgeService"/>, which runs it on <see cref="AgentResultStoreOptions.ResultRetention"/>).
/// </para>
/// </remarks>
public interface IAgentResultStore
{
    /// <summary>Adds the record, or replaces the one with its <see cref="AgentResultRecord.ProcessId"/>; touches the conversation.</summary>
    Task SaveAsync(string conversationId, AgentResultRecord record, CancellationToken cancellationToken = default);

    /// <summary>The record of <paramref name="processId"/> in the conversation, or null.</summary>
    Task<AgentResultRecord?> GetAsync(string conversationId, string processId, CancellationToken cancellationToken = default);

    /// <summary>Every record of the conversation, by process number. Records that cannot be read are left out (with a warning).</summary>
    Task<IReadOnlyList<AgentResultRecord>> ListAsync(string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The next process number of the conversation (the <c>N</c> of <c>p-N</c>): greater than every number it gave
    /// before and than <paramref name="floor"/> (the highest number the caller already uses). Decided atomically;
    /// touches the conversation.
    /// </summary>
    Task<int> NextProcessNumberAsync(string conversationId, int floor = 0, CancellationToken cancellationToken = default);

    /// <summary>Marks activity of the conversation now (it creates nothing if the conversation has no record and no counter).</summary>
    Task TouchAsync(string conversationId, CancellationToken cancellationToken = default);

    /// <summary>Removes every conversation whose last activity is before <paramref name="inactiveBefore"/>; returns how many.</summary>
    Task<int> PurgeAsync(DateTimeOffset inactiveBefore, CancellationToken cancellationToken = default);

    /// <summary>Removes the conversation (its records and its counter); false when it had nothing. For a conversation over for good.</summary>
    Task<bool> RemoveConversationAsync(string conversationId, CancellationToken cancellationToken = default);
}

/// <summary>The retention of an <see cref="IAgentResultStore"/> and how often <see cref="AgentResultPurgeService"/> applies it.</summary>
public sealed class AgentResultStoreOptions
{
    /// <summary>
    /// How long a conversation's processes are kept after its last activity (a process saved, an id given, a flow
    /// started or the principal woken). 24 hours by default. Sliding: any activity starts it again.
    /// </summary>
    public TimeSpan ResultRetention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How often the purge runs, besides once when the host starts. One hour by default.</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
/// <see cref="IAgentResultStore"/> in memory: what <c>AddAgentCoordination()</c> registers by default. It lasts as long as
/// the process; <see cref="AgentResultPurgeService"/> purges it like any other store.
/// </summary>
public sealed class InMemoryAgentResultStore : IAgentResultStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Conversation> _conversations = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    /// <summary>A store with the clock of <paramref name="time"/> (the system's by default).</summary>
    public InMemoryAgentResultStore(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    private sealed class Conversation
    {
        public Dictionary<string, AgentResultRecord> Records { get; } = new(StringComparer.Ordinal);

        public int Counter { get; set; }

        public DateTimeOffset LastActivity { get; set; }
    }

    /// <inheritdoc/>
    public Task SaveAsync(string conversationId, AgentResultRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentNullException.ThrowIfNull(record);
        lock (_lock)
        {
            Conversation conversation = GetOrAdd(conversationId);
            conversation.Records[record.ProcessId] = record;
            conversation.Counter = Math.Max(conversation.Counter, AgentResultRecord.NumberOf(record.ProcessId) ?? 0);
            conversation.LastActivity = _time.GetUtcNow();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<AgentResultRecord?> GetAsync(string conversationId, string processId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        lock (_lock)
        {
            return Task.FromResult(_conversations.TryGetValue(conversationId, out Conversation? c) ? c.Records.GetValueOrDefault(processId) : null);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<AgentResultRecord>> ListAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        lock (_lock)
        {
            IReadOnlyList<AgentResultRecord> records = _conversations.TryGetValue(conversationId, out Conversation? c)
                ? [.. c.Records.Values.OrderBy(r => AgentResultRecord.NumberOf(r.ProcessId) ?? int.MaxValue).ThenBy(r => r.ProcessId, StringComparer.Ordinal)]
                : [];
            return Task.FromResult(records);
        }
    }

    /// <inheritdoc/>
    public Task<int> NextProcessNumberAsync(string conversationId, int floor = 0, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        lock (_lock)
        {
            Conversation conversation = GetOrAdd(conversationId);
            conversation.Counter = Math.Max(conversation.Counter, floor) + 1;
            conversation.LastActivity = _time.GetUtcNow();
            return Task.FromResult(conversation.Counter);
        }
    }

    /// <inheritdoc/>
    public Task TouchAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        lock (_lock)
        {
            if (_conversations.TryGetValue(conversationId, out Conversation? conversation))
            {
                conversation.LastActivity = _time.GetUtcNow();
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<int> PurgeAsync(DateTimeOffset inactiveBefore, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            List<string> expired = [.. _conversations.Where(c => c.Value.LastActivity < inactiveBefore).Select(c => c.Key)];
            foreach (string id in expired)
            {
                _conversations.Remove(id);
            }

            return Task.FromResult(expired.Count);
        }
    }

    /// <inheritdoc/>
    public Task<bool> RemoveConversationAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        lock (_lock)
        {
            return Task.FromResult(_conversations.Remove(conversationId));
        }
    }

    private Conversation GetOrAdd(string conversationId)
    {
        if (!_conversations.TryGetValue(conversationId, out Conversation? conversation))
        {
            conversation = new Conversation();
            _conversations[conversationId] = conversation;
        }

        return conversation;
    }
}

/// <summary>
/// <see cref="IAgentResultStore"/> on a folder: a folder per conversation with one JSON file per process
/// (<c>{processId}.json</c>) and <c>_conversation.json</c> (its id, its counter and its last activity). Every file is
/// written aside (a hidden <c>.tmp</c> file) and moved into place, so a reader never sees half a file. A file that
/// cannot be read is skipped with a warning; a counter that cannot be read is rebuilt from the records, and a last
/// activity that cannot be read is taken from the files' write times.
/// </summary>
/// <remarks>
/// Reads and writes of the store are serialized within the process, across every instance on the same folder: on
/// Windows a file cannot be replaced while any handle has it open (not even one that shares delete), so a read of the
/// store running while a write moves its file into place made that write fail; a write that failed for good lost the
/// last state of a process (a finished process stayed "running" for later flows). A handle of another program (an
/// antivirus scan) can still hold a file for a moment: a write and a read are tried again a few times. Two processes
/// must not share the folder.
/// </remarks>
public sealed partial class FileAgentResultStore : IAgentResultStore
{
    private const string ConversationFile = "_conversation.json";
    private const int ConversationFormatVersion = 1;

    // A file busy for a moment (Windows sharing): how many times it is tried, and the base pause between tries.
    private const int IoAttempts = 5;
    private static readonly TimeSpan IoRetryDelay = TimeSpan.FromMilliseconds(25);

    // One gate per folder in the process: every read and write of the store, whatever instance does it.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    private readonly ILogger? _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate;

    /// <summary>A store in <paramref name="directory"/> (created when the first conversation is written).</summary>
    public FileAgentResultStore(string directory, ILogger? logger = null, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = Path.GetFullPath(directory);
        _gate = Gates.GetOrAdd(Path.TrimEndingDirectorySeparator(Directory), _ => new SemaphoreSlim(1, 1));
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The folder of the store.</summary>
    public string Directory { get; }

    /// <summary>
    /// Test seam: awaited while a file of the store is open for reading (its path), so a test can hold the read at
    /// that point and check what a concurrent write does.
    /// </summary>
    internal Func<string, Task>? FileOpenedForRead { get; set; }

    /// <inheritdoc/>
    public async Task SaveAsync(string conversationId, AgentResultRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentNullException.ThrowIfNull(record);
        string file = RecordPath(conversationId, record.ProcessId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await WriteAtomicallyAsync(file, record.ToJson(), cancellationToken);
            Meta meta = await ReadMetaAsync(conversationId, cancellationToken);
            await WriteMetaAsync(conversationId, meta with
            {
                Counter = Math.Max(meta.Counter, AgentResultRecord.NumberOf(record.ProcessId) ?? 0),
                LastActivity = _time.GetUtcNow()
            }, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<AgentResultRecord?> GetAsync(string conversationId, string processId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        if (!IsValidProcessId(processId))
        {
            return null;
        }

        string file = RecordPath(conversationId, processId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return File.Exists(file) ? await ReadRecordAsync(file, cancellationToken) : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<AgentResultRecord>> ListAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        List<AgentResultRecord> records = [];
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (string file in RecordFiles(ConversationPath(conversationId)))
            {
                if (await ReadRecordAsync(file, cancellationToken) is { } record)
                {
                    records.Add(record);
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        return [.. records.OrderBy(r => AgentResultRecord.NumberOf(r.ProcessId) ?? int.MaxValue).ThenBy(r => r.ProcessId, StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    public async Task<int> NextProcessNumberAsync(string conversationId, int floor = 0, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            System.IO.Directory.CreateDirectory(ConversationPath(conversationId));
            Meta meta = await ReadMetaAsync(conversationId, cancellationToken);
            int next = Math.Max(meta.Counter, floor) + 1;
            await WriteMetaAsync(conversationId, meta with { Counter = next, LastActivity = _time.GetUtcNow() }, cancellationToken);
            return next;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task TouchAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (System.IO.Directory.Exists(ConversationPath(conversationId)))
            {
                Meta meta = await ReadMetaAsync(conversationId, cancellationToken);
                await WriteMetaAsync(conversationId, meta with { LastActivity = _time.GetUtcNow() }, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<int> PurgeAsync(DateTimeOffset inactiveBefore, CancellationToken cancellationToken = default)
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return 0;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            int purged = 0;
            foreach (string folder in System.IO.Directory.EnumerateDirectories(Directory))
            {
                RemoveStaleTemporaries(folder);
                DateTimeOffset last = await LastActivityAsync(folder, cancellationToken);
                if (last >= inactiveBefore)
                {
                    continue;
                }

                try
                {
                    System.IO.Directory.Delete(folder, recursive: true);
                    purged++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.LogWarning(ex, "Agent result store {Directory}: the expired conversation folder {Folder} could not be removed.", Directory, Path.GetFileName(folder));
                }
            }

            return purged;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<bool> RemoveConversationAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        string folder = ConversationPath(conversationId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!System.IO.Directory.Exists(folder))
            {
                return false;
            }

            System.IO.Directory.Delete(folder, recursive: true);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // FILES
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>What <c>_conversation.json</c> holds.</summary>
    private sealed record Meta(string ConversationId, int Counter, DateTimeOffset LastActivity);

    /// <summary>
    /// The folder of a conversation: <c>c-{id}</c> when the id is a plain name, else <c>h-</c> and a hash of it, so any
    /// id stays inside the store and two ids never share a folder.
    /// </summary>
    private string ConversationPath(string conversationId) =>
        Path.Combine(Directory, PlainName().IsMatch(conversationId)
            ? "c-" + conversationId
            : "h-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(conversationId)))[..32]);

    private string RecordPath(string conversationId, string processId)
    {
        if (!IsValidProcessId(processId))
        {
            throw new ArgumentException($"'{processId}' is not a process id this store can keep: letters, digits, '-' and '_', starting with a letter or a digit.", nameof(processId));
        }

        return Path.Combine(ConversationPath(conversationId), processId + ".json");
    }

    // A process id is a plain name with dot-separated parts (the steps of a plan are p-N.M).
    private static bool IsValidProcessId(string? processId) => processId != null && ProcessIdName().IsMatch(processId);

    private static IEnumerable<string> RecordFiles(string folder)
    {
        if (!System.IO.Directory.Exists(folder))
        {
            return [];
        }

        try
        {
            return [.. System.IO.Directory.EnumerateFiles(folder, "*.json").Where(f => !string.Equals(Path.GetFileName(f), ConversationFile, StringComparison.Ordinal))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Removed while it was listed (a purge): nothing to read.
            return [];
        }
    }

    private async Task<AgentResultRecord?> ReadRecordAsync(string file, CancellationToken cancellationToken)
    {
        string? problem;
        try
        {
            JObject json = ParseJson(await ReadTextAsync(file, cancellationToken));
            if (AgentResultRecord.TryFromJson(json, out AgentResultRecord? record, out problem))
            {
                if (string.Equals(record!.ProcessId + ".json", Path.GetFileName(file), StringComparison.Ordinal))
                {
                    return record;
                }

                problem = $"its process id '{record.ProcessId}' does not match the file name";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever the file holds (bad JSON, a field of another type, a file locked or gone), it is skipped.
            problem = ex.Message;
        }

        _logger?.LogWarning("Agent result store {Directory}: {File} is skipped: {Problem}.", Directory, Path.GetRelativePath(Directory, file), problem);
        return null;
    }

    /// <summary>
    /// The counter and last activity of a conversation. Missing or unreadable: the counter is the highest process number
    /// of its records, and the last activity the newest write time of its files.
    /// </summary>
    private async Task<Meta> ReadMetaAsync(string conversationId, CancellationToken cancellationToken)
    {
        string folder = ConversationPath(conversationId);
        if (await TryReadMetaAsync(folder, cancellationToken) is { } meta)
        {
            return meta with { ConversationId = conversationId };
        }

        int counter = RecordFiles(folder).Select(f => AgentResultRecord.NumberOf(Path.GetFileNameWithoutExtension(f)) ?? 0).DefaultIfEmpty(0).Max();
        return new Meta(conversationId, counter, NewestWrite(folder));
    }

    private async Task<Meta?> TryReadMetaAsync(string folder, CancellationToken cancellationToken)
    {
        string file = Path.Combine(folder, ConversationFile);
        if (!File.Exists(file))
        {
            return null;
        }

        try
        {
            JObject json = ParseJson(await ReadTextAsync(file, cancellationToken));
            if (json["counter"] is JValue { Type: JTokenType.Integer } counter && json["lastActivity"] is JValue { Value: string last }
                && DateTimeOffset.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset moment))
            {
                return new Meta(json.Value<string>("conversationId") ?? string.Empty, (int)counter, moment);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Agent result store {Directory}: {File} cannot be read; its counter is rebuilt from the records.", Directory, Path.GetRelativePath(Directory, file));
            return null;
        }

        _logger?.LogWarning("Agent result store {Directory}: {File} is not valid; its counter is rebuilt from the records.", Directory, Path.GetRelativePath(Directory, file));
        return null;
    }

    private Task WriteMetaAsync(string conversationId, Meta meta, CancellationToken cancellationToken) =>
        WriteAtomicallyAsync(Path.Combine(ConversationPath(conversationId), ConversationFile), new JObject
        {
            ["version"] = ConversationFormatVersion,
            ["conversationId"] = conversationId,
            ["counter"] = meta.Counter,
            ["lastActivity"] = meta.LastActivity.ToString("O", CultureInfo.InvariantCulture)
        }, cancellationToken);

    private async Task<DateTimeOffset> LastActivityAsync(string folder, CancellationToken cancellationToken) =>
        (await TryReadMetaAsync(folder, cancellationToken))?.LastActivity ?? NewestWrite(folder);

    private static DateTimeOffset NewestWrite(string folder)
    {
        try
        {
            return System.IO.Directory.Exists(folder)
                ? new DateTimeOffset(System.IO.Directory.EnumerateFiles(folder).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(System.IO.Directory.GetLastWriteTimeUtc(folder)).Max(), TimeSpan.Zero)
                : DateTimeOffset.MinValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    /// <summary>JSON as it was written: dates stay text, so their offset is read as it is.</summary>
    private static JObject ParseJson(string text)
    {
        using JsonTextReader reader = new(new StringReader(text)) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader);
    }

    private static async Task WriteAtomicallyAsync(string file, JObject json, CancellationToken cancellationToken)
    {
        string temp = Path.Combine(Path.GetDirectoryName(file)!, $".{Path.GetFileNameWithoutExtension(file)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, json.ToString(Formatting.Indented), Encoding.UTF8, cancellationToken);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, file, overwrite: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < IoAttempts)
                {
                    // Windows refuses to replace a file another handle has open; the readers of this store wait for
                    // the gate, so it is another program's (an antivirus scan), let go in a moment.
                    await Task.Delay(IoRetryDelay * attempt, cancellationToken);
                }
            }
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    /// <summary>
    /// A file's text, tried again for a moment while another program's handle holds it (an antivirus scan): a record
    /// that is only busy is not taken for a broken one. Called under the gate.
    /// </summary>
    private async Task<string> ReadTextAsync(string file, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                if (FileOpenedForRead is { } opened)
                {
                    await opened(file);
                }

                using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return await reader.ReadToEndAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is IOException and not FileNotFoundException and not DirectoryNotFoundException or UnauthorizedAccessException
                && attempt < IoAttempts && File.Exists(file))
            {
                await Task.Delay(IoRetryDelay * attempt, cancellationToken);
            }
        }
    }

    private static void DeleteQuietly(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for a later purge to remove.
        }
    }

    /// <summary>Temporary files of writes a crash interrupted, once they are an hour old (no write takes that long).</summary>
    private void RemoveStaleTemporaries(string folder)
    {
        try
        {
            DateTime limit = _time.GetUtcNow().UtcDateTime.AddHours(-1);
            foreach (string file in System.IO.Directory.EnumerateFiles(folder, ".*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(file) < limit)
                {
                    DeleteQuietly(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(ex, "Agent result store {Directory}: old temporary files could not be listed.", Directory);
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,79}$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainName();

    [GeneratedRegex(@"^(?=.{1,80}$)[A-Za-z0-9][A-Za-z0-9_-]*(?:\.[A-Za-z0-9][A-Za-z0-9_-]*)*$", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessIdName();
}

/// <summary>
/// Purges the <see cref="IAgentResultStore"/> of the services: once when the host starts and then every
/// <see cref="AgentResultStoreOptions.SweepInterval"/>, it removes the conversations without activity for
/// <see cref="AgentResultStoreOptions.ResultRetention"/>. Registered by <c>AddAgentCoordination()</c> and
/// <c>AddAgentResultStore()</c>; it only runs in a host that starts its hosted services.
/// </summary>
public sealed class AgentResultPurgeService : BackgroundService
{
    private readonly IAgentResultStore _store;
    private readonly AgentResultStoreOptions _options;
    private readonly ILogger<AgentResultPurgeService>? _logger;
    private readonly TimeProvider _time;

    /// <summary>The purge of <paramref name="store"/> with <paramref name="options"/> and the clock of <paramref name="time"/> (the system's by default).</summary>
    public AgentResultPurgeService(IAgentResultStore store, IOptions<AgentResultStoreOptions> options, ILogger<AgentResultPurgeService>? logger = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _options = options.Value;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// One sweep: removes the conversations whose last activity is older than the retention; returns how many. A store
    /// that fails is logged and nothing is removed.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            int purged = await _store.PurgeAsync(_time.GetUtcNow() - _options.ResultRetention, cancellationToken);
            if (purged > 0)
            {
                _logger?.LogInformation("Agent results: {Count} conversation(s) without activity for {Retention} purged.", purged, _options.ResultRetention);
            }

            return purged;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Agent results: the purge failed; it is tried again in {Interval}.", _options.SweepInterval);
            return 0;
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan interval = _options.SweepInterval > TimeSpan.Zero ? _options.SweepInterval : TimeSpan.FromHours(1);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await SweepAsync(stoppingToken);
                await Task.Delay(interval, _time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }
}
