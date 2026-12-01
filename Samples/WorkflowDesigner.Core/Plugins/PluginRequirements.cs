using AITaskAgent.NugetLoader;
using NuGet.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Plugins;

/// <summary>
/// An entry of <c>manifest.requires.plugins</c> (architecture §25.9): what a workflow package needs from the installed plugins, by id. Never
/// carried inside the zip.
/// </summary>
/// <param name="Id">The plugin's id.</param>
/// <param name="Origin"><c>nuget</c> or <c>folder</c>, informative (null = any).</param>
/// <param name="Min">Lowest version that works (a NuGet version); null = any.</param>
/// <param name="Sha">The SHA-512 of the plugin the package was made with; a different one is a warning. Never written automatically.</param>
public sealed record PluginRequirement(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("origin")] string? Origin = null,
    [property: JsonPropertyName("min")] string? Min = null,
    [property: JsonPropertyName("sha")] string? Sha = null);

/// <summary>An entry of the former <c>manifest.requires.extensions</c>, read only to convert it into a <see cref="PluginRequirement"/>.</summary>
public sealed record LegacyExtensionRequirement(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("min")] string? Min = null,
    [property: JsonPropertyName("sha256")] string? Sha256 = null);

/// <summary>A loaded plugin a workflow uses, with the steps that use it (what the trust dialog and the CLI show).</summary>
/// <param name="Id">The plugin's id.</param>
/// <param name="Version">The version loaded.</param>
/// <param name="Origin"><c>nuget</c> or <c>folder</c>.</param>
/// <param name="Folder">The folder of a folder plugin; null for NuGet.</param>
/// <param name="Sha512">The recorded hash (the <c>.nupkg</c>, or the folder's tree); null when unknown.</param>
/// <param name="Scope">Folder plugins: <see cref="PluginScopes"/>; null for NuGet.</param>
/// <param name="StepIds">Ids of the steps of the workflow whose type it owns, in document order.</param>
public sealed record PluginUse(string Id, string Version, string Origin, string? Folder, string? Sha512, string? Scope, IReadOnlyList<string> StepIds)
{
    /// <summary>The plugins whose steps <paramref name="document"/> uses; empty when it uses none (or the document is null).</summary>
    public static IReadOnlyList<PluginUse> Find(WorkflowDocument? document, StepCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (document == null)
        {
            return [];
        }

        Dictionary<string, (PluginIdentity Identity, List<string> Ids)> byId = new(StringComparer.OrdinalIgnoreCase);
        foreach (StepNode step in document.AllSteps())
        {
            if (catalog.Find(step.Type) is { } info && PluginIdentity.Of(info.Type) is { } identity)
            {
                if (!byId.TryGetValue(identity.Id, out (PluginIdentity Identity, List<string> Ids) entry))
                {
                    byId[identity.Id] = entry = (identity, []);
                }

                entry.Ids.Add(step.Id ?? string.Empty);
            }
        }

        PluginService? service = catalog.Plugins;
        return [.. byId.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv =>
        {
            PluginIdentity identity = kv.Value.Identity;
            InstalledPlugin? installed = service?.FindInstalled(identity.Id);
            LoadedPlugin? loaded = service?.FindLoaded(identity.Id);
            string? folder = identity.Origin == PluginOrigin.Folder ? installed?.Folder ?? loaded?.Folder : null;
            string? sha = installed != null && string.Equals(installed.Version, identity.Version, StringComparison.OrdinalIgnoreCase) ? installed.Sha512 : installed?.ApprovedSha512;
            return new PluginUse(
                identity.Id, identity.Version, PluginIdentity.OriginText(identity.Origin), folder, sha,
                folder != null ? service?.ScopeOf(folder) : null, kv.Value.Ids);
        })];
    }
}

/// <summary>A plugin the package's steps use, as the trust dialog shows it (<c>TrustDto.plugins</c>): its code runs in the host process.</summary>
public sealed record PluginTrustItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("origin")] string Origin,
    [property: JsonPropertyName("scope")] string? Scope,
    [property: JsonPropertyName("folder")] string? Folder,
    [property: JsonPropertyName("sha512")] string? Sha512,
    [property: JsonPropertyName("steps")] IReadOnlyList<string> Steps)
{
    /// <summary>The item of a use.</summary>
    public static PluginTrustItem From(PluginUse use) => new(use.Id, use.Version, use.Origin, use.Scope, use.Folder, use.Sha512, use.StepIds);
}

