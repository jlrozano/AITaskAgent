using WorkflowDesigner.Core.Engine;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;
using YamlReader = WorkflowDesigner.Core.Documents.YamlReader;

namespace WorkflowDesigner.Cli;

/// <summary>Reads a <c>config.json</c> the way the Core does (keys without distinguishing case), without ever returning a secret.</summary>
internal static class ConfigJson
{
    public static JsonNode? Get(JsonObject? obj, string key)
        => obj?.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    public static JsonObject? Object(JsonObject? obj, string key) => Get(obj, key) as JsonObject;

    public static string? Text(JsonObject? obj, string key)
        => Get(obj, key) is JsonValue v && v.TryGetValue(out string? text) ? text : null;

    public static bool? Bool(JsonObject? obj, string key)
        => Get(obj, key) is JsonValue v && v.TryGetValue(out bool flag) ? flag : null;

    public static IReadOnlyList<string> Texts(JsonObject? obj, string key)
        => Get(obj, key) is JsonArray array
            ? [.. array.Select(n => n is JsonValue v && v.TryGetValue(out string? s) ? s : null).OfType<string>()]
            : [];

    /// <summary>The <c>config.json</c> of package contents (an empty object when it has none or it is not an object).</summary>
    public static JsonObject Of(PackageContents contents)
    {
        try
        {
            return JsonNode.Parse(contents.TryGetText(PackageFormat.ConfigEntry) ?? "{}") as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>An MCP server of a configuration, without its secrets (environment variable and header values are never read).</summary>
internal sealed record McpServerSummary(
    string Name, string Transport, string? Command, IReadOnlyList<string> Arguments, string? Url,
    IReadOnlyList<string> EnvironmentVariableNames, IReadOnlyList<string> HeaderNames)
{
    public bool IsStdio => string.Equals(Transport, "Stdio", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What a configuration lets a workflow reach: storage, FileTools folders, MCP servers (specification §8).</summary>
internal sealed record ConfigSummary(
    string ContextStorage, string? ContextDirectory, string ConversationStorage, string? ConversationDirectory,
    bool FileToolsEnabled, string? FileToolsRoot, IReadOnlyList<string> FileToolsFolders,
    IReadOnlyList<McpServerSummary> Mcp,
    IReadOnlyList<(string Name, string ServiceType, string KeyKind)> Providers,
    IReadOnlyList<string> Roles)
{
    public static ConfigSummary Of(JsonObject? config)
    {
        var storage = ConfigJson.Object(config, "Storage");
        var context = ConfigJson.Object(storage, "Context");
        var conversation = ConfigJson.Object(storage, "Conversation");
        var fileTools = ConfigJson.Object(config, "FileTools");

        var mcp = new List<McpServerSummary>();
        if (ConfigJson.Get(config, "Mcp") is JsonArray servers)
        {
            foreach (var server in servers.OfType<JsonObject>())
            {
                mcp.Add(new McpServerSummary(
                    ConfigJson.Text(server, "Name") ?? "(unnamed)",
                    ConfigJson.Text(server, "TransportType") ?? "Stdio",
                    ConfigJson.Text(server, "Command"),
                    ConfigJson.Texts(server, "Arguments"),
                    SafeUrl(ConfigJson.Text(server, "Url")),
                    ConfigJson.Object(server, "EnvironmentVariables")?.Select(kv => kv.Key).ToList() ?? [],
                    ConfigJson.Object(server, "Headers")?.Select(kv => kv.Key).ToList() ?? []));
            }
        }

        var providers = new List<(string, string, string)>();
        if (ConfigJson.Object(config, "Providers") is { } map)
        {
            foreach (var (name, node) in map)
            {
                var provider = node as JsonObject;
                providers.Add((name, ConfigJson.Text(provider, "ServiceType") ?? "?", KeyKind(ConfigJson.Text(provider, "ApiKey"))));
            }
        }

        return new ConfigSummary(
            ConfigJson.Text(context, "Type")?.Trim().ToLowerInvariant() ?? "memory",
            ConfigJson.Text(context, "Directory"),
            ConfigJson.Text(conversation, "Type")?.Trim().ToLowerInvariant() ?? "memory",
            ConfigJson.Text(conversation, "Directory"),
            ConfigJson.Bool(fileTools, "Enabled") ?? true,
            ConfigJson.Text(fileTools, "RootDirectory"),
            ConfigJson.Texts(fileTools, "AdditionalAllowedDirectories"),
            mcp,
            providers,
            ConfigJson.Object(config, "Roles")?.Select(kv => kv.Key).ToList() ?? []);
    }

    /// <summary>How a key is stored, never its value: <c>none</c>, <c>variable</c> (<c>${VAR}</c>), <c>enc:v1</c>, <c>enc:v2</c> or <c>literal</c>.</summary>
    private static string KeyKind(string? key)
        => string.IsNullOrEmpty(key) ? "none"
            : key.StartsWith("enc:v2:", StringComparison.Ordinal) ? "enc:v2"
            : key.StartsWith("enc:v1:", StringComparison.Ordinal) ? "enc:v1"
            : ConfigStore.IsVariable(key) ? "variable"
            : "literal";

    /// <summary>Scheme, host, port and path of a URL: a query string or user info may carry a token.</summary>
    private static string? SafeUrl(string? url)
    {
        if (url == null)
        {
            return null;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Host}{(uri.IsDefaultPort ? string.Empty : ":" + uri.Port)}{uri.AbsolutePath}"
            : "(a URL with variables)";
    }

    /// <summary>One stderr line per MCP server that starts a process on this machine.</summary>
    public IEnumerable<string> StdioWarnings()
        => Mcp.Where(m => m.IsStdio).Select(m => $"warning: this package starts the MCP server '{m.Name}' as a local process: {m.Command}");
}

/// <summary>
/// The external commands (<c>ExecStep</c>) a workflow would run, for <c>package info</c> and the warnings of <c>run</c> and
/// <c>validate</c>. Never environment values nor stdin: only what <see cref="ExecCommand"/> holds.
/// </summary>
internal static class ExecSummary
{
    /// <summary>The commands of the workflow text; none when it is missing or does not read (the run reports that itself).</summary>
    public static IReadOnlyList<ExecCommand> Of(string? yaml, YamlReader reader, StepCatalog catalog)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            return [];
        }

        try
        {
            return ExecCommands.Find(reader.Read(yaml).Document, catalog);
        }
        catch (WorkflowDesigner.Core.Documents.WorkflowYamlException)
        {
            return [];
        }
    }

    /// <summary>One stderr line per command: executable, how many arguments are dynamic, environment names, inheritance.</summary>
    public static IEnumerable<string> Warnings(IEnumerable<ExecCommand> commands)
        => commands.Select(c =>
        {
            var details = new List<string> { $"{c.Args.Count} argument(s), {c.DynamicArgumentCount} dynamic" };
            if (c.EnvNames.Count > 0)
            {
                details.Add("sets " + string.Join(", ", c.EnvNames));
            }

            if (c.InheritsAllEnvironment)
            {
                details.Add("inherits the whole environment");
            }

            return $"warning: this package runs the external command '{c.Executable}' (step '{c.StepId}': {string.Join("; ", details)})";
        });
}

/// <summary>
/// The C# a package carries (architecture section 15.5), for <c>package info</c> and the notices of <c>run</c> and <c>validate</c>: the code of
/// each <c>CSharpStep</c> and the shared file, with their sizes and hashes (the code itself is not printed).
/// </summary>
internal static class CSharpSummary
{
    /// <summary>The C# of the workflow text and the shared file; empty when there is none or the workflow does not read.</summary>
    public static PackageCSharp Of(string? yaml, string? shared, YamlReader reader, StepCatalog catalog)
    {
        WorkflowDesigner.Core.Documents.WorkflowDocument? document = null;
        if (!string.IsNullOrWhiteSpace(yaml))
        {
            try
            {
                document = reader.Read(yaml).Document;
            }
            catch (WorkflowDesigner.Core.Documents.WorkflowYamlException)
            {
                // The run or validation reports that itself.
            }
        }

        return CSharpCode.Find(document, catalog, shared);
    }

    /// <summary>One stderr line per step with code and one for the shared file: C# runs in this process, with its permissions.</summary>
    public static IEnumerable<string> Warnings(PackageCSharp csharp)
        => csharp.Steps.Select(s => $"warning: this package runs C# code in this process (step '{s.StepId}': {s.LineCount} line(s), sha256 {s.Sha256[..12]})")
            .Concat(csharp.Shared == null
                ? []
                : [$"warning: this package runs C# code in this process (shared declarations csharp/shared.cs: {csharp.Shared.LineCount} line(s), sha256 {csharp.Shared.Sha256[..12]})"]);
}

/// <summary>
/// The JavaScript a package carries (architecture §18.4), for <c>package info</c> and the notices of <c>run</c> and <c>validate</c>: its libraries
/// (sandboxed JavaScript, with their sizes and hashes) and the host functions it asks for, with whether this host grants them.
/// </summary>
internal static class ScriptSummary
{
    /// <summary>The JavaScript of package contents (a zip or a folder read with <see cref="PackageArchive"/>).</summary>
    public static PackageScriptInfo Of(WorkflowDesignerOptions options, PackageContents contents)
        => PackageScripts.Describe(
            options,
            contents.Entries
                .Where(e => e.Key.StartsWith(PackageFormat.ScriptsFolder + "/", StringComparison.Ordinal) && e.Key.EndsWith(".js", StringComparison.Ordinal))
                .Select(e => KeyValuePair.Create(e.Key[(PackageFormat.ScriptsFolder.Length + 1)..^3], System.Text.Encoding.UTF8.GetString(e.Value))),
            PackageScripts.Requested(contents.Manifest));

    /// <summary>One stderr line per library and one per host function the package asks for.</summary>
    public static IEnumerable<string> Warnings(PackageScriptInfo scripts)
        => scripts.Libraries.Select(l => $"warning: this package carries JavaScript library '{l.Name}' ({l.LineCount} line(s), sha256 {l.Sha256[..12]}); it runs in the sandboxed worker")
            .Concat(scripts.HostFunctions.Select(f => f.Granted
                ? $"warning: this package's scripts may call host function '{f.Name}' (granted by this host)"
                : $"warning: this package asks for host function '{f.Name}', which this host does not grant: scripts that call it will fail"));
}

/// <summary>
/// The plugins that a package's steps use, and what it declares in <c>requires.plugins</c> (architecture §25.9), for
/// <c>package info</c> and the notices of <c>run</c> and <c>validate</c>. Their code runs in this process, so a line says so.
/// </summary>
internal static class PluginSummary
{
    /// <summary>The <c>--plugins</c> option shared by the commands that build an engine (folder plugin roots).</summary>
    public static readonly OptionSpec Option = new("plugins", true, null, true);

    /// <summary>The loaded plugins the workflow text uses; empty when none or the workflow does not read.</summary>
    public static IReadOnlyList<WorkflowDesigner.Core.Plugins.PluginUse> Of(string? yaml, YamlReader reader, StepCatalog catalog)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            return [];
        }

        try
        {
            return WorkflowDesigner.Core.Plugins.PluginUse.Find(reader.Read(yaml).Document, catalog);
        }
        catch (WorkflowDesigner.Core.Documents.WorkflowYamlException)
        {
            return [];
        }
    }

    /// <summary>One stderr line per plugin used, saying that its code runs here and where it came from.</summary>
    public static IEnumerable<string> Warnings(IReadOnlyList<WorkflowDesigner.Core.Plugins.PluginUse> uses)
        => uses.Select(u => $"warning: this package runs code of plugin '{u.Id}' {u.Version} ({u.Origin}) in this process "
                            + $"(step(s) {string.Join(", ", u.StepIds.Select(i => $"'{i}'"))}; {u.Folder ?? "nuget"}; sha512 {Short(u.Sha512)})"
                            + (u.Scope is null or "explicit" ? string.Empty : $"; found automatically in the {u.Scope} plugins folder, not given with --plugins"));

    /// <summary>The start of a hash, for one-line notices.</summary>
    public static string Short(string? hash) => hash == null ? "(unknown)" : hash.Length > 19 ? hash[..19] : hash;

    /// <summary>The requirements of a manifest against what is installed: <c>present</c>, <c>missing</c>, <c>version too low</c> or <c>different build</c>.</summary>
    public static IReadOnlyList<(WorkflowDesigner.Core.Plugins.PluginRequirement Requirement, string Status, string? Installed)> Requirements(
        PackageManifest manifest, StepCatalog catalog)
        => [.. WorkflowDesigner.Core.Plugins.PluginRequirements.Of(manifest).Select(r =>
        {
            var loaded = catalog.Plugins?.FindLoaded(r.Id);
            var sha = catalog.Plugins?.FindInstalled(r.Id)?.Sha512;
            var status = loaded == null ? "missing"
                : !WorkflowDesigner.Core.Plugins.PluginRequirements.AtLeast(loaded.Version, r.Min) ? "version too low"
                : r.Sha != null && sha != null && !string.Equals(r.Sha, sha, StringComparison.Ordinal) ? "different build"
                : "present";
            return (r, status, loaded?.Version);
        })];

    /// <summary>Warnings for the requirements that are not satisfied.</summary>
    public static IEnumerable<string> RequirementWarnings(PackageManifest manifest, StepCatalog catalog)
        => Requirements(manifest, catalog).Where(r => r.Status != "present").Select(r =>
            $"warning: the package needs plugin '{r.Requirement.Id}'{(r.Requirement.Min != null ? " >= " + r.Requirement.Min : string.Empty)}: {r.Status}"
            + (r.Installed != null ? $" (installed {r.Installed})" : string.Empty) + (r.Status == "missing" ? " (use --plugins <dir>, put it in <workspace>/plugins, or install it with 'plugin install')" : string.Empty));
}

/// <summary>
/// The NuGet packages a package declares (architecture section 16), for <c>package info</c> and the notices of <c>run</c> and <c>validate</c>: what
/// its lock pins (id, version, hash) or, without a lock, that nothing was restored. Packages load into this process, so a line says so.
/// </summary>
internal static class NugetSummary
{
    /// <summary>The first 12 characters of a lock hash (<c>sha512-</c> omitted).</summary>
    public static string Short(string hash) => hash.StartsWith("sha512-", StringComparison.Ordinal) ? hash[7..Math.Min(hash.Length, 19)] : hash[..Math.Min(hash.Length, 12)];

