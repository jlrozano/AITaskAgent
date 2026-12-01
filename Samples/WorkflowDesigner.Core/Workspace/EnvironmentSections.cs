using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WorkflowDesigner.Core.Workspace;

/// <summary>
/// The sections of <c>environment.json</c> beside the LLM ones (architecture §10.1): <c>Storage</c> (where suspended
/// contexts and conversations are kept), <c>FileTools</c> (the folders the file tools may touch) and <c>Mcp</c> (MCP
/// servers whose tools the LLM steps may use). Every one is optional: an environment without them keeps contexts and
/// conversations in memory, enables the file tools on the process's working directory and has no MCP server.
/// </summary>
public static partial class EnvironmentSections
{
    /// <summary>Section of the storages: <c>{ Context: { Type, Directory }, Conversation: { Type, Directory } }</c>.</summary>
    public const string Storage = "Storage";

    /// <summary>Section of the file tools: <c>{ Enabled, RootDirectory, AdditionalAllowedDirectories }</c>.</summary>
    public const string FileTools = "FileTools";

    /// <summary>Section of the MCP servers: an array of <c>{ Name, TransportType, Command, Arguments, ... }</c>.</summary>
    public const string Mcp = "Mcp";

    /// <summary>
    /// Section of the time limits, in whole seconds: <c>{ DefaultWorkflowTimeout, DefaultStepTimeout, DefaultToolTimeout, Steps: { "&lt;tag&gt;": seconds } }</c>
    /// (see <see cref="Engine.TimeoutSettings"/>).
    /// </summary>
    public const string Timeouts = "Timeouts";

    /// <summary>Section of the secrets' bookkeeping (verifier of the master password); the Core keeps it as it is.</summary>
    public const string Secrets = "Secrets";

    /// <summary>
    /// Section of the plugins' own configuration (architecture §25.9): <c>{ "&lt;plugin id&gt;": { ... } }</c>, whatever shape the plugin's
    /// <c>IPluginConfiguration</c> describes. It reaches the engine as <c>AITaskAgent:Plugins:&lt;id&gt;</c> (its root sections lifted to the
    /// root); the Core does not validate inside it.
    /// </summary>
    public const string Plugins = "Plugins";

    /// <summary>
    /// The former name of <see cref="Plugins"/>: <see cref="WorkflowDesigner.Core.Plugins.PluginConfigMigration"/> renames it when a configuration
    /// is read. Still a reserved name, so a configuration not migrated yet is never read as an LLM provider.
    /// </summary>
    public const string LegacyExtensions = "Extensions";

    /// <summary>
    /// <c>{ "Script": { "Config": { "name": "value" } } }</c>: the read-only values the <c>config.get</c> host function returns to a package's
    /// scripts (architecture §18.4). Text values only; never secrets.
    /// </summary>
    public const string Script = "Script";

    /// <summary>The section names beside the LLM ones (they are not part of the <c>AITaskAgent:LlmProviders</c> section).</summary>
    public static IReadOnlyList<string> Names { get; } = [Storage, FileTools, Mcp, Timeouts, Secrets, Plugins, LegacyExtensions, Script];

    /// <summary>Maps of an MCP server whose values are secrets (encrypted on disk, masked by the API).</summary>
    internal static IReadOnlyList<string> SecretMaps { get; } = ["Headers", "EnvironmentVariables"];

    /// <summary>Valid <c>Storage.Context.Type</c> values.</summary>
    public static IReadOnlyList<string> ContextStorageTypes { get; } = ["memory", "file"];

    /// <summary>Valid <c>Storage.Conversation.Type</c> values.</summary>
    public static IReadOnlyList<string> ConversationStorageTypes { get; } = ["memory", "file", "yaml"];

    /// <summary>Valid <c>Mcp[].TransportType</c> values (those of <c>McpIntegration.Configuration.McpTransportType</c>).</summary>
    public static IReadOnlyList<string> TransportTypes { get; } = ["Stdio", "StreamableHttp", "Sse"];

    /// <summary>
    /// Problems of the three sections: a section of the wrong shape, an unknown storage type, a file storage without
    /// directory, an MCP server without name, with a repeated name, with an unknown transport, without the command
    /// (Stdio) or URL (HTTP) it needs, or with header / environment values that are not text. Undefined
    /// <c>${VARIABLE}</c>s are not errors here: they depend on the machine that runs.
    /// </summary>
    public static IReadOnlyList<string> Validate(JsonObject? environment)
        => [.. ValidateStorage(environment), .. ValidateFileTools(environment), .. ValidateMcp(environment), .. ValidateTimeouts(environment)];