/// <summary>
/// What a package needs from the installed plugins, by id (architecture §25.9): the entries of <c>manifest.requires.plugins</c> are derived from
/// the workflow when the designer saves it and checked when it is validated or run.
/// </summary>
public static class PluginRequirements
{
    /// <summary>
    /// The requirements for <paramref name="document"/>: one per loaded plugin a step uses. An entry already in <paramref name="existing"/> keeps
    /// its <c>min</c>, <c>origin</c> and <c>sha</c>; a new one gets <c>min</c> = the loaded version and its origin. An entry for a plugin no step
    /// uses any more is dropped, <b>except</b> when that plugin is not loaded: the designer cannot tell which steps are its, and saving a package
    /// opened without its plugin must not forget what it needs.
    /// </summary>
    public static IReadOnlyList<PluginRequirement> Derive(WorkflowDocument document, StepCatalog catalog, IReadOnlyList<PluginRequirement>? existing)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(catalog);
        List<PluginRequirement> result = [];
        foreach (PluginUse use in PluginUse.Find(document, catalog))
        {
            PluginRequirement? kept = existing?.FirstOrDefault(e => string.Equals(e.Id, use.Id, StringComparison.OrdinalIgnoreCase));
            result.Add(kept ?? new PluginRequirement(use.Id, use.Origin, use.Version));
        }

        foreach (PluginRequirement notLoaded in (existing ?? []).Where(e => !IsLoaded(catalog, e.Id) && !result.Any(r => string.Equals(r.Id, e.Id, StringComparison.OrdinalIgnoreCase))))
        {
            result.Add(notLoaded);
        }

