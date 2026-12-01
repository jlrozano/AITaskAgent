using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OddAgent;

/// <summary>A memory document as read from its md file.</summary>
/// <param name="Key">Path key, <c>project/area/feature/task</c>.</param>
/// <param name="Title">Title.</param>
/// <param name="Type">Type (decision, bugfix, note, session_summary...).</param>
/// <param name="TopicKey">Optional key that makes a later save update this document instead of creating another.</param>
/// <param name="Created">First save.</param>
/// <param name="Updated">Last save.</param>
/// <param name="Body">Markdown content.</param>
public sealed record MemoryDocument(string Key, string Title, string Type, string? TopicKey, DateTimeOffset Created, DateTimeOffset Updated, string Body);

/// <summary>One hit of <see cref="MemoryStore.Search"/>.</summary>
public sealed record MemoryHit(string Key, string Title, string Type, string Excerpt);

/// <summary>An index row (for the context).</summary>
public sealed record MemoryEntry(string Key, string Title, string Type, DateTimeOffset Updated, string Excerpt);

/// <summary>
/// The memory of the ODD agent: a repository of md documents under <c>&lt;docsRoot&gt;/odd/</c> (the truth) plus an SQLite FTS5 index
/// (<c>.index.db</c>) that is only a derived cache: it can be deleted and is rebuilt on its own; a document edited outside is re-indexed
/// when its modification time or size changed. Writes are atomic (temporary file and rename). One instance per root is shared in the
/// process (<see cref="For"/>) so its lock covers all the tools.
/// </summary>
public sealed class MemoryStore
{
    private const string SchemaVersion = "1";
    private static readonly ConcurrentDictionary<string, MemoryStore> Instances = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex TypePattern = new("^[a-z0-9_-]{1,32}$", RegexOptions.Compiled);
    private static readonly Regex Token = new(@"[\p{L}\p{N}_]+", RegexOptions.Compiled);

    private readonly Lock _lock = new();

    private MemoryStore(string root)
    {
        Root = root;
        DbPath = Path.Combine(root, ".index.db");
    }

    /// <summary>Folder of the documents.</summary>
    public string Root { get; }

    /// <summary>The derived SQLite index.</summary>
    public string DbPath { get; }

    /// <summary>The store of <paramref name="root"/> (one instance per folder).</summary>
    public static MemoryStore For(string root) => Instances.GetOrAdd(Path.GetFullPath(root), r => new MemoryStore(r));

    // ---------------------------------------------------------------- writes

