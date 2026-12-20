using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using AITaskAgent.Agents;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Options;

namespace KitsDemo.Tools;

/// <summary>
/// The files <c>create_download</c> makes (configuration section <c>KitsDemo:Downloads</c>). Everything is demo data: the
/// index lives in memory, so a restart forgets the files (the purge removes what is left on disk).
/// </summary>
public sealed class DownloadOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "KitsDemo:Downloads";

    /// <summary>The folder of the files; relative to the data folder. Default: <c>%TEMP%/KitsDemo/downloads</c>.</summary>
    public string? Directory { get; set; }

    /// <summary>The largest content, in UTF-8 bytes (5 MiB).</summary>
    public long MaxBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>The longest file name, extension included, after sanitizing (100).</summary>
    public int MaxNameLength { get; set; } = 100;

    /// <summary>How many files a session may hold at once (50).</summary>
    public int MaxFilesPerSession { get; set; } = 50;

    /// <summary>Minutes a file lives since it was created or last downloaded (1440 = 24 h, sliding).</summary>
    public int RetentionMinutes { get; set; } = 1440;

    /// <summary>Minutes between two purges (60).</summary>
    public int SweepMinutes { get; set; } = 60;

    /// <summary>The folder to use: <paramref name="configured"/> against <paramref name="dataDir"/>, or the default one.</summary>
    public static string ResolveDirectory(string? configured, string dataDir) =>
        string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Path.GetTempPath(), "KitsDemo", "downloads")
            : Path.GetFullPath(Path.Combine(dataDir, configured));
}

/// <summary>A failure of <c>create_download</c> the model can act on (too big, too many files, no session).</summary>
public sealed class DownloadException(string message) : ToolErrorException(message);

/// <summary>A file of the store. <see cref="LastAccess"/> is its creation or its last download.</summary>
public sealed record DownloadEntry(string Id, string Session, string Name, long Size, DateTimeOffset CreatedAt)
{
    private long _lastAccessTicks = CreatedAt.UtcTicks;

    public DateTimeOffset LastAccess
    {
        get => new(Interlocked.Read(ref _lastAccessTicks), TimeSpan.Zero);
        internal set => Interlocked.Exchange(ref _lastAccessTicks, value.UtcTicks);
    }

    /// <summary>The address the client downloads it from (without the <c>sid</c> query).</summary>
    public string Url => DownloadStore.UrlOf(Id, Name);
}

/// <summary>
/// The files the models create for the user to download, by session. The file on disk is named by its id only
/// (<c>{id}.bin</c>), created new (never overwritten) inside the configured folder; the name the user sees lives in the
/// in-memory index. Nothing here reads a file for a model: the tool can only create.
/// </summary>
public sealed partial class DownloadStore
{
    /// <summary>
    /// The key of <see cref="PipelineContext.Metadata"/> that names the session of the files (the chat tab sets
    /// <c>chat:{sessionId}</c>); without it, the agents' conversation key (<see cref="AgentConversation"/>) is used.
    /// </summary>
    public const string SessionMetadataKey = "kitsdemo.downloads.session";

    /// <summary>The name a file gets when the one asked for has nothing usable.</summary>
    public const string DefaultName = "fichero.txt";

