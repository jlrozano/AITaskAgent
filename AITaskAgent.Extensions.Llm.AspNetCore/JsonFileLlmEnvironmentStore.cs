using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AITaskAgent.LLM.AspNetCore;

/// <summary>
/// Keeps the section inside a JSON file (an <c>appsettings.json</c>). The rest of the file is preserved; the file is replaced
/// atomically (temporary file in the same folder, then move). Comments and trailing commas are accepted when reading and are
/// lost when the file is written.
/// </summary>
public sealed class JsonFileLlmEnvironmentStore(string path, string sectionPath = JsonFileLlmEnvironmentStore.DefaultSectionPath) : ILlmEnvironmentStore
{
    /// <summary>The section the framework binds.</summary>
    public const string DefaultSectionPath = "AITaskAgent:LlmProviders";

    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _path = Path.GetFullPath(path);
    private readonly string[] _segments = sectionPath.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <inheritdoc />
    public async Task<JsonObject?> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            JsonObject? root = await LoadAsync(cancellationToken).ConfigureAwait(false);
            JsonNode? node = root;
            foreach (string segment in _segments)
            {
                node = node is JsonObject obj && Find(obj, segment) is { } key ? obj[key] : null;
            }

            return node as JsonObject;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task WriteAsync(JsonObject section, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(section);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            JsonObject root = await LoadAsync(cancellationToken).ConfigureAwait(false) ?? [];
            JsonObject parent = root;
            for (int i = 0; i < _segments.Length - 1; i++)
            {
                string key = Find(parent, _segments[i]) ?? _segments[i];
                if (parent[key] is not JsonObject next)
                {
                    next = [];
                    parent[key] = next;
                }

                parent = next;
            }

            string last = Find(parent, _segments[^1]) ?? _segments[^1];
            parent[last] = section.DeepClone();

            string? directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string temp = _path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temp, root.ToJsonString(WriteOptions), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                File.Move(temp, _path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JsonObject?> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        string text = await File.ReadAllTextAsync(_path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return JsonNode.Parse(text, documentOptions: ReadOptions) as JsonObject
            ?? throw new InvalidOperationException($"'{_path}' does not hold a JSON object.");
    }

    private static string? Find(JsonObject obj, string name)
        => obj.Select(p => p.Key).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
}