    /// <summary>
    /// Saves a document. With a <paramref name="topicKey"/> that already exists in the same project the existing document is updated
    /// (in ITS path, which is returned) instead of creating a duplicate.
    /// </summary>
    /// <returns>The stored document and whether it replaced an earlier one.</returns>
    /// <exception cref="MemoryInputException">Invalid path, type, title or content too long.</exception>
    public (MemoryDocument Document, bool Updated) Save(MemoryPath path, string title, string type, string? topicKey, string content, int maxChars)
    {
        title = (title ?? "").Trim();
        type = string.IsNullOrWhiteSpace(type) ? "note" : type.Trim().ToLowerInvariant();
        topicKey = string.IsNullOrWhiteSpace(topicKey) ? null : topicKey.Trim();
        if (title.Length is 0 or > 200 || title.Contains('\n') || title.Contains('\r'))
        {
            throw new MemoryInputException("title is required (one line, up to 200 characters).");
        }

        if (!TypePattern.IsMatch(type))
        {
            throw new MemoryInputException("type must be 1 to 32 characters of a-z, 0-9, '-' or '_' (e.g. decision, bugfix, architecture, note).");
        }

        if (topicKey is { Length: > 100 } || topicKey?.IndexOfAny(['\n', '\r']) >= 0)
        {
            throw new MemoryInputException("topic_key must be one line of up to 100 characters.");
        }

        content ??= "";
        if (content.Length > maxChars)
        {
            throw new MemoryInputException($"content is too long ({content.Length} characters; the limit is {maxChars}). Summarize it or split it into several documents.");
        }

        lock (_lock)
        {
            Directory.CreateDirectory(Root);
            bool updated = false;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset created = now;

            if (topicKey is not null)
            {
                string? existing = FindByTopicKey(path.Project, topicKey);
                if (existing is not null)
                {
                    path = MemoryPath.FromKey(existing);
                    updated = true;
                }
            }

            string file = path.ToFile(Root);
            if (File.Exists(file))
            {
                updated = true;
                if (TryRead(file, path.Key, out MemoryDocument? old))
                {
                    created = old!.Created;
                }
            }

            RejectLinkedDirectories(file);
            MemoryDocument doc = new(path.Key, title, type, topicKey, created, now, content);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string temp = Path.Combine(Path.GetDirectoryName(file)!, "." + Path.GetFileName(file) + ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                File.WriteAllText(temp, Format(doc), new UTF8Encoding(false));
                File.Move(temp, file, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }

            // The index is derived: if it fails here the next read re-syncs from the files.
            try
            {
                Sync();
            }
            catch (Exception e) when (e is SqliteException or IOException)
            {
                // Ignored on purpose: the md is saved.
            }

            return (doc, updated);
        }
    }

    // ---------------------------------------------------------------- reads

    /// <summary>
    /// Full-text search. The model's text never reaches the MATCH syntax: only its words (letters and digits) are used, each quoted, so
    /// quotes, operators (<c>AND OR NOT NEAR</c>), column filters and parentheses are just text.
    /// </summary>
    /// <param name="query">Free text.</param>
    /// <param name="level">Optional path prefix (<c>project</c>, <c>project/area</c>...).</param>
    /// <param name="type">Optional exact type.</param>
    /// <param name="limit">Results (1 to 50).</param>
    public IReadOnlyList<MemoryHit> Search(string query, string? level, string? type, int limit)
    {
        string[] words = [.. Token.Matches(query ?? "").Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(12)];
        if (words.Length == 0)
        {
            throw new MemoryInputException("query has no searchable words.");
        }

        limit = Math.Clamp(limit, 1, 50);
        string? prefix = null;
        if (!string.IsNullOrWhiteSpace(level))
        {
            string[] raw = level.Trim().Trim('/').Split('/');
            if (raw.Length > MemoryPath.MaxLevels || level.Contains('\\') || level.Contains(':'))
            {
                throw new MemoryInputException("level is a path prefix of up to 4 levels (project/area/...).");
            }

            prefix = string.Join('/', raw.Select(MemoryPath.SanitizeSegment));
        }

        lock (_lock)
        {
            return WithIndex(conn =>
            {
                foreach (string match in new[] { string.Join(" ", words.Select(Quote)), string.Join(" OR ", words.Select(Quote)) }.Distinct())
                {
                    List<MemoryHit> hits = QueryHits(conn, match, prefix, type?.Trim().ToLowerInvariant(), limit);
                    if (hits.Count > 0)
                    {
                        return hits;
                    }
                }

                return [];
            });
        }
    }

    /// <summary>The documents (optionally of one project), most recently updated first, and all the keys with their titles for the tree.</summary>
    public (IReadOnlyList<MemoryEntry> All, IReadOnlyList<MemoryEntry> Recent) Entries(string? project, int recent)
    {
        string? prefix = string.IsNullOrWhiteSpace(project) ? null : MemoryPath.SanitizeSegment(project.Trim());
        lock (_lock)
        {
            return WithIndex(conn =>
            {
                using SqliteCommand cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT path, title, type, updated, excerpt FROM docs WHERE (@p IS NULL OR substr(path, 1, length(@p) + 1) = @p || '/') ORDER BY updated DESC, path";
                cmd.Parameters.AddWithValue("@p", (object?)prefix ?? DBNull.Value);
                List<MemoryEntry> all = [];
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    all.Add(new MemoryEntry(r.GetString(0), r.GetString(1), r.GetString(2), DateTimeOffset.Parse(r.GetString(3), CultureInfo.InvariantCulture), r.GetString(4)));
                }

                return ((IReadOnlyList<MemoryEntry>)[.. all.OrderBy(e => e.Key, StringComparer.Ordinal)], (IReadOnlyList<MemoryEntry>)[.. all.Take(Math.Max(0, recent))]);
            });
        }
    }