    /// <summary>Problems of <c>Storage</c>.</summary>
    public static IReadOnlyList<string> ValidateStorage(JsonObject? environment)
    {
        List<string> errors = [];
        JsonNode? node = EnvironmentJson.Get(environment, Storage);
        if (node == null)
        {
            return errors;
        }

        if (node is not JsonObject storage)
        {
            errors.Add("Storage must be an object.");
            return errors;
        }

        CheckEntry(errors, storage, "Context", ContextStorageTypes);
        CheckEntry(errors, storage, "Conversation", ConversationStorageTypes);
        return errors;
    }

    private static void CheckEntry(List<string> errors, JsonObject storage, string name, IReadOnlyList<string> allowed)
    {
        JsonNode? node = EnvironmentJson.Get(storage, name);
        if (node == null)
        {
            return;
        }

        if (node is not JsonObject entry)
        {
            errors.Add($"Storage.{name} must be an object.");
            return;
        }

        JsonNode? typeNode = EnvironmentJson.Get(entry, "Type");
        string type = "memory";
        if (typeNode != null)
        {
            if (EnvironmentJson.GetString(entry, "Type") is not { } text || !allowed.Contains(text.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"Storage.{name}.Type must be one of: {string.Join(", ", allowed)}.");
                return;
            }

            type = text.Trim().ToLowerInvariant();
        }

        JsonNode? directory = EnvironmentJson.Get(entry, "Directory");
        if (directory != null && EnvironmentJson.GetString(entry, "Directory") == null)
        {
            errors.Add($"Storage.{name}.Directory must be text.");
        }
        else if (type != "memory" && string.IsNullOrWhiteSpace(EnvironmentJson.GetString(entry, "Directory")))
        {
            errors.Add($"Storage.{name}.Type is '{type}', which stores files, but Storage.{name}.Directory is empty.");
        }
    }

    /// <summary>Problems of <c>FileTools</c>.</summary>
    public static IReadOnlyList<string> ValidateFileTools(JsonObject? environment)
    {
        List<string> errors = [];
        JsonNode? node = EnvironmentJson.Get(environment, FileTools);
        if (node == null)
        {
            return errors;
        }

        if (node is not JsonObject fileTools)
        {
            errors.Add("FileTools must be an object.");
            return errors;
        }

        if (EnvironmentJson.Get(fileTools, "Enabled") is { } enabled
            && !(enabled is JsonValue value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False))
        {
            errors.Add("FileTools.Enabled must be true or false.");
        }

        if (EnvironmentJson.Get(fileTools, "RootDirectory") != null && EnvironmentJson.GetString(fileTools, "RootDirectory") == null)
        {
            errors.Add("FileTools.RootDirectory must be text (empty = the working directory of the process).");
        }

        JsonNode? additional = EnvironmentJson.Get(fileTools, "AdditionalAllowedDirectories");
        if (additional != null && (additional is not JsonArray list || list.Any(i => !IsString(i))))
        {
            errors.Add("FileTools.AdditionalAllowedDirectories must be a list of folders (text).");
        }

        return errors;
    }

    /// <summary>
    /// Problems of <c>Timeouts</c>: a section of the wrong shape, a limit that is not a whole number of seconds between 1 and
    /// 86400, an unknown key, a <c>Steps</c> entry with an empty tag. A tag that no registered step has is not an error here
    /// (the package may come from a build with other step types): the editor warns about it.
    /// </summary>
    public static IReadOnlyList<string> ValidateTimeouts(JsonObject? environment)
    {
        List<string> errors = [];
        JsonNode? node = EnvironmentJson.Get(environment, Timeouts);
        if (node == null)
        {
            return errors;
        }

        if (node is not JsonObject timeouts)
        {
            errors.Add("Timeouts must be an object.");
            return errors;
        }

        foreach ((string key, JsonNode? value) in timeouts)
        {
            if (key.Equals("DefaultWorkflowTimeout", StringComparison.OrdinalIgnoreCase) || key.Equals("DefaultStepTimeout", StringComparison.OrdinalIgnoreCase)
                || key.Equals("DefaultToolTimeout", StringComparison.OrdinalIgnoreCase))
            {
                CheckSeconds(errors, $"Timeouts.{key}", value);
            }
            else if (key.Equals("Steps", StringComparison.OrdinalIgnoreCase))
            {
                if (value is not JsonObject steps)
                {
                    errors.Add("Timeouts.Steps must be an object of step tag → seconds.");
                    continue;
                }

                foreach ((string tag, JsonNode? seconds) in steps)
                {
                    if (string.IsNullOrWhiteSpace(tag))
                    {
                        errors.Add("Timeouts.Steps has an entry without step tag.");
                    }
                    else
                    {
                        CheckSeconds(errors, $"Timeouts.Steps.{tag}", seconds);
                    }
                }
            }
            else
            {
                errors.Add($"Timeouts.{key} is not a known setting (DefaultWorkflowTimeout, DefaultStepTimeout, DefaultToolTimeout, Steps).");
            }
        }

        return errors;
    }