    /// <summary>One stderr line per locked package, or one saying the package was never restored or its lock is out of date.</summary>
    public static IEnumerable<string> Warnings(WorkflowDesigner.Core.Packages.PackageManifest manifest, string? lockText)
    {
        var state = WorkflowDesigner.Core.Nuget.PackageNuget.Describe(manifest, lockText);
        foreach (var problem in state.Problems)
        {
            yield return $"warning: NuGet: {problem}";
        }

        switch (state.Status)
        {
            case WorkflowDesigner.Core.Nuget.NugetStatus.NotRestored:
                yield return $"warning: this package needs NuGet packages that were never restored ({string.Join(", ", state.Requires.Select(r => r.Id))}): run 'package restore'";
                break;
            case WorkflowDesigner.Core.Nuget.NugetStatus.Stale:
                yield return "warning: the NuGet lock of this package is out of date (its requirements changed): run 'package restore'";
                break;
            case WorkflowDesigner.Core.Nuget.NugetStatus.Ready:
                foreach (var package in state.Lock!.Packages)
                {
                    yield return $"warning: this package loads NuGet package '{package.Id}' {package.Version} into this process (sha512 {Short(package.Hash)})";
                }

                break;
        }
    }
}

/// <summary>Finds and imports packages for the commands that work with a workspace (sessions, resume, run by name).</summary>
internal static class PackageResolver
{
    /// <summary>Whether a command-line argument names a zip file rather than a package of the workspace.</summary>
    public static bool IsZipPath(string target)
        => target.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
           || target.Contains('/') || target.Contains('\\')
           || (File.Exists(target) && !target.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && !target.EndsWith(".yml", StringComparison.OrdinalIgnoreCase));