    /// <summary>Reads a document from its file (the truth), or null if it does not exist.</summary>
    public MemoryDocument? Read(MemoryPath path)
    {
        string file = path.ToFile(Root);
        return TryRead(file, path.Key, out MemoryDocument? doc) ? doc : null;
    }

    /// <summary>Drops the index and regenerates it from the md files.</summary>
    public void Rebuild()
    {
        lock (_lock)
        {
            DeleteDatabase();
            Sync();
        }
    }

    // ---------------------------------------------------------------- index

    /// <summary>Brings the index in line with the files: new and changed documents are indexed, vanished ones removed.</summary>
    private void Sync()
    {
        if (!Directory.Exists(Root))
        {
            return;
        }

        WithIndex(_ => 0, sync: false);
        using SqliteConnection conn = Open();
        Dictionary<string, (long Mtime, long Size, long Id)> known = [];
        using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT path, mtime, size, id FROM docs";
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                known[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt64(3));
            }
        }

        using SqliteTransaction tx = conn.BeginTransaction();
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string file in EnumerateDocuments())
        {
            string key = KeyOf(file);
            seen.Add(key);
            FileInfo info = new(file);
            long mtime = info.LastWriteTimeUtc.Ticks;
            if (known.TryGetValue(key, out var k) && k.Mtime == mtime && k.Size == info.Length)
            {
                continue;
            }

            if (!TryRead(file, key, out MemoryDocument? doc))
            {
                continue;
            }

            if (known.TryGetValue(key, out var old))
            {
                DeleteRow(conn, tx, old.Id);
            }

            Insert(conn, tx, doc!, mtime, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
        }

        foreach ((string key, var row) in known)
        {
            if (!seen.Contains(key))
            {
                DeleteRow(conn, tx, row.Id);
            }
        }

        tx.Commit();
    }

    private static void Insert(SqliteConnection conn, SqliteTransaction tx, MemoryDocument doc, long mtime, long size, DateTimeOffset fileTime)
    {
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(doc.Body)));
        DateTimeOffset updated = doc.Updated > fileTime ? doc.Updated : fileTime;
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO docs(path, project, title, type, topic_key, updated, mtime, size, hash, excerpt) VALUES(@path, @project, @title, @type, @topic, @updated, @mtime, @size, @hash, @excerpt); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("@path", doc.Key);
        cmd.Parameters.AddWithValue("@project", doc.Key.Split('/')[0]);
        cmd.Parameters.AddWithValue("@title", doc.Title);
        cmd.Parameters.AddWithValue("@type", doc.Type);
        cmd.Parameters.AddWithValue("@topic", (object?)doc.TopicKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@updated", updated.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@mtime", mtime);
        cmd.Parameters.AddWithValue("@size", size);
        cmd.Parameters.AddWithValue("@hash", hash);
        cmd.Parameters.AddWithValue("@excerpt", Excerpt(doc.Body, 160));
        long id = (long)cmd.ExecuteScalar()!;

        using SqliteCommand fts = conn.CreateCommand();
        fts.Transaction = tx;
        fts.CommandText = "INSERT INTO fts(rowid, title, body) VALUES(@id, @title, @body)";
        fts.Parameters.AddWithValue("@id", id);
        fts.Parameters.AddWithValue("@title", doc.Title);
        fts.Parameters.AddWithValue("@body", doc.Body);
        fts.ExecuteNonQuery();
    }

    private static void DeleteRow(SqliteConnection conn, SqliteTransaction tx, long id)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM fts WHERE rowid = @id; DELETE FROM docs WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    private static List<MemoryHit> QueryHits(SqliteConnection conn, string match, string? prefix, string? type, int limit)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT d.path, d.title, d.type, snippet(fts, 1, '[', ']', '...', 24)
            FROM fts JOIN docs d ON d.id = fts.rowid
            WHERE fts MATCH @match
              AND (@prefix IS NULL OR d.path = @prefix OR substr(d.path, 1, length(@prefix) + 1) = @prefix || '/')
              AND (@type IS NULL OR d.type = @type)
            ORDER BY bm25(fts)
            LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@match", match);
        cmd.Parameters.AddWithValue("@prefix", (object?)prefix ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@type", (object?)type ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@limit", limit);
        List<MemoryHit> hits = [];
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            hits.Add(new MemoryHit(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3).Replace('\n', ' ').Replace('\r', ' ')));
        }

        return hits;
    }

    private string? FindByTopicKey(string project, string topicKey)
    {
        return WithIndex(conn =>
        {
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT path FROM docs WHERE project = @project AND topic_key = @topic ORDER BY updated DESC LIMIT 1";
            cmd.Parameters.AddWithValue("@project", project);
            cmd.Parameters.AddWithValue("@topic", topicKey);
            return cmd.ExecuteScalar() as string;
        });
    }

    /// <summary>Runs <paramref name="work"/> on a synced index; a missing or corrupt database is recreated from the files first.</summary>
    private T WithIndex<T>(Func<SqliteConnection, T> work, bool sync = true)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                EnsureSchema();
                if (sync)
                {
                    Sync();
                }

                using SqliteConnection conn = Open();
                return work(conn);
            }
            catch (SqliteException e) when (attempt == 0 && (e.SqliteErrorCode is 11 or 26 || e.Message.Contains("malformed", StringComparison.OrdinalIgnoreCase)))
            {
                DeleteDatabase();
            }
        }
    }

    private void EnsureSchema()
    {
        Directory.CreateDirectory(Root);
        using SqliteConnection conn = Open();
        using SqliteCommand version = conn.CreateCommand();
        version.CommandText = "PRAGMA user_version";
        long current = (long)version.ExecuteScalar()!;
        if (current == int.Parse(SchemaVersion, CultureInfo.InvariantCulture))
        {
            return;
        }

        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            DROP TABLE IF EXISTS fts;
            DROP TABLE IF EXISTS docs;
            CREATE TABLE docs(id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE, project TEXT NOT NULL, title TEXT NOT NULL, type TEXT NOT NULL,
                topic_key TEXT, updated TEXT NOT NULL, mtime INTEGER NOT NULL, size INTEGER NOT NULL, hash TEXT NOT NULL, excerpt TEXT NOT NULL);
            CREATE INDEX docs_topic ON docs(project, topic_key);
            CREATE VIRTUAL TABLE fts USING fts5(title, body, tokenize = 'unicode61 remove_diacritics 2');
            PRAGMA user_version = {SchemaVersion};
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        // No pooling: a pooled connection keeps the file open, and the index must be deletable at any time.
        SqliteConnection conn = new(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false, DefaultTimeout = 30 }.ToString());
        conn.Open();
        return conn;
    }

    private void DeleteDatabase()
    {
        SqliteConnection.ClearAllPools();
        foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            string f = DbPath + suffix;
            if (File.Exists(f))
            {
                File.Delete(f);
            }
        }
    }

    // ---------------------------------------------------------------- files

    /// <summary>Most documents one sync indexes; the rest are ignored with <see cref="SyncWarning"/> (a runaway or hostile folder cannot make every search crawl the disk).</summary>
    public const int MaxSyncedDocuments = 5000;

    /// <summary>Largest document read by the index, in bytes; bigger files are skipped.</summary>
    public const long MaxDocumentBytes = 1_000_000;

    /// <summary>What the last sync skipped (too many files, links, oversized files); null when it skipped nothing.</summary>
    public string? SyncWarning { get; private set; }

    /// <summary>Documents one sync indexes (<see cref="MaxSyncedDocuments"/> unless a test lowers it).</summary>
    internal int MaxDocuments { get; set; } = MaxSyncedDocuments;

    private IEnumerable<string> EnumerateDocuments()
    {
        int yielded = 0;
        int links = 0;
        int oversized = 0;
        bool truncated = false;
        try
        {
            foreach (string file in EnumerateDocumentsCore(() => links++))
            {
                if (yielded >= MaxDocuments)
                {
                    truncated = true;
                    yield break;
                }

                if (new FileInfo(file).Length > MaxDocumentBytes)
                {
                    oversized++;
                    continue;
                }

                yielded++;
                yield return file;
            }
        }
        finally
        {
            List<string> notes = [];
            if (truncated)
            {
                notes.Add($"more than {MaxDocuments} documents: only the first {MaxDocuments} are indexed");
            }

            if (links > 0)
            {
                notes.Add($"{links} linked file(s)/folder(s) ignored (links are never followed)");
            }

            if (oversized > 0)
            {
                notes.Add($"{oversized} document(s) over {MaxDocumentBytes} bytes ignored");
            }

            SyncWarning = notes.Count == 0 ? null : string.Join("; ", notes);
        }
    }

    private IEnumerable<string> EnumerateDocumentsCore(Action onLink)
    {
        Stack<string> pending = new([Root]);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                FileAttributes attributes = File.GetAttributes(sub);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    onLink();
                }
                else if (!Path.GetFileName(sub).StartsWith('.'))
                {
                    pending.Push(sub);
                }
            }

            foreach (string file in Directory.EnumerateFiles(dir, "*.md"))
            {
                string name = Path.GetFileName(file);
                int levels = Path.GetRelativePath(Root, file).Split(Path.DirectorySeparatorChar).Length;
                if (!name.StartsWith('.') && levels is >= 2 and <= MemoryPath.MaxLevels)
                {
                    // A .md that is a link (symlink, hard-link-like reparse point) could point at any file of the disk: it is not followed.
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    {
                        onLink();
                        continue;
                    }

                    yield return file;
                }
            }
        }
    }

    private string KeyOf(string file)
    {
        string relative = Path.GetRelativePath(Root, file).Replace(Path.DirectorySeparatorChar, '/');
        return relative[..^3].ToLowerInvariant();
    }

    private void RejectLinkedDirectories(string file)
    {
        string dir = Path.GetDirectoryName(file)!;
        string current = Root;
        foreach (string part in Path.GetRelativePath(Root, dir).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new MemoryInputException("a level of the path is a link; refusing to write through it.");
            }
        }
    }

    private static string Format(MemoryDocument doc)
    {
        StringBuilder sb = new();
        sb.Append("---\n");
        sb.Append("title: ").Append(JsonSerializer.Serialize(doc.Title)).Append('\n');
        sb.Append("type: ").Append(doc.Type).Append('\n');
        sb.Append("date: ").Append(doc.Updated.ToString("o", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("created: ").Append(doc.Created.ToString("o", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("path: ").Append(doc.Key).Append('\n');
        if (doc.TopicKey is not null)
        {
            sb.Append("topic_key: ").Append(JsonSerializer.Serialize(doc.TopicKey)).Append('\n');
        }

        sb.Append("---\n\n").Append(doc.Body);
        if (!doc.Body.EndsWith('\n'))
        {
            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static bool TryRead(string file, string key, out MemoryDocument? doc)
    {
        doc = null;
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        DateTimeOffset fileTime = new(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
        Dictionary<string, string> meta = new(StringComparer.OrdinalIgnoreCase);
        string body = text;
        string normalized = text.Replace("\r\n", "\n");
        if (normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            int end = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
            if (end > 0)
            {
                foreach (string line in normalized[4..end].Split('\n'))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0)
                    {
                        meta[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                    }
                }

                body = normalized[(end + 4)..].TrimStart('\n');
            }
        }

        string title = Unquote(meta.GetValueOrDefault("title")) ?? FirstHeading(body) ?? key.Split('/')[^1];
        string type = meta.GetValueOrDefault("type") is { Length: > 0 } t ? t : "note";
        DateTimeOffset updated = Date(meta.GetValueOrDefault("date")) ?? fileTime;
        DateTimeOffset created = Date(meta.GetValueOrDefault("created")) ?? updated;
        doc = new MemoryDocument(key, title, type, Unquote(meta.GetValueOrDefault("topic_key")), created, updated, body);
        return true;
    }

    private static string? Unquote(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (value.StartsWith('"'))
        {
            try
            {
                return JsonSerializer.Deserialize<string>(value);
            }
            catch (JsonException)
            {
                return value.Trim('"');
            }
        }

        return value;
    }

    private static DateTimeOffset? Date(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset d) ? d : null;

    private static string? FirstHeading(string body)
        => body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal))?[2..].Trim();

    private static string Excerpt(string body, int max)
    {
        string flat = Regex.Replace(body, @"\s+", " ").Trim();
        return flat.Length <= max ? flat : flat[..max] + "...";
    }

    private static string Quote(string word) => "\"" + word.Replace("\"", "\"\"") + "\"";
}
