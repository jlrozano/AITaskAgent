using McpIntegration.Configuration;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Engine;

/// <summary>Where a run keeps suspended contexts and conversations (<c>Storage</c> of <c>config.json</c>).</summary>
/// <param name="ContextType"><c>memory</c> or <c>file</c>.</param>
/// <param name="ContextDirectory">Absolute folder of a file storage (still with <c>${VAR}</c> when a variable is undefined).</param>
/// <param name="ConversationType"><c>memory</c>, <c>file</c> or <c>yaml</c>.</param>
/// <param name="ConversationDirectory">Absolute folder of a file storage.</param>
internal sealed record StorageSettings(string ContextType, string? ContextDirectory, string ConversationType, string? ConversationDirectory)
{
    public bool ContextInMemory => ContextType == "memory";

    public bool ConversationInMemory => ConversationType == "memory";
}

/// <summary>The roots of the file tools for a run (<c>FileTools</c> of <c>environment.json</c>).</summary>
/// <param name="Enabled">False removes the file tools from the run.</param>
/// <param name="Root">Absolute primary root: relative paths resolve against it.</param>
/// <param name="Additional">Absolute extra folders the tools may touch.</param>
/// <param name="Warnings">Folders left out because a <c>${VARIABLE}</c> they use is not defined.</param>
internal sealed record FileToolsSettings(bool Enabled, string Root, IReadOnlyList<string> Additional, IReadOnlyList<string> Warnings);