    /// <summary>A package of the workspace by file name (without <c>.zip</c>) or by id.</summary>
    /// <exception cref="UsageException">There is none, or several share the name/id.</exception>
    public static PackageSummary FindInWorkspace(CliHost host, string nameOrId)
    {
        var all = host.Packages.List();
        var matches = all.Where(p => p.Id != null && string.Equals(p.Id, nameOrId, StringComparison.OrdinalIgnoreCase)
                                     || string.Equals(p.Name, nameOrId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1 && matches[0].Id != null && !matches[0].Problems.Any(p => p == "duplicate-id"))
        {
            return matches[0];
        }

        if (matches.Count > 1 || matches.Any(m => m.Problems.Contains("duplicate-id")))
        {
            throw new UsageException($"'{nameOrId}' matches several packages in '{host.Workspace}'.");
        }

        var legacy = Directory.Exists(Path.Combine(host.Workspace, "workflows"))
                     && Directory.EnumerateFiles(Path.Combine(host.Workspace, "workflows"), "*.yaml").Any();
        throw new UsageException(
            $"Package '{nameOrId}' was not found in the workspace '{host.Workspace}' (workflows/{nameOrId}.zip)."
            + (legacy ? $" The workspace has loose .yaml workflows: convert it with '{CliApp.Name} migrate --workspace \"{host.Workspace}\"'." : string.Empty));
    }

    /// <summary>The id of the package in a zip file, validating it (RN-01..05) without touching the workspace.</summary>
    public static string PeekId(CliHost host, string zipPath)
    {
        if (!File.Exists(zipPath))
        {
            throw new UsageException($"Package file '{zipPath}' does not exist.");
        }

        return PackageArchive.Read(zipPath, host.Services.GetRequiredService<YamlReader>()).Manifest.Id;
    }

    /// <summary>
    /// The id of the package a zip file stands for, making sure the workspace has it. A zip that is not in the
    /// workspace is copied byte for byte into <c>workflows/</c> (same id, so the sessions and suspended runs that name
    /// it keep working); one whose id is already there with other bytes replaces that copy. The zip is validated first
    /// (RN-01..05): a rejected zip leaves the workspace untouched.
    /// </summary>
    public static string Import(CliHost host, string zipPath, TextWriter stderr)
    {
        if (!File.Exists(zipPath))
        {
            throw new UsageException($"Package file '{zipPath}' does not exist.");
        }

        var reader = host.Services.GetRequiredService<YamlReader>();
        var contents = PackageArchive.Read(zipPath, reader);
        if (contents.Manifest.Kind != PackageFormat.KindWorkflow)
        {
            throw new UsageException($"'{zipPath}' is a package of kind '{contents.Manifest.Kind}', not a workflow.");
        }

        var id = contents.Manifest.Id;
        var full = Path.GetFullPath(zipPath);
        var store = host.Packages;
        var existing = store.List().FirstOrDefault(p => p.Id == id && !p.Problems.Contains("duplicate-id"));
        if (existing != null)
        {
            var stored = Path.Combine(store.WorkflowsDirectory, existing.File);
            if (string.Equals(Path.GetFullPath(stored), full, StringComparison.OrdinalIgnoreCase)
                || PackageArchive.Sha256Of(stored) == PackageArchive.Sha256Of(full))
            {
                return id;
            }

            File.Copy(full, stored, overwrite: true);
            stderr.WriteLine($"note: the copy of '{existing.Name}' in '{host.Workspace}' was refreshed from '{zipPath}'.");
            return id;
        }

        var name = Path.GetFileNameWithoutExtension(zipPath);
        if (!WorkspaceStore.IsValidName(name) || File.Exists(Path.Combine(store.WorkflowsDirectory, name + ".zip")))
        {
            name = WorkspaceStore.IsValidName(contents.Manifest.Name) && !File.Exists(Path.Combine(store.WorkflowsDirectory, contents.Manifest.Name + ".zip"))
                ? contents.Manifest.Name
                : $"package-{id[..8]}";
        }

        Directory.CreateDirectory(store.WorkflowsDirectory);
        File.Copy(full, Path.Combine(store.WorkflowsDirectory, name + ".zip"), overwrite: false);
        stderr.WriteLine($"note: '{zipPath}' was copied to '{store.WorkflowsDirectory}' as '{name}.zip' (sessions run the package of the workspace).");
        return id;
    }
}

/// <summary>
/// A loose workflow YAML (compatibility with the old <c>--env</c>) dressed as a package folder in a temporary folder:
/// <c>manifest.json</c> (id derived from the file path, so repeated runs share their data folder), the YAML as is,
/// <c>config.json</c> from <c>--config</c> (API keys in clear are encrypted for this user before they touch the disk) and
/// the <c>*.json</c> / <c>*.md</c> of <c>--schemas</c> / <c>--prompts</c>. Disposing deletes the folder.
/// </summary>
internal sealed class LooseYamlPackage : IDisposable
{
    private LooseYamlPackage(string directory) => Directory = directory;

