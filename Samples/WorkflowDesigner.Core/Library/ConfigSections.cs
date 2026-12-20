using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Library;

/// <summary>
/// The sections of a <c>config.json</c> that can be imported on their own (architecture §20.1): the checkboxes of the import form and
/// the values of <c>sections</c> in the API and of <c>--sections</c> in the CLI. Ids are lower case; <c>plugins:&lt;id&gt;</c> is one
/// plugin's own section (<c>Plugins.&lt;id&gt;</c>); the former <c>extensions:&lt;Name&gt;</c> is read as <c>plugins:&lt;Name&gt;</c>.
/// </summary>
public static class ConfigSections
{
    /// <summary><c>Providers</c> and <c>FallbackProviders</c>.</summary>
    public const string Providers = "providers";

    /// <summary><c>Profiles</c>, <c>DefaultProfile</c> and <c>ProfileDefaults</c> (the defaults of every profile).</summary>
    public const string Profiles = "profiles";

    /// <summary>The former id of <see cref="Profiles"/> (<c>roles</c>), accepted by <see cref="Normalize"/> as <see cref="Profiles"/>.</summary>
    public const string LegacyRoles = "roles";

    /// <summary>The <c>Timeouts</c> section.</summary>
    public const string Timeouts = "timeouts";

    /// <summary>The <c>Storage</c> section.</summary>
    public const string Storage = "storage";

    /// <summary>The <c>FileTools</c> section.</summary>
    public const string FileTools = "filetools";

    /// <summary>The <c>Mcp</c> servers.</summary>
    public const string Mcp = "mcp";

    /// <summary>Prefix of the id of one plugin's section: <c>plugins:Acme.Analysis</c>.</summary>
    public const string PluginPrefix = "plugins:";

    /// <summary>The former prefix (<c>extensions:</c>), accepted by <see cref="Normalize"/> as <see cref="PluginPrefix"/>.</summary>
    public const string LegacyExtensionPrefix = "extensions:";

    /// <summary>The ids that do not depend on the content, in the order the form shows them.</summary>
    public static IReadOnlyList<string> Fixed { get; } = [Providers, Profiles, Mcp, Timeouts, Storage, FileTools];

    /// <summary>
    /// What a configuration contains, section by section (only the sections it has): the form lists these with their count and names.
    /// A configuration written with the former keys (<c>Roles</c>, <c>Extensions</c>...) is described as if it had the current ones.
    /// </summary>
    public static IReadOnlyList<ConfigSectionInfo> Describe(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = (JsonObject)config.DeepClone();
        ConfigStore.Migrate(config);
        List<ConfigSectionInfo> result = [];
        Add(result, Providers, "Proveedores", Names(EnvironmentJson.GetObject(config, "Providers")));
        Add(result, Profiles, "Perfiles", Names(EnvironmentJson.GetObject(config, AITaskAgent.LLM.Configuration.LlmEnvironmentMigrator.ProfilesKey)));
        if (EnvironmentJson.Get(config, EnvironmentSections.Mcp) is JsonArray servers)
        {
            Add(result, Mcp, "Servidores MCP", servers.OfType<JsonObject>().Select(s => EnvironmentJson.GetString(s, "Name")?.Trim() ?? "?").ToList());
        }

        AddWhole(result, config, Timeouts, "Límites de tiempo", EnvironmentSections.Timeouts);
        AddWhole(result, config, Storage, "Almacenamiento", EnvironmentSections.Storage);
        AddWhole(result, config, FileTools, "Herramientas de ficheros", EnvironmentSections.FileTools);
        if (EnvironmentJson.GetObject(config, EnvironmentSections.Plugins) is { } plugins)
        {
            foreach (string name in plugins.Select(p => p.Key).Order(StringComparer.OrdinalIgnoreCase))
            {
                result.Add(new ConfigSectionInfo(PluginPrefix + name, $"Plugin {name}", 1, [name]));
            }
        }

        return result;
    }

    /// <summary>
    /// Checks the ids and returns them normalized (lower case, except the plugin's id; the former <c>roles</c> as
    /// <see cref="Profiles"/>), or <c>null</c> when none were given (= everything, the behaviour before sections existed).
    /// </summary>
    /// <exception cref="ArgumentException">An unknown id, or an empty list.</exception>
    public static IReadOnlyList<string>? Normalize(IEnumerable<string>? sections)
    {
        if (sections == null)
        {
            return null;
        }

        List<string> result = [];
        foreach (string raw in sections)
        {
            string id = raw.Trim();
            if (id.StartsWith(PluginPrefix, StringComparison.OrdinalIgnoreCase) && id.Length > PluginPrefix.Length)
            {
                id = PluginPrefix + id[PluginPrefix.Length..];
            }
            else if (id.StartsWith(LegacyExtensionPrefix, StringComparison.OrdinalIgnoreCase) && id.Length > LegacyExtensionPrefix.Length)
            {
                id = PluginPrefix + id[LegacyExtensionPrefix.Length..];
            }
            else
            {
                id = id.ToLowerInvariant();
                if (id == LegacyRoles)
                {
                    id = Profiles;
                }

                if (!Fixed.Contains(id))
                {
                    throw new ArgumentException($"Unknown section '{raw}' (providers, profiles, mcp, timeouts, storage, filetools, plugins:<id>).");
                }
            }

            if (!result.Contains(id, StringComparer.Ordinal))
            {
                result.Add(id);
            }
        }

        return result.Count > 0 ? result : throw new ArgumentException("Select at least one section.");
    }

    private static void Add(List<ConfigSectionInfo> result, string id, string label, IReadOnlyList<string> names)
    {
        if (names.Count > 0)
        {
            result.Add(new ConfigSectionInfo(id, label, names.Count, names));
        }
    }

    private static void AddWhole(List<ConfigSectionInfo> result, JsonObject config, string id, string label, string key)
    {
        if (EnvironmentJson.Get(config, key) != null)
        {
            result.Add(new ConfigSectionInfo(id, label, 1, []));
        }
    }

    private static List<string> Names(JsonObject? node) => node == null ? [] : [.. node.Select(p => p.Key)];
}

/// <summary>A section of a configuration: what the import form shows as one checkbox.</summary>
/// <param name="Id">The value of <c>sections</c> (see <see cref="ConfigSections"/>).</param>
/// <param name="Label">Spanish text of the checkbox.</param>
/// <param name="Count">How many items it has (providers, profiles, servers; 1 for a whole section).</param>
/// <param name="Names">The names of the items, when it has some.</param>
public sealed record ConfigSectionInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("names")] IReadOnlyList<string> Names);
