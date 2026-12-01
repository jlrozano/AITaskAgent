using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Sessions;

/// <summary>
/// What <c>sessions/&lt;id&gt;.json</c> holds: the session as the API shows it, plus what only the Core needs.
/// </summary>
internal sealed record SessionFile
{
    [JsonPropertyName("version")]
    public int Version { get; init; } = 1;

    /// <summary>True while the title is the default one (replaced by the start of the first input).</summary>
    [JsonPropertyName("autoTitle")]
    public bool AutoTitle { get; init; }

    /// <summary>Turn number → process running it (<c>pid:startTicks</c>), while it is <c>running</c>.</summary>
    [JsonPropertyName("owners")]
    public Dictionary<string, string> Owners { get; init; } = [];

    [JsonPropertyName("session")]
    public required SessionDto Session { get; init; }
}

/// <summary>
/// The sessions (architecture §11): one JSON file per session in <c>&lt;data&gt;/sessions/</c>, written atomically.
/// Ids are workspace names (<c>[A-Za-z0-9._-]+</c>, no <c>..</c>, no Windows device names: <see cref="WorkspaceStore.ValidateName"/>),
/// checked before they become paths.
/// </summary>
public sealed class SessionStore
{
    /// <summary>Extension of session files.</summary>
    public const string Extension = ".json";

    /// <summary>Default title length (the start of the first input).</summary>
    public const int TitleLength = 60;

    private static readonly JsonSerializerOptions FileJson = new(WorkflowJson.Options) { WriteIndented = true };

    /// <summary>Opens the store of the data folder <paramref name="dataDirectory"/> (the folder is created on the first write).</summary>
    public SessionStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        Directory = Path.Combine(Path.GetFullPath(dataDirectory), "sessions");
    }

    /// <summary>Absolute folder of the session files.</summary>
    public string Directory { get; }

    /// <summary>The session; <see cref="KeyNotFoundException"/> when it does not exist.</summary>
    /// <exception cref="InvalidWorkspaceNameException">Invalid id.</exception>
    public SessionDto Get(string id) => (ReadFile(id) ?? throw NotFound(id)).Session;

    /// <summary>The sessions (of the package <paramref name="packageId"/> when given), most recently active first. Unreadable files are skipped.</summary>
    public IReadOnlyList<SessionSummaryDto> List(string? packageId = null)
        => [.. ReadAll()
            .Select(f => f.Session)
            .Where(s => packageId == null || string.Equals(s.PackageId, packageId, StringComparison.Ordinal))
            .OrderByDescending(s => s.UpdatedAt)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .Select(Summary)];

    /// <summary>Deletes the session file; false when there was none.</summary>
    /// <exception cref="InvalidWorkspaceNameException">Invalid id.</exception>
    public bool Delete(string id)
    {
        string path = PathOf(id);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    /// <summary>The summary of a session.</summary>
    public static SessionSummaryDto Summary(SessionDto session) => new()
    {
        Id = session.Id,
        Workflow = session.Workflow,
        PackageId = session.PackageId,
        Orphaned = session.Orphaned,
        Title = session.Title,
        Turns = session.Items.Count,
        UpdatedAt = session.UpdatedAt
    };

    /// <summary>
    /// The default title for <paramref name="input"/>: a text as is, an object or array by its first text (depth first),
    /// anything else as compact JSON; whitespace collapsed, at most <see cref="TitleLength"/> characters (cut with «…»).
    /// </summary>
    public static string DefaultTitle(JsonNode? input)
    {
        string text = FirstText(input) ?? input?.ToJsonString() ?? string.Empty;
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= TitleLength ? text : text[..(TitleLength - 1)].TrimEnd() + "…";
    }

    /// <summary>
    /// <paramref name="value"/> within <paramref name="maxChars"/>: unchanged when it fits; otherwise the start of the text
    /// (or of its compact JSON), as a text, and true.
    /// </summary>
    public static (JsonNode? Value, bool Truncated) Truncate(JsonNode? value, int maxChars)
    {
        if (value == null)
        {
            return (null, false);
        }

        string text = value is JsonValue v && v.TryGetValue(out string? s) ? s : value.ToJsonString(WorkflowJson.Options);
        if (text.Length <= Math.Max(0, maxChars))
        {
            return (value.DeepClone(), false);
        }

        int cut = Math.Max(0, maxChars);
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return (JsonValue.Create(text[..cut]), true);
    }

    // ── File access (the manager serializes it per session) ──────────────────

    internal SessionFile? ReadFile(string id)
    {
        string path = PathOf(id);
        if (!File.Exists(path))
        {
            return null;
        }

        SessionFile? file = JsonSerializer.Deserialize<SessionFile>(File.ReadAllText(path), FileJson);
        return file?.Session.Id == id ? file : throw new InvalidDataException($"Session file '{id}{Extension}' is not a session of that id.");
    }

    internal void WriteFile(SessionFile file)
        => WorkspaceStore.WriteAtomic(PathOf(file.Session.Id), JsonSerializer.Serialize(file, FileJson));

    internal IEnumerable<SessionFile> ReadAll()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            yield break;
        }

        foreach (string path in System.IO.Directory.EnumerateFiles(Directory, "*" + Extension))
        {
            string id = Path.GetFileNameWithoutExtension(path);
            if (!WorkspaceStore.IsValidName(id))
            {
                continue;
            }

            SessionFile? file;
            try
            {
                file = ReadFile(id);
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or NotSupportedException)
            {
                continue;
            }

            if (file != null)
            {
                yield return file;
            }
        }
    }

    internal bool Exists(string id) => File.Exists(PathOf(id));

    private string PathOf(string id) => WorkspaceStore.ResolvePath(Directory, id, Extension);

    internal static KeyNotFoundException NotFound(string id) => new($"Session '{id}' does not exist.");

    private static string? FirstText(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue(out string? text) => string.IsNullOrWhiteSpace(text) ? null : text,
        JsonObject obj => obj.Select(kv => FirstText(kv.Value)).FirstOrDefault(t => t != null),
        JsonArray array => array.Select(FirstText).FirstOrDefault(t => t != null),
        _ => null
    };
}