    private const string Extension = ".bin";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static readonly HashSet<string> Reserved = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).Select(i => "COM" + i), .. Enumerable.Range(1, 9).Select(i => "LPT" + i)],
        StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, DownloadEntry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly TimeProvider _time;

    public DownloadStore(IOptions<DownloadOptions> options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options.Value;
        _time = time ?? TimeProvider.System;
        Directory = Path.GetFullPath(string.IsNullOrWhiteSpace(Options.Directory) ? DownloadOptions.ResolveDirectory(null, AppContext.BaseDirectory) : Options.Directory);
    }

    public DownloadOptions Options { get; }

    /// <summary>The folder of the files (absolute).</summary>
    public string Directory { get; }

    /// <summary>How long a file lives without being downloaded.</summary>
    public TimeSpan Retention => TimeSpan.FromMinutes(Options.RetentionMinutes > 0 ? Options.RetentionMinutes : 1440);

    /// <summary>A session key the endpoints accept: the agents tab's session id, or <c>chat:</c> and the chat tab's.</summary>
    public static bool IsValidSession(string? session) => session is not null && SessionPattern().IsMatch(session);

    /// <summary>An id of this store: 32 lowercase hex digits.</summary>
    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary><c>/api/files/{id}/{name}</c>, the name escaped.</summary>
    public static string UrlOf(string id, string name) => $"/api/files/{id}/{Uri.EscapeDataString(name)}";

    /// <summary>The session of the files of <paramref name="context"/>: its metadata key, else the agents' conversation key.</summary>
    public static string? SessionOf(PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Metadata.TryGetValue(SessionMetadataKey, out object? value) && value?.ToString() is { Length: > 0 } session)
        {
            return session;
        }

        return AgentConversation.TryGetKey(context, out string? key) ? key : null;
    }

    /// <summary>
    /// Stores <paramref name="content"/> (UTF-8 without BOM) as a new file of <paramref name="session"/> named
    /// <paramref name="name"/> once sanitized. Throws <see cref="DownloadException"/> when the session is not valid, the
    /// content is too big or the session holds too many files.
    /// </summary>
    public DownloadEntry Create(string? session, string? name, string? content)
    {
        if (!IsValidSession(session))
        {
            throw new DownloadException("There is no valid session to attach the file to: downloads are not available here.");
        }

        byte[] bytes = Utf8NoBom.GetBytes(content ?? string.Empty);
        if (bytes.LongLength > Options.MaxBytes)
        {
            throw new DownloadException($"The content is {bytes.LongLength} bytes; the limit is {Options.MaxBytes} bytes.");
        }

        string safe = SanitizeName(name, Options.MaxNameLength);
        lock (_gate)
        {
            if (_entries.Values.Count(e => e.Session == session) >= Options.MaxFilesPerSession)
            {
                throw new DownloadException($"This session already holds {Options.MaxFilesPerSession} files, the limit.");
            }

            System.IO.Directory.CreateDirectory(Directory);
            string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            using (FileStream file = new(PathOf(id), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
            }

            DownloadEntry entry = new(id, session!, safe, bytes.LongLength, _time.GetUtcNow());
            _entries[id] = entry;
            return entry;
        }
    }

    /// <summary>The files of <paramref name="session"/>, newest first.</summary>
    public IReadOnlyList<DownloadEntry> List(string session) =>
        [.. _entries.Values.Where(e => e.Session == session).OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id, StringComparer.Ordinal)];

    /// <summary>
    /// The file <paramref name="id"/> when it belongs to <paramref name="session"/> and is called <paramref name="name"/>,
    /// opened for reading; its last access becomes now. False (and nothing touched) otherwise.
    /// </summary>
    public bool TryOpen(string session, string id, string name, out DownloadEntry? entry, out Stream? content)
    {
        entry = null;
        content = null;
        if (!IsValidId(id) || !_entries.TryGetValue(id, out DownloadEntry? found) || found.Session != session || !string.Equals(found.Name, name, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            content = new FileStream(PathOf(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 16 * 1024, useAsync: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        found.LastAccess = _time.GetUtcNow();
        TryTouch(PathOf(id));
        entry = found;
        return true;
    }

    /// <summary>Removes the file <paramref name="id"/> of <paramref name="session"/>; false when there is no such file.</summary>
    public bool Delete(string session, string id)
    {
        if (!IsValidId(id) || !_entries.TryGetValue(id, out DownloadEntry? found) || found.Session != session || !_entries.TryRemove(id, out _))
        {
            return false;
        }

        TryDelete(PathOf(id));
        return true;
    }

    /// <summary>Removes every file of <paramref name="session"/>; returns how many.</summary>
    public int DeleteAll(string session) => _entries.Values.Where(e => e.Session == session).ToList().Count(e => Delete(session, e.Id));

    /// <summary>
    /// Removes the files whose last access is older than the retention, and the files of the folder that match the
    /// pattern of an id but are not in the index (left by an earlier run, unreachable) and were not written within the
    /// retention: so two instances sharing the folder never remove a live file of each other. Returns how many files.
    /// </summary>
    public int Purge()
    {
        DateTimeOffset limit = _time.GetUtcNow() - Retention;
        int removed = 0;
        foreach (DownloadEntry entry in _entries.Values.Where(e => e.LastAccess < limit).ToList())
        {
            if (_entries.TryRemove(entry.Id, out _))
            {
                TryDelete(PathOf(entry.Id));
                removed++;
            }
        }

        if (!System.IO.Directory.Exists(Directory))
        {
            return removed;
        }

        foreach (string file in System.IO.Directory.EnumerateFiles(Directory, "*" + Extension))
        {
            string id = Path.GetFileNameWithoutExtension(file);
            if (IsValidId(id) && !_entries.ContainsKey(id) && File.GetLastWriteTimeUtc(file) < limit.UtcDateTime && TryDelete(file))
            {
                removed++;
            }
        }

        return removed;
    }

    /// <summary>
    /// A name that is safe as a download name: no directory part (<c>/</c> or <c>\</c>), no control or format characters
    /// nor <c>&lt;&gt;:"|?*</c>, no spaces or dots at the ends, a <c>_</c> before a Windows reserved name (<c>CON</c>,
    /// <c>con.txt</c>, <c>COM1</c>…), at most <paramref name="maxLength"/> characters keeping the extension, and
    /// <see cref="DefaultName"/> when nothing is left.
    /// </summary>
    public static string SanitizeName(string? name, int maxLength)
    {
        maxLength = Math.Max(maxLength, 8);
        string s = name ?? string.Empty;
        int slash = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        s = s[(slash + 1)..];

        StringBuilder kept = new(s.Length);
        foreach (char c in s)
        {
            if (!char.IsControl(c) && "<>:\"|?*".IndexOf(c) < 0 && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)
            {
                kept.Append(c);
            }
        }

        s = TrimEnds(kept.ToString());
        if (s.Length == 0)
        {
            return DefaultName;
        }

        int dot = s.IndexOf('.');
        if (Reserved.Contains((dot < 0 ? s : s[..dot]).TrimEnd()))
        {
            s = "_" + s;
        }

        if (s.Length > maxLength)
        {
            string extension = Path.GetExtension(s);
            if (extension.Length == 0 || extension.Length > maxLength / 2)
            {
                s = TrimEnds(Cut(s, maxLength));
            }
            else
            {
                string stem = TrimEnds(Cut(s[..^extension.Length], maxLength - extension.Length));
                s = (stem.Length == 0 ? "fichero" : stem) + extension;
            }
        }

        return s.Length == 0 ? DefaultName : s;
    }

    private static string Cut(string s, int length)
    {
        if (s.Length <= length)
        {
            return s;
        }

        // Never half a surrogate pair.
        return char.IsHighSurrogate(s[length - 1]) ? s[..(length - 1)] : s[..length];
    }

    private static string TrimEnds(string s)
    {
        int start = 0, end = s.Length;
        while (start < end && (char.IsWhiteSpace(s[start]) || s[start] == '.'))
        {
            start++;
        }

        while (end > start && (char.IsWhiteSpace(s[end - 1]) || s[end - 1] == '.'))
        {
            end--;
        }

        return s[start..end];
    }

    private string PathOf(string id) => Path.Combine(Directory, id + Extension);

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void TryTouch(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    [GeneratedRegex("^(chat:)?[A-Za-z0-9._-]{1,80}$")]
    private static partial Regex SessionPattern();

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex IdPattern();
}

/// <summary>
/// Purges the <see cref="DownloadStore"/>: once at start (the files a previous run left) and then every
/// <see cref="DownloadOptions.SweepMinutes"/>.
/// </summary>
public sealed class DownloadPurgeService : BackgroundService
{
    private readonly DownloadStore _store;
    private readonly ILogger<DownloadPurgeService>? _logger;
    private readonly TimeProvider _time;

    public DownloadPurgeService(DownloadStore store, ILogger<DownloadPurgeService>? logger = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>One sweep; returns how many files were removed. A failure is logged and nothing more.</summary>
    public Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            int removed = _store.Purge();
            if (removed > 0)
            {
                _logger?.LogInformation("Downloads: {Count} file(s) not downloaded for {Retention} removed.", removed, _store.Retention);
            }

            return Task.FromResult(removed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Downloads: the purge failed; it is tried again at the next sweep.");
            return Task.FromResult(0);
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan interval = TimeSpan.FromMinutes(_store.Options.SweepMinutes > 0 ? _store.Options.SweepMinutes : 60);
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

/// <summary>
/// <c>create_download</c>: stores a text as a file the user downloads, in the session of the context, and returns its
/// link as JSON (<c>fileId</c>, <c>name</c>, <c>size</c>, <c>url</c>). It can only create: never read nor overwrite.
/// </summary>
public sealed class CreateDownloadTool(DownloadStore store) : LlmTool
{
    public const string ToolName = "create_download";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    public override string Name => ToolName;

    public override string Description =>
        $"Saves a text as a file the user can download (up to {store.Options.MaxBytes / 1024} KiB) and returns its link. Give the link to the user as a Markdown link.";

    protected override BinaryData ParametersSchema => BinaryData.FromString("""
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "description": "File name with its extension, e.g. informe.md" },
            "content": { "type": "string", "description": "The whole text of the file" }
          },
          "required": ["name", "content"]
        }
        """);

    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
    {
        string? content = ToolArgs.String(argumentsJson, "content")
            ?? throw new DownloadException("The argument 'content' is required.");
        DownloadEntry entry = store.Create(DownloadStore.SessionOf(context), ToolArgs.String(argumentsJson, "name"), content);
        return Task.FromResult(ResultJson(entry));
    }

    /// <summary>What the tool returns: <c>{"fileId","name","size","url"}</c>.</summary>
    public static string ResultJson(DownloadEntry entry) =>
        JsonSerializer.Serialize(new { fileId = entry.Id, name = entry.Name, size = entry.Size, url = entry.Url }, Json);
}