    public string Directory { get; }

    /// <summary>The <c>config.json</c> the folder holds, as the Core will read it.</summary>
    public JsonObject Config { get; private init; } = [];

    public static LooseYamlPackage Create(string yamlPath, string? configPath, string? schemasDir, string? promptsDir)
    {
        var config = configPath != null ? ReadConfig(configPath) : ConfigStore.DefaultConfig();
        var directory = TempFolders.NewPath();
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            ConfigStore.EncryptLiteralKeys(config, SecretProtectors.ForCurrentUser());

            var name = Path.GetFileNameWithoutExtension(yamlPath);
            var manifest = PackageManifest.Create(WorkspaceStore.IsValidName(name) ? name : "workflow");
            manifest.Id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(Path.GetFullPath(yamlPath).ToLowerInvariant())))[..32].ToLowerInvariant();
            File.WriteAllBytes(Path.Combine(directory, PackageFormat.ManifestEntry), manifest.ToBytes());
            File.Copy(yamlPath, Path.Combine(directory, PackageFormat.WorkflowEntry));
            File.WriteAllText(Path.Combine(directory, PackageFormat.ConfigEntry), config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            CopyFolder(schemasDir, Path.Combine(directory, PackageFormat.SchemasFolder), "*.json", "--schemas");
            CopyFolder(promptsDir, Path.Combine(directory, PackageFormat.PromptsFolder), "*.md", "--prompts");
            return new LooseYamlPackage(directory) { Config = config };
        }
        catch
        {
            TempFolders.TryDelete(directory);
            throw;
        }
    }