        return result;
    }

    /// <summary>The declared requirements of a manifest (empty when it has none).</summary>
    public static IReadOnlyList<PluginRequirement> Of(PackageManifest manifest) => manifest.Requires?.Plugins ?? [];

    /// <summary>The minimum-version check (semver); true when <paramref name="installed"/> is at least <paramref name="min"/> or either is not a version.</summary>
    public static bool AtLeast(string installed, string? min)
        => min == null
           || !NuGetVersion.TryParse(min, out NuGetVersion? wanted)
           || !NuGetVersion.TryParse(installed, out NuGetVersion? have)
           || have >= wanted;

    /// <summary>
    /// Errors and warnings for the steps of <paramref name="document"/> against the loaded plugins: <c>plugin_missing</c>, <c>plugin_version</c>
    /// and <c>step_unknown</c> are errors; a different <c>sha</c> is a warning.
    /// </summary>
    public static (List<WorkflowError> Errors, List<WorkflowWarning> Warnings) Check(
        WorkflowDocument document, YamlLineMap map, StepCatalog catalog, IReadOnlyList<PluginRequirement> requirements)
    {
        List<WorkflowError> errors = [];
        List<WorkflowWarning> warnings = [];
        PluginService? service = catalog.Plugins;
        List<string> places = [.. service?.Roots.Select(r => r.Path) ?? [], .. service != null ? [service.LoaderOptions.InstallDirectory] : Array.Empty<string>()];
        string searched = places.Count > 0 ? string.Join(", ", places) : "(no plugin service)";

        foreach (StepNode step in document.AllSteps())
        {
            if (step.Type == null || catalog.Find(step.Type) != null)
            {
                continue;
            }

            // The plugin that would provide the tag: the only requirement when there is one, else unknown.
            PluginRequirement? needed = requirements.Count == 1 ? requirements[0] : null;
            if (needed != null && !IsLoaded(catalog, needed.Id))
            {
                string minimum = needed.Min != null ? $" >= {needed.Min}" : string.Empty;
                errors.Add(new WorkflowError(
                    $"Step '{step.Id}' (type '{step.Type}') needs plugin '{needed.Id}'{minimum}, which is not installed or not loaded (searched: {searched}).",
                    map.LineOf(step), StepId: step.Id, Code: "plugin_missing"));
            }
            else if (requirements.Any(r => !IsLoaded(catalog, r.Id)))
            {
                string names = string.Join(", ", requirements.Where(r => !IsLoaded(catalog, r.Id)).Select(r => $"'{r.Id}'"));
                errors.Add(new WorkflowError(
                    $"Step '{step.Id}' (type '{step.Type}') is not a registered step type; the package requires the plugin(s) {names}, which are not installed or not loaded (searched: {searched}).",
                    map.LineOf(step), StepId: step.Id, Code: "plugin_missing"));
            }
            else
            {
                errors.Add(new WorkflowError(
                    $"Step '{step.Id}': unknown type '{step.Type}' (no step with that tag is registered).", map.LineOf(step), StepId: step.Id, Code: "step_unknown"));
            }
        }

        foreach (PluginRequirement requirement in requirements)
        {
            if (service?.FindLoaded(requirement.Id) is not { } loaded)
            {
                continue;
            }

            if (!AtLeast(loaded.Version, requirement.Min))
            {
                errors.Add(new WorkflowError(
                    $"The package needs plugin '{requirement.Id}' >= {requirement.Min}, but version {loaded.Version} is loaded ({loaded.Folder}).",
                    Code: "plugin_version"));
            }

            string? sha = service.FindInstalled(requirement.Id)?.Sha512;
            if (requirement.Sha != null && sha != null && !string.Equals(requirement.Sha, sha, StringComparison.Ordinal))
            {
                warnings.Add(new WorkflowWarning(
                    $"El paquete se hizo con otra compilación del plugin '{requirement.Id}' (sha512 distinto del instalado): comprueba que sigue funcionando."));
            }
        }

        return (errors, warnings);
    }

    /// <summary>
    /// The part of a package's trust hash that covers its plugins (architecture §25.9): <c>|plugin:</c> plus, sorted by id, each used plugin's id,
    /// origin, recorded hash and the SHA-256 of its section <c>Plugins.&lt;id&gt;</c> of <paramref name="config"/> (secret values left out: the
    /// settings the loaded plugin's schema marks <c>x-secret</c>, and encrypted values); empty when the package uses no plugin, so its hash is the one it always had. Replacing a
    /// plugin, or editing its configuration outside the designer, asks for trust again.
    /// </summary>
    public static string TrustFragment(IReadOnlyList<PluginUse> uses, JsonObject? config)
    {
        ArgumentNullException.ThrowIfNull(uses);
        if (uses.Count == 0)
        {
            return string.Empty;
        }

        JsonObject? sections = null;
        if (config != null)
        {
            JsonObject copy = (JsonObject)config.DeepClone();
            PluginConfigMigration.Migrate(copy);
            sections = EnvironmentJson.GetObject(copy, EnvironmentSections.Plugins);
        }

        var items = uses
            .OrderBy(u => u.Id, StringComparer.OrdinalIgnoreCase)
            .Select(u => new
            {
                u.Id,
                u.Origin,
                Sha512 = u.Sha512 ?? string.Empty,
                Config = EnvironmentJson.Get(sections, u.Id) is { } section ? ConfigHash(u.Id, section) : string.Empty
            });
        return "|plugin:" + JsonSerializer.Serialize(items);
    }

    /// <summary>
    /// SHA-256 of a plugin's section with its secret values replaced: exactly the settings its loaded schema marks <c>x-secret</c>
    /// (<see cref="PluginSecretFields"/>, never guessed from a name: a <c>TokenEndpoint</c> is configuration and is hashed) and any value already
    /// encrypted or masked. With the plugin not loaded, only the latter are left out.
    /// </summary>
    private static string ConfigHash(string id, JsonNode section)
    {
        JsonNode copy = section.DeepClone();
        if (copy is JsonObject root)
        {
            foreach (string[] path in PluginSecretFields.Of(id))
            {
                JsonObject? map = root;
                for (int i = 0; i < path.Length - 1 && map != null; i++)
                {
                    map = EnvironmentJson.GetObject(map, path[i]);
                }

                if (map != null && path.Length > 0 && EnvironmentJson.FindKey(map, path[^1]) is { } leaf && map[leaf] is JsonValue)
                {
                    map[leaf] = "(secret)";
                }
            }
        }

        Mask(copy);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(copy.ToJsonString())));

        static void Mask(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (string key in obj.Select(p => p.Key).ToList())
                    {
                        if (EnvironmentJson.GetString(obj, key) is { } text && (ApiKeySecrets.IsEncrypted(text) || text == ConfigStore.Mask))
                        {
                            obj[key] = "(secret)";
                        }
                        else
                        {
                            Mask(obj[key]);
                        }
                    }

                    break;
                case JsonArray array:
                    foreach (JsonNode? item in array)
                    {
                        Mask(item);
                    }

                    break;
            }
        }
    }

    private static bool IsLoaded(StepCatalog catalog, string id) => catalog.Plugins?.FindLoaded(id) != null;
}