    private static void CheckSeconds(List<string> errors, string label, JsonNode? value)
    {
        if (Engine.TimeoutSettings.Seconds(value) == null)
        {
            errors.Add($"{label} must be a whole number of seconds between 1 and {Engine.TimeoutSettings.MaxSeconds}.");
        }
    }

    /// <summary>Problems of <c>Mcp</c>.</summary>
    public static IReadOnlyList<string> ValidateMcp(JsonObject? environment)
    {
        List<string> errors = [];
        JsonNode? node = EnvironmentJson.Get(environment, Mcp);
        if (node == null)
        {
            return errors;
        }

        if (node is not JsonArray servers)
        {
            errors.Add("Mcp must be a list of servers.");
            return errors;
        }

        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < servers.Count; i++)
        {
            if (servers[i] is not JsonObject server)
            {
                errors.Add($"Mcp[{i}] must be an object.");
                continue;
            }

            string? name = EnvironmentJson.GetString(server, "Name");
            string label = string.IsNullOrWhiteSpace(name) ? $"Mcp[{i}]" : $"MCP server '{name}'";
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add($"Mcp[{i}] has no Name.");
            }
            else if (!names.Add(name.Trim()))
            {
                errors.Add($"MCP server name '{name}' is repeated; names must be unique.");
            }

            string? transport = EnvironmentJson.GetString(server, "TransportType");
            string? known = TransportTypes.FirstOrDefault(t => string.Equals(t, transport?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (known == null)
            {
                errors.Add($"{label}: TransportType must be one of: {string.Join(", ", TransportTypes)}.");
            }
            else if (known == "Stdio" && string.IsNullOrWhiteSpace(EnvironmentJson.GetString(server, "Command")))
            {
                errors.Add($"{label}: a Stdio server needs a Command.");
            }
            else if (known != "Stdio" && string.IsNullOrWhiteSpace(EnvironmentJson.GetString(server, "Url")))
            {
                errors.Add($"{label}: a {known} server needs a Url.");
            }

            foreach (string key in new[] { "Command", "WorkingDirectory", "Url" })
            {
                if (EnvironmentJson.Get(server, key) != null && EnvironmentJson.GetString(server, key) == null)
                {
                    errors.Add($"{label}: {key} must be text.");
                }
            }

            JsonNode? arguments = EnvironmentJson.Get(server, "Arguments");
            if (arguments != null && (arguments is not JsonArray args || args.Any(a => !IsString(a))))
            {
                errors.Add($"{label}: Arguments must be a list of texts.");
            }

            foreach (string map in SecretMaps)
            {
                JsonNode? values = EnvironmentJson.Get(server, map);
                if (values != null && (values is not JsonObject obj || obj.Any(kv => !IsString(kv.Value))))
                {
                    errors.Add($"{label}: {map} must be an object of texts.");
                }
            }

            if (EnvironmentJson.Get(server, "TimeoutSeconds") is { } timeout
                && !(timeout is JsonValue t && t.TryGetValue(out int seconds) && seconds is > 0 and <= 600))
            {
                errors.Add($"{label}: TimeoutSeconds must be a whole number between 1 and 600.");
            }
        }

        return errors;
    }

    /// <summary>
    /// <paramref name="text"/> with every <c>${NAME}</c> replaced by the environment variable <c>NAME</c>.
    /// <c>${HOME}</c> falls back to the user's profile folder when <c>HOME</c> is not defined (Windows). A variable that
    /// is not defined is left as written and returned in <paramref name="undefined"/>.
    /// </summary>
    public static string Expand(string text, out IReadOnlyList<string> undefined)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<string> missing = [];
        string result = VariableRegex().Replace(text, match =>
        {
            string name = match.Groups[1].Value;
            string? value = Environment.GetEnvironmentVariable(name);
            if (value == null && name == "HOME")
            {
                value = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile ? profile : null;
            }

            if (value == null)
            {
                missing.Add(name);
                return match.Value;
            }

            return value;
        });

        undefined = missing;
        return result;
    }

    private static bool IsString(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String;

    [GeneratedRegex(@"\$\{(\w+)\}")]
    private static partial Regex VariableRegex();
}