    /// <summary>The <c>--config</c> file as a JSON object. Errors never quote its text (it may hold API keys).</summary>
    private static JsonObject ReadConfig(string path)
    {
        if (!File.Exists(path))
        {
            throw new UsageException($"Config file '{path}' does not exist.");
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                   ?? throw new UsageException($"Config file '{path}' must contain a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new UsageException(
                $"Config file '{path}' is not valid JSON (line {(ex.LineNumber ?? 0) + 1}, position {(ex.BytePositionInLine ?? 0) + 1}).");
        }
    }

    private static void CopyFolder(string? source, string target, string pattern, string option)
    {
        if (source == null)
        {
            return;
        }

        if (!System.IO.Directory.Exists(source))
        {
            throw new UsageException($"Folder '{source}' ({option}) does not exist.");
        }

        System.IO.Directory.CreateDirectory(target);
        foreach (var file in System.IO.Directory.EnumerateFiles(source, pattern))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }
    }

    public void Dispose() => TempFolders.TryDelete(Directory);
}

/// <summary>
/// Edits a package zip anywhere on disk through the Core's own edit session, in a throwaway host: the zip is validated
/// (RN-01..05) and copied into a temporary workspace, opened as a working copy, changed by the caller, saved there (which reseals
/// its keys when a master password is given and never writes a secret in clear) and written back over the original atomically
/// (RN-06/07). The original is rewritten only when something changed, keeps its name inside the manifest, and gets a new
/// <c>updatedAt</c>. Everything temporary is deleted, whatever happens.
/// </summary>
internal static class PackageEditing
{
    /// <param name="zipPath">The package to edit.</param>
    /// <param name="workspace">The host of <c>--workspace</c>: only its library is used.</param>
    /// <param name="key">The master password, when given.</param>
    /// <param name="stderr">Where the warnings of the save go.</param>
    /// <param name="edit">The change, given a library over the workspace's folder that works on the edit session, the throwaway host and the session.</param>
    public static async Task<T> EditAsync<T>(
        string zipPath, CliHost workspace, MasterKey? key, TextWriter stderr, Func<LibraryStore, CliHost, PackageSession, Task<T>> edit)
    {
        if (!File.Exists(zipPath))
        {
            throw new UsageException($"Package file '{zipPath}' does not exist.");
        }

        await using var temp = CliHost.OpenTemporary(key);
        var reader = temp.Services.GetRequiredService<YamlReader>();
        var original = PackageArchive.Read(zipPath, reader);
        if (original.Manifest.Kind != PackageFormat.KindWorkflow)
        {
            throw new UsageException($"'{zipPath}' is a package of kind '{original.Manifest.Kind}', not a workflow.");
        }

        var full = Path.GetFullPath(zipPath);
        var stem = Path.GetFileNameWithoutExtension(full);
        var store = temp.Packages;
        Directory.CreateDirectory(store.WorkflowsDirectory);
        File.Copy(full, Path.Combine(store.WorkflowsDirectory, (WorkspaceStore.IsValidName(stem) ? stem : "package") + ".zip"));

        var id = original.Manifest.Id;
        var session = store.Open(id, RecoveryChoice.Discard).Session ?? throw new InvalidOperationException("The package could not be opened.");

        // The library of --workspace, but bound to the throwaway store that holds the open package: LibraryStore finds an open
        // package in the PackageStore it was built with.
        var library = new LibraryStore(
            new WorkflowDesignerOptions { Workspace = workspace.Workspace, DataDirectory = temp.DataDirectory, MasterKey = workspace.Options.MasterKey },
            reader, temp.Services.GetRequiredService<StepCatalog>(), store, temp.Services.GetRequiredService<ISecretProtector>(),
            temp.Services.GetRequiredService<MasterKeyProvider>());
        var outcome = await edit(library, temp, session);

        var saved = store.Save(session);
        foreach (var warning in saved.Warnings ?? [])
        {
            await stderr.WriteLineAsync($"warning: {warning}");
        }

        if (saved.Changed)
        {
            var contents = store.ReadSaved(id);
            var manifest = contents.Manifest.Clone();
            manifest.Name = original.Manifest.Name;
            contents.SetManifest(manifest);
            PackageArchive.WriteFile(full, contents, reader);
        }

        store.Close(session, discard: true);
        return outcome;
    }
}