/// <summary>
/// The rename of a package's configuration section <c>Extensions.&lt;Name&gt;</c> to <c>Plugins.&lt;id&gt;</c> (architecture §25.9): done in memory
/// when a configuration is read, written back by the next save. No alias at run time: the engine only knows <c>AITaskAgent:Plugins:&lt;id&gt;</c>.
/// </summary>
public static class PluginConfigMigration
{
    /// <summary>
    /// Moves every entry of <c>Extensions</c> into <c>Plugins</c> (an entry <c>Plugins</c> already has wins) and removes <c>Extensions</c>.
    /// True when <paramref name="config"/> changed.
    /// </summary>
    public static bool Migrate(JsonObject? config)
    {
        if (config == null || EnvironmentJson.FindKey(config, EnvironmentSections.LegacyExtensions) is not { } legacyKey)
        {
            return false;
        }

        JsonNode? legacy = config[legacyKey];
        config.Remove(legacyKey);
        if (legacy is not JsonObject entries || entries.Count == 0)
        {
            return true;
        }

        string key = EnvironmentJson.FindKey(config, EnvironmentSections.Plugins) ?? EnvironmentSections.Plugins;
        JsonObject plugins = config[key] as JsonObject ?? [];
        config[key] = plugins;
        foreach ((string name, JsonNode? value) in entries.ToList())
        {
            if (EnvironmentJson.FindKey(plugins, name) == null)
            {
                plugins[name] = value?.DeepClone();
            }
        }

        return true;
    }
}

/// <summary>
/// Where the explicit plugin folders come from, the one place that merges them for the CLI and the Web: the host's own list
/// (<c>--plugins</c>, <c>WorkflowDesigner:PluginDirectories</c>) first, then the <c>WORKFLOW_DESIGNER_PLUGINS</c> variable (separated by <c>;</c>,
/// or by the platform's path separator).
/// </summary>
public static class PluginDirectoryConfig
{
    /// <summary>The environment variable with extra plugin folders.</summary>
    public const string Variable = "WORKFLOW_DESIGNER_PLUGINS";

    /// <summary>Test hook: the value of the variable for the calling async flow only (null = read the real environment).</summary>
    internal static readonly AsyncLocal<string?> EnvironmentOverride = new();

    /// <summary>
    /// The folders, absolute, without repeats, in order. Relative paths resolve against <paramref name="baseDirectory"/> (the current directory
    /// when null). UNC and device paths are left out.
    /// </summary>
    public static List<string> Resolve(IEnumerable<string>? hostDirectories, string? baseDirectory = null)
    {
        List<string> result = [];
        string? variable = EnvironmentOverride.Value ?? Environment.GetEnvironmentVariable(Variable);
        IEnumerable<string> fromVariable = string.IsNullOrWhiteSpace(variable)
            ? []
            : variable.Split([';', Path.PathSeparator], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string raw in (hostDirectories ?? []).Concat(fromVariable))
        {
            if (string.IsNullOrWhiteSpace(raw) || PluginFolder.IsNetworkPath(raw.Trim()))
            {
                continue;
            }

            string full = Path.GetFullPath(raw.Trim(), baseDirectory ?? Directory.GetCurrentDirectory());
            if (!result.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(full);
            }
        }

        return result;
    }
}