/// <summary>
/// What the sections of <c>environment.json</c> beside the LLM ones mean for an engine: resolved paths, expanded
/// variables, MCP configurations. Reads an environment already validated by <see cref="EnvironmentSections"/>; anything
/// of the wrong shape is taken as absent.
/// </summary>
internal static class EngineSettings
{
    /// <summary>The environment without <c>Storage</c>, <c>FileTools</c> and <c>Mcp</c>: the <c>AITaskAgent:LlmProviders</c> section.</summary>
    public static JsonObject LlmSection(JsonObject environment)
    {
        JsonObject copy = (JsonObject)environment.DeepClone();
        foreach (string key in copy.Select(kv => kv.Key).Where(k => EnvironmentSections.Names.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
        {
            copy.Remove(key);
        }

        return copy;
    }

    /// <summary>The storages; a relative directory is resolved against <paramref name="baseDirectory"/> (<c>&lt;data&gt;/packages/&lt;id&gt;</c>).</summary>
    public static StorageSettings Storage(JsonObject? environment, string baseDirectory)
    {
        JsonObject? storage = EnvironmentJson.GetObject(environment, EnvironmentSections.Storage);
        (string contextType, string? contextDir) = Entry(EnvironmentJson.GetObject(storage, "Context"), baseDirectory);
        (string conversationType, string? conversationDir) = Entry(EnvironmentJson.GetObject(storage, "Conversation"), baseDirectory);
        return new StorageSettings(contextType, contextDir, conversationType, conversationDir);
    }

    private static (string Type, string? Directory) Entry(JsonObject? entry, string baseDirectory)
    {
        string type = EnvironmentJson.GetString(entry, "Type")?.Trim().ToLowerInvariant() is { Length: > 0 } t ? t : "memory";
        if (type == "memory" || EnvironmentJson.GetString(entry, "Directory") is not { Length: > 0 } raw)
        {
            return (type, null);
        }

        string expanded = EnvironmentSections.Expand(raw.Trim(), out IReadOnlyList<string> undefined);
        // With an undefined variable the text goes to the framework as is: it refuses it naming the key.
        return (type, undefined.Count > 0 ? expanded : Path.GetFullPath(expanded, baseDirectory));
    }

    /// <summary>
    /// The file tools' roots: <c>RootDirectory</c> (empty = the process's working directory; relative = against it) and
    /// <c>AdditionalAllowedDirectories</c>, with variables expanded. A folder whose variable is undefined is left out
    /// with a warning; a root whose variable is undefined falls back to the working directory with a warning.
    /// </summary>
    public static FileToolsSettings FileTools(JsonObject? environment)
    {
        JsonObject? section = EnvironmentJson.GetObject(environment, EnvironmentSections.FileTools);
        bool enabled = EnvironmentJson.Get(section, "Enabled") is not JsonValue value || !value.TryGetValue(out bool flag) || flag;
        string cwd = Directory.GetCurrentDirectory();
        List<string> warnings = [];

        string root = cwd;
        if (EnvironmentJson.GetString(section, "RootDirectory") is { Length: > 0 } rawRoot && !string.IsNullOrWhiteSpace(rawRoot))
        {
            string expanded = EnvironmentSections.Expand(rawRoot.Trim(), out IReadOnlyList<string> undefined);
            if (undefined.Count > 0)
            {
                warnings.Add($"FileTools.RootDirectory '{rawRoot}' uses undefined variable(s) {string.Join(", ", undefined)}; the working directory '{cwd}' is used instead.");
            }
            else
            {
                root = Path.GetFullPath(expanded, cwd);
            }
        }

        List<string> additional = [];
        foreach (string raw in (EnvironmentJson.Get(section, "AdditionalAllowedDirectories") as JsonArray ?? [])
                     .Select(n => n is JsonValue v && v.TryGetValue(out string? s) ? s : null).OfType<string>())
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string expanded = EnvironmentSections.Expand(raw.Trim(), out IReadOnlyList<string> undefined);
            if (undefined.Count > 0)
            {
                warnings.Add($"FileTools.AdditionalAllowedDirectories: '{raw}' is left out: undefined variable(s) {string.Join(", ", undefined)}.");
                continue;
            }

            if (!Path.IsPathFullyQualified(expanded))
            {
                warnings.Add($"FileTools.AdditionalAllowedDirectories: '{raw}' is left out: it must be an absolute folder.");
                continue;
            }

            additional.Add(Path.GetFullPath(expanded));
        }

        return new FileToolsSettings(enabled, root, additional, warnings);
    }

    /// <summary>
    /// The MCP servers, as <see cref="McpServerConfig"/>s with every text expanded. Takes the engine's environment
    /// (secrets decrypted). A server that cannot be configured goes to <c>Problems</c> instead.
    /// </summary>
    public static (IReadOnlyList<McpServerConfig> Servers, IReadOnlyList<string> Problems) Mcp(JsonObject? environment)
    {
        List<McpServerConfig> servers = [];
        List<string> problems = [];
        foreach (JsonObject server in (EnvironmentJson.Get(environment, EnvironmentSections.Mcp) as JsonArray ?? []).OfType<JsonObject>())
        {
            string name = EnvironmentJson.GetString(server, "Name")?.Trim() ?? string.Empty;
            List<string> undefined = [];
            string? Text(string? raw)
            {
                if (raw == null)
                {
                    return null;
                }

                string expanded = EnvironmentSections.Expand(raw, out IReadOnlyList<string> missing);
                undefined.AddRange(missing);
                return expanded;
            }

            Dictionary<string, string> Map(string key) => (EnvironmentJson.GetObject(server, key) ?? [])
                .Where(kv => kv.Value is JsonValue)
                .ToDictionary(kv => kv.Key, kv => Text(kv.Value!.GetValue<string>()) ?? string.Empty, StringComparer.Ordinal);

            try
            {
                McpServerConfig config = new()
                {
                    Name = name,
                    TransportType = Enum.Parse<McpTransportType>(EnvironmentJson.GetString(server, "TransportType")?.Trim() ?? string.Empty, ignoreCase: true),
                    Command = Text(EnvironmentJson.GetString(server, "Command")) is { Length: > 0 } c ? c : null,
                    Arguments = [.. (EnvironmentJson.Get(server, "Arguments") as JsonArray ?? [])
                        .Select(a => a is JsonValue v && v.TryGetValue(out string? s) ? Text(s) : null).OfType<string>()],
                    WorkingDirectory = Text(EnvironmentJson.GetString(server, "WorkingDirectory")) is { Length: > 0 } w ? w : null,
                    Url = Text(EnvironmentJson.GetString(server, "Url")) is { Length: > 0 } u ? u : null,
                    EnvironmentVariables = Map("EnvironmentVariables"),
                    Headers = Map("Headers"),
                    TimeoutSeconds = EnvironmentJson.Get(server, "TimeoutSeconds") is JsonValue t && t.TryGetValue(out int seconds) && seconds > 0 ? seconds : 30
                };

                if (undefined.Count > 0)
                {
                    problems.Add($"MCP server '{name}' uses undefined variable(s) {string.Join(", ", undefined.Distinct())}; it is not started.");
                    continue;
                }

                config.Validate();
                servers.Add(config);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                problems.Add($"MCP server '{name}' is not valid: {ex.Message}");
            }
        }

        return (servers, problems);
    }
}
