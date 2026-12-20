using AITaskAgent.NugetLoader;
using WorkflowDesigner.Core.Engine;
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Cli.Commands;

/// <summary>
/// <c>package info|unpack|pack|export-yaml|new-id|strip-secrets|rekey|restore</c>: works on package files and folders without a
/// workspace and without running anything. <c>strip-secrets</c> (specification §5.6) and <c>rekey</c> (§5.5) are the two
/// that touch the secrets of <c>config.json</c>; neither prints one.
/// </summary>
internal static class PackageCommand
{
    private const string Usage = """
        package info <package.zip | folder> [--json] [--plugins <dir>]... [--nuget-cache <dir>] [--data <dir>]
               package unpack <package.zip> -o <folder>
               package pack <folder> -o <package.zip>
               package export-yaml <package.zip | folder> [-o <file.yaml>]
               package new-id <package.zip> [-o <package.zip>]
               package strip-secrets <package.zip | folder> -o <package.zip> [--empty]
               package restore <package.zip | folder> [-o <package.zip>] [--nuget-source <folder|url>]... [--nuget-cache <dir>] [--force]
               package rekey <package.zip> (--from-v1 | --old-key-file <file> --new-key-file <file>) [-o <package.zip>] [--key-file <file> | --key <text>]
        """;

    private static readonly OptionSpec[] Options =
    [
        new("out", true, 'o'), new("json", false), new("empty", false), new("nuget-source", true, null, true), new("nuget-cache", true), new("data", true), new("force", false), PluginSummary.Option,
        new("from-v1", false), new("old-key-file", true), new("new-key-file", true), .. MasterKey.Options
    ];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested || parsed.Positionals.Count == 0)
        {
            await stdout.WriteLineAsync(Help.ForCommand(Usage));
            return parsed.HelpRequested ? ExitCodes.Success : ExitCodes.Usage;
        }

        var action = parsed.Positionals[0];
        var rest = parsed.Positionals.Skip(1).ToList();
        string[] allowed = action switch
        {
            "info" => ["json", "plugins", "nuget-cache", "data"],
            "unpack" or "pack" or "new-id" or "export-yaml" => ["out"],
            "strip-secrets" => ["out", "empty"],
            "rekey" => ["out", "from-v1", "old-key-file", "new-key-file", "key", "key-file"],
            "restore" => ["out", "nuget-source", "nuget-cache", "force"],
            _ => throw new UsageException($"Unknown package action '{action}' (info, unpack, pack, export-yaml, new-id, strip-secrets, rekey, restore).")
        };
        foreach (var option in Options.Select(o => o.Name).Where(o => parsed.Has(o) && !allowed.Contains(o)))
        {
            throw new UsageException($"Option '--{option}' does not apply to 'package {action}'.");
        }

        if (rest.Count != 1)
        {
            throw new UsageException($"package {action} needs exactly one {(action == "pack" ? "folder" : "package")}.");
        }

        var catalogOptions = CliHost.StandaloneOptions(parsed.GetAll("plugins"), parsed.Get("nuget-cache"), data: parsed.Get("data"));
        if (action == "info")
        {
            // info reads the steps a package uses: the installed plugins are part of the catalog (--data, else the default data folder).
            await PluginSupport.AttachAndLoadAsync(catalogOptions, parsed.Get("data"), stderr);
        }

        var catalog = StepCatalog.Create(catalogOptions);
        var reader = new YamlReader(catalog);
        var source = rest[0];
        switch (action)
        {
            case "strip-secrets":
                return await StripSecretsAsync(source, parsed.Get("out"), parsed.Has("empty"), reader, stdout, stderr);
            case "rekey":
                return await RekeyAsync(parsed, source, reader, stdout, stderr);
            case "info":
                return await InfoAsync(source, parsed.Has("json"), reader, catalog, stdout);
            case "restore":
                return await RestoreAsync(parsed, source, reader, stdout, stderr);
            case "unpack":
                return await UnpackAsync(source, Require(parsed, "package unpack"), reader, stdout);
            case "pack":
                return await PackAsync(source, Require(parsed, "package pack"), reader, stdout);
            case "export-yaml":
                return await ExportYamlAsync(source, parsed.Get("out"), reader, stdout);
            default:
                return await NewIdAsync(source, parsed.Get("out"), reader, stdout);
        }
    }

    private static string Require(CliArguments parsed, string command)
        => parsed.Get("out") ?? throw new UsageException($"{command} needs -o/--out.");

    /// <summary>A package from a zip (validated: RN-01..05) or from a folder dumped by <c>unpack</c>.</summary>
    private static PackageContents Load(string path, YamlReader reader)
    {
        if (Directory.Exists(path))
        {
            return PackageArchive.FromDirectory(path);
        }

        return File.Exists(path)
            ? PackageArchive.Read(path, reader)
            : throw new UsageException($"'{path}' does not exist.");
    }

    // ── info ────────────────────────────────────────────────────────────────

    private static async Task<int> InfoAsync(string source, bool json, YamlReader reader, StepCatalog catalog, TextWriter stdout)
    {
        var contents = Load(source, reader);
        var manifest = contents.Manifest;
        var config = ConfigSummary.Of(ConfigJson.Of(contents));

        int stepCount = 0;
        List<string> stepTypes = [];
        var yaml = contents.TryGetText(PackageFormat.WorkflowEntry);
        if (yaml != null)
        {
            try
            {
                var all = reader.Read(yaml).Document.Steps.SelectMany(s => s.SelfAndDescendants()).ToList();
                stepCount = all.Count;
                stepTypes = [.. all.Select(s => s.Type ?? "GroupStep").Distinct().Order(StringComparer.Ordinal)];
            }
            catch (WorkflowYamlException)
            {
                // A folder may hold a workflow that does not read; info still describes the rest.
            }
        }

        var exec = ExecSummary.Of(yaml, reader, catalog);
        var csharp = CSharpSummary.Of(yaml, contents.TryGetText(PackageFormat.SharedCSharpEntry), reader, catalog);
        var lockText = contents.TryGetText(PackageFormat.NugetLockEntry);
        var scripts = ScriptSummary.Of(new WorkflowDesignerOptions(), contents);
        var nuget = PackageNuget.Describe(manifest, lockText);
        var pluginUses = PluginSummary.Of(yaml, reader, catalog);
        var pluginRequirements = PluginSummary.Requirements(manifest, catalog);
        var warnings = config.StdioWarnings().Concat(ExecSummary.Warnings(exec)).Concat(CSharpSummary.Warnings(csharp)).Concat(ScriptSummary.Warnings(scripts)).Concat(NugetSummary.Warnings(manifest, lockText))
            .Concat(PluginSummary.Warnings(pluginUses)).Concat(PluginSummary.RequirementWarnings(manifest, catalog)).ToList();
        if (json)
        {
            var node = new JsonObject
            {
                ["id"] = manifest.Id,
                ["name"] = manifest.Name,
                ["kind"] = manifest.Kind,
                ["format"] = manifest.Format,
                ["formatVersion"] = manifest.FormatVersion,
                ["description"] = manifest.Description,
                ["createdAt"] = manifest.CreatedAt,
                ["updatedAt"] = manifest.UpdatedAt,
                ["generator"] = manifest.Generator,
                ["entries"] = new JsonArray(contents.Entries.Select(e => (JsonNode)new JsonObject { ["name"] = e.Key, ["bytes"] = e.Value.Length }).ToArray()),
                ["workflow"] = new JsonObject { ["steps"] = stepCount, ["types"] = new JsonArray(stepTypes.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()) },
                ["schemas"] = new JsonArray(contents.SchemaNames.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
                ["prompts"] = new JsonArray(contents.PromptNames.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
                ["providers"] = new JsonArray(config.Providers.Select(p => (JsonNode)new JsonObject
                {
                    ["name"] = p.Name, ["serviceType"] = p.ServiceType, ["apiKey"] = p.KeyKind
                }).ToArray()),
                ["profiles"] = new JsonArray(config.Profiles.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
                ["storage"] = new JsonObject
                {
                    ["context"] = new JsonObject { ["type"] = config.ContextStorage, ["directory"] = config.ContextDirectory },
                    ["conversation"] = new JsonObject { ["type"] = config.ConversationStorage, ["directory"] = config.ConversationDirectory }
                },
                ["fileTools"] = new JsonObject
                {
                    ["enabled"] = config.FileToolsEnabled,
                    ["rootDirectory"] = config.FileToolsRoot,
                    ["additionalAllowedDirectories"] = new JsonArray(config.FileToolsFolders.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray())
                },
                ["mcp"] = new JsonArray(config.Mcp.Select(m => (JsonNode)new JsonObject
                {
                    ["name"] = m.Name,
                    ["transport"] = m.Transport,
                    ["command"] = m.Command,
                    ["arguments"] = new JsonArray(m.Arguments.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
                    ["url"] = m.Url,
                    ["environmentVariables"] = new JsonArray(m.EnvironmentVariableNames.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
                    ["headers"] = new JsonArray(m.HeaderNames.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray())
                }).ToArray()),
                ["exec"] = new JsonArray(exec.Select(c => (JsonNode)new JsonObject
                {
                    ["stepId"] = c.StepId,
                    ["executable"] = c.Executable,
                    ["args"] = new JsonArray(c.Args.Select(a => (JsonNode)new JsonObject { ["text"] = a.Text, ["dynamic"] = a.Dynamic }).ToArray()),
                    ["dynamicArgs"] = c.DynamicArgumentCount > 0,
                    ["workingDirectory"] = c.WorkingDirectory,
                    ["workingDirectoryDynamic"] = c.WorkingDirectoryDynamic,
                    ["envNames"] = new JsonArray(c.EnvNames.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
                    ["inheritsAllEnvironment"] = c.InheritsAllEnvironment
                }).ToArray()),
                ["csharp"] = new JsonObject
                {
                    ["steps"] = new JsonArray(csharp.Steps.Select(s => (JsonNode)new JsonObject { ["stepId"] = s.StepId, ["lineCount"] = s.LineCount, ["sha256"] = s.Sha256 }).ToArray()),
                    ["shared"] = csharp.Shared == null ? null : new JsonObject { ["lineCount"] = csharp.Shared.LineCount, ["sha256"] = csharp.Shared.Sha256 }
                },
                ["scripts"] = new JsonObject
                {
                    ["libraries"] = new JsonArray(scripts.Libraries.Select(l => (JsonNode)new JsonObject { ["name"] = l.Name, ["lineCount"] = l.LineCount, ["sha256"] = l.Sha256 }).ToArray()),
                    ["hostFunctions"] = new JsonArray(scripts.HostFunctions.Select(f => (JsonNode)new JsonObject { ["name"] = f.Name, ["granted"] = f.Granted }).ToArray())
                },
                ["nuget"] = new JsonObject
                {
                    ["status"] = nuget.Status switch { NugetStatus.None => "none", NugetStatus.NotRestored => "notRestored", NugetStatus.Stale => "stale", _ => "ready" },
                    ["requires"] = new JsonArray(nuget.Requires.Select(r => (JsonNode)new JsonObject { ["id"] = r.Id, ["version"] = r.Version }).ToArray()),
                    ["packages"] = new JsonArray((nuget.Lock?.Packages ?? []).Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["version"] = p.Version, ["hash"] = p.Hash, ["direct"] = p.Direct }).ToArray())
                },
                ["plugins"] = new JsonObject
                {
                    ["used"] = new JsonArray(pluginUses.Select(u => (JsonNode)new JsonObject
                    {
                        ["id"] = u.Id, ["version"] = u.Version, ["folder"] = u.Folder, ["sha512"] = u.Sha512, ["origin"] = u.Origin,
                        ["steps"] = new JsonArray(u.StepIds.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray())
                    }).ToArray()),
                    ["requires"] = new JsonArray(pluginRequirements.Select(r => (JsonNode)new JsonObject
                    {
                        ["id"] = r.Requirement.Id, ["min"] = r.Requirement.Min, ["sha"] = r.Requirement.Sha, ["status"] = r.Status, ["installed"] = r.Installed
                    }).ToArray())
                },
                ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray())
            };
            await stdout.WriteLineAsync(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = WorkflowJson.Options.Encoder }));
            return ExitCodes.Success;
        }

        var text = new StringBuilder();
        text.AppendLine($"{manifest.Name}  ({manifest.Kind}, {manifest.Format} v{manifest.FormatVersion})");
        text.AppendLine($"  id:          {manifest.Id}");
        if (!string.IsNullOrWhiteSpace(manifest.Description))
        {
            text.AppendLine($"  description: {manifest.Description}");
        }

        text.AppendLine($"  created:     {manifest.CreatedAt:u}    updated: {manifest.UpdatedAt:u}");
        text.AppendLine($"  entries:     {string.Join(", ", contents.Entries.Select(e => $"{e.Key} ({e.Value.Length} B)"))}");
        text.AppendLine($"  workflow:    {stepCount} step(s){(stepTypes.Count > 0 ? ": " + string.Join(", ", stepTypes) : string.Empty)}");
        text.AppendLine($"  schemas:     {(contents.SchemaNames.Count == 0 ? "(none)" : string.Join(", ", contents.SchemaNames))}");
        text.AppendLine($"  prompts:     {(contents.PromptNames.Count == 0 ? "(none)" : string.Join(", ", contents.PromptNames))}");
        text.AppendLine($"  providers:   {(config.Providers.Count == 0 ? "(none)" : string.Join(", ", config.Providers.Select(p => $"{p.Name} [{p.ServiceType}, key: {p.KeyKind}]")))}");
        text.AppendLine($"  profiles:    {(config.Profiles.Count == 0 ? "(none)" : string.Join(", ", config.Profiles))}");
        text.AppendLine($"  storage:     context {config.ContextStorage}{Dir(config.ContextDirectory)}, conversation {config.ConversationStorage}{Dir(config.ConversationDirectory)}");
        text.AppendLine($"  fileTools:   {(config.FileToolsEnabled ? "enabled" : "disabled")}"
                        + (config.FileToolsEnabled
                            ? $", root {(string.IsNullOrEmpty(config.FileToolsRoot) ? "(working directory of the process)" : config.FileToolsRoot)}"
                              + (config.FileToolsFolders.Count > 0 ? $", plus {string.Join("; ", config.FileToolsFolders)}" : string.Empty)
                            : string.Empty));
        if (config.Mcp.Count == 0)
        {
            text.AppendLine("  mcp:         (none)");
        }
        else
        {
            foreach (var server in config.Mcp)
            {
                var where = server.IsStdio
                    ? $"starts a local process: {server.Command}{(server.Arguments.Count > 0 ? " " + string.Join(' ', server.Arguments) : string.Empty)}"
                    : server.Url ?? "(no URL)";
                var secrets = server.EnvironmentVariableNames.Count + server.HeaderNames.Count > 0
                    ? $" [secrets: {string.Join(", ", server.EnvironmentVariableNames.Concat(server.HeaderNames))}]"
                    : string.Empty;
                text.AppendLine($"  mcp:         {server.Name} ({server.Transport}) {where}{secrets}");
            }
        }

        if (exec.Count == 0)
        {
            text.AppendLine("  exec:        (none)");
        }
        else
        {
            foreach (var command in exec)
            {
                var args = command.Args.Count == 0
                    ? "no arguments"
                    : $"{command.Args.Count} argument(s), dynamic: {(command.DynamicArgumentCount > 0 ? "yes (" + command.DynamicArgumentCount + ")" : "no")}";
                var directory = command.WorkingDirectory == null ? string.Empty : $", workingDirectory {(command.WorkingDirectoryDynamic ? "dynamic" : command.WorkingDirectory)}";
                var env = command.EnvNames.Count > 0 ? $", env: {string.Join(", ", command.EnvNames)}" : string.Empty;
                var inherit = command.InheritsAllEnvironment ? ", inherits the whole environment" : string.Empty;
                text.AppendLine($"  exec:        step '{command.StepId}' runs {command.Executable} ({args}{directory}{env}{inherit})");
            }
        }

        if (csharp.IsEmpty)
        {
            text.AppendLine("  csharp:      (none)");
        }
        else
        {
            foreach (var step in csharp.Steps)
            {
                text.AppendLine($"  csharp:      step '{step.StepId}' runs {step.LineCount} line(s) of C# in process (sha256 {step.Sha256[..12]})");
            }

            if (csharp.Shared != null)
            {
                text.AppendLine($"  csharp:      shared declarations csharp/shared.cs, {csharp.Shared.LineCount} line(s) (sha256 {csharp.Shared.Sha256[..12]})");
            }
        }

        if (scripts.IsEmpty)
        {
            text.AppendLine("  scripts:     (none)");
        }
        else
        {
            foreach (var library in scripts.Libraries)
            {
                text.AppendLine($"  scripts:     library '{library.Name}', {library.LineCount} line(s), sandboxed (sha256 {library.Sha256[..12]})");
            }

            foreach (var request in scripts.HostFunctions)
            {
                text.AppendLine($"  scripts:     asks for host function '{request.Name}' ({(request.Granted ? "this host grants it to a trusted run" : "this host does not grant it")})");
            }
        }

        if (nuget.Status == NugetStatus.None)
        {
            text.AppendLine("  nuget:       (none)");
        }
        else if (nuget.Lock == null || nuget.Status == NugetStatus.Stale)
        {
            text.AppendLine($"  nuget:       {string.Join(", ", nuget.Requires.Select(r => $"{r.Id} {r.Version}"))} ({(nuget.Status == NugetStatus.Stale ? "lock out of date" : "not restored")})");
        }
        else
        {
            foreach (var package in nuget.Lock.Packages)
            {
                text.AppendLine($"  nuget:       {package.Id} {package.Version} (sha512 {NugetSummary.Short(package.Hash)}{(package.Direct ? string.Empty : ", dependency")})");
            }
        }

        if (pluginUses.Count == 0 && pluginRequirements.Count == 0)
        {
            text.AppendLine("  plugins:     (none)");
        }

        foreach (var use in pluginUses)
        {
            text.AppendLine($"  plugins:     step(s) {string.Join(", ", use.StepIds.Select(i => $"'{i}'"))} run code of plugin '{use.Id}' {use.Version} (sha512 {PluginSummary.Short(use.Sha512)}, {use.Folder ?? use.Origin})");
        }

        foreach (var (requirement, status, installed) in pluginRequirements)
        {
            text.AppendLine($"  requires:    plugin '{requirement.Id}'{(requirement.Min != null ? " >= " + requirement.Min : string.Empty)}: {status}{(installed != null ? $" (installed {installed})" : string.Empty)}");
        }

        foreach (var warning in warnings)
        {
            text.AppendLine("  " + warning);
        }

        await stdout.WriteAsync(text.ToString());
        return ExitCodes.Success;
    }

    private static string Dir(string? directory) => string.IsNullOrEmpty(directory) ? string.Empty : $" ({directory})";

    // ── restore ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves the NuGet packages a package declares with the one resolver of the Core and writes the lock into it (architecture section 16): the zip
    /// itself (or <c>-o</c>), or the folder. A package whose lock already matches is only materialized: a missing package is fetched by its pinned hash;
    /// <c>--force</c> resolves the versions again. This is the only command that reaches the NuGet sources.
    /// </summary>
    private static async Task<int> RestoreAsync(CliArguments parsed, string source, YamlReader reader, TextWriter stdout, TextWriter stderr)
    {
        var isFolder = Directory.Exists(source);
        var contents = Load(source, reader);
        if (contents.Manifest.Kind != PackageFormat.KindWorkflow)
        {
            throw new UsageException($"package restore needs a workflow package, not a '{contents.Manifest.Kind}'.");
        }

        var requires = PackageNuget.RequirementsOf(contents.Manifest);
        if (requires.Count == 0)
        {
            await stdout.WriteLineAsync($"{source}: declares no NuGet packages");
            return ExitCodes.Success;
        }

        await using var host = CliHost.OpenTemporary(key: null, parsed.GetAll("nuget-source"), parsed.Get("nuget-cache"));
        var nuget = host.Services.GetRequiredService<PackageNuget>();
        PackageRestoreOutcome outcome;
        try
        {
            outcome = await nuget.RestoreAsync(requires, contents.TryGetText(PackageFormat.NugetLockEntry), parsed.Has("force"));
        }
        catch (NugetException ex)
        {
            await stderr.WriteLineAsync($"error: {ex.Message}");
            return ExitCodes.ValidationFailed;
        }

        foreach (var note in outcome.Notes.Where(n => n.Level == NugetNoteLevel.Warning))
        {
            await stderr.WriteLineAsync($"warning: {note.Message}");
        }

        contents.Set(PackageFormat.NugetLockEntry, outcome.Lock!.ToBytes());
        if (isFolder)
        {
            if (parsed.Has("out"))
            {
                throw new UsageException("-o does not apply to a folder: the lock is written into it.");
            }

            await File.WriteAllBytesAsync(Path.Combine(Path.GetFullPath(source), PackageFormat.NugetLockEntry), outcome.Lock.ToBytes());
        }
        else
        {
            var target = Path.GetFullPath(parsed.Get("out") ?? source);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            PackageArchive.WriteFile(target, contents, reader);
        }

        await stdout.WriteLineAsync($"{(outcome.Resolved ? "resolved" : "kept the lock of")} {outcome.Lock.Packages.Count} NuGet package(s) for {source}");
        foreach (var package in outcome.Lock.Packages)
        {
            await stdout.WriteLineAsync($"  {package.Id} {package.Version} (sha512 {NugetSummary.Short(package.Hash)}{(package.Direct ? string.Empty : ", dependency")})");
        }

        return ExitCodes.Success;
    }

    // ── unpack / pack ───────────────────────────────────────────────────────

    private static async Task<int> UnpackAsync(string zip, string folder, YamlReader reader, TextWriter stdout)
    {
        if (!File.Exists(zip))
        {
            throw new UsageException($"File '{zip}' does not exist.");
        }

        var contents = PackageArchive.Read(zip, reader);
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
        {
            throw new UsageException($"Folder '{folder}' already exists and is not empty.");
        }

        PackageArchive.ExtractTo(contents, folder);
        await stdout.WriteLineAsync($"unpacked {contents.Entries.Count} entries to {folder}");
        return ExitCodes.Success;
    }

    private static async Task<int> PackAsync(string folder, string zip, YamlReader reader, TextWriter stdout)
    {
        if (!Directory.Exists(folder))
        {
            throw new UsageException($"Folder '{folder}' does not exist.");
        }

        var contents = PackageArchive.FromDirectory(folder);
        var target = Path.GetFullPath(zip);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // Deterministic (RN-06) and atomic (RN-07): the same folder always gives the same bytes, and a failure leaves the old zip.
        PackageArchive.WriteFile(target, contents, reader);
        await stdout.WriteLineAsync($"packed {contents.Entries.Count} entries into {zip} (sha256 {PackageArchive.Sha256Of(target)})");
        return ExitCodes.Success;
    }

    // ── strip-secrets / rekey ───────────────────────────────────────────────

    /// <summary>
    /// A copy of a package (zip or unpacked folder) without its secrets (§5.6): every key, MCP header and MCP environment value
    /// becomes <c>${WD_&lt;SERVER&gt;_&lt;KEY&gt;}</c> (or empty with <c>--empty</c>) and <c>Secrets</c> goes away. The variables the
    /// recipient must define are the whole of stdout, one per line; the summary goes to stderr. The original is never touched:
    /// <c>-o</c> is required and cannot be the source itself.
    /// </summary>
    private static async Task<int> StripSecretsAsync(string source, string? output, bool empty, YamlReader reader, TextWriter stdout, TextWriter stderr)
    {
        var target = output ?? throw new UsageException("package strip-secrets needs -o <package.zip>: the original keeps its keys.");
        var full = Path.GetFullPath(target);
        if (string.Equals(Path.GetFullPath(source), full, StringComparison.OrdinalIgnoreCase))
        {
            throw new UsageException("package strip-secrets will not overwrite its source: give another -o file.");
        }

        var contents = Load(source, reader);
        var result = PackageSecrets.Strip(contents, empty ? StripStyle.Empty : StripStyle.Variables);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        PackageArchive.WriteFile(full, contents, reader);

        foreach (var variable in result.RequiredVariables)
        {
            await stdout.WriteLineAsync(variable);
        }

        await stderr.WriteLineAsync($"stripped {result.Replaced} secret(s) into {target}"
                                    + (result.RequiredVariables.Count > 0 ? "; the recipient must define the variables listed on stdout." : "."));
        foreach (var blanked in result.Blanked)
        {
            await stderr.WriteLineAsync($"emptied: {blanked}");
        }

        return ExitCodes.Success;
    }

    /// <summary>
    /// Re-encrypts the secrets of a package with a master password (§5.5). <c>--from-v1</c>: the <c>enc:v1</c> keys (this user's
    /// DPAPI) and clear keys become <c>enc:v2</c> under the password of <c>--key-file</c>/<c>--key</c>/<c>WORKFLOW_DESIGNER_KEY</c>.
    /// <c>--old-key-file</c> and <c>--new-key-file</c>: change the password (and bring any <c>enc:v1</c> along). A value that cannot
    /// be read is left as it was, listed on stderr, and the command ends with 1.
    /// </summary>
    private static async Task<int> RekeyAsync(CliArguments parsed, string zip, YamlReader reader, TextWriter stdout, TextWriter stderr)
    {
        var fromV1 = parsed.Has("from-v1");
        var oldFile = parsed.Get("old-key-file");
        var newFile = parsed.Get("new-key-file");
        RekeyRequest request;
        if (fromV1)
        {
            if (oldFile != null || newFile != null)
            {
                throw new UsageException("package rekey: --from-v1 does not go with --old-key-file / --new-key-file.");
            }

            var key = MasterKey.Resolve(parsed, stderr)
                      ?? throw new UsageException("package rekey --from-v1 needs the master password to encrypt with (WORKFLOW_DESIGNER_KEY, --key-file or --key).");
            request = new RekeyRequest { NewPassword = key.Reveal() };
        }
        else
        {
            if (oldFile == null || newFile == null)
            {
                throw new UsageException("package rekey needs --from-v1, or --old-key-file and --new-key-file to change the password.");
            }

            if (parsed.Has("key") || parsed.Has("key-file"))
            {
                throw new UsageException("package rekey: --key and --key-file go with --from-v1 only; to change the password use --old-key-file and --new-key-file.");
            }

            request = new RekeyRequest { OldPassword = MasterKey.ReadFile(oldFile, "--old-key-file"), NewPassword = MasterKey.ReadFile(newFile, "--new-key-file") };
        }

        if (!File.Exists(zip))
        {
            throw new UsageException($"File '{zip}' does not exist.");
        }

        var legacy = SecretProtectors.ForCurrentUser();
        var output = parsed.Get("out");
        RekeyReport report;
        if (output == null)
        {
            report = PackageSecrets.RekeyFile(zip, request, legacy, reader);
        }
        else
        {
            var contents = PackageArchive.Read(zip, reader);
            report = PackageSecrets.Rekey(contents, request, legacy);
            if (report.Changed)
            {
                var manifest = contents.Manifest.Clone();
                manifest.UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                contents.SetManifest(manifest);
            }

            var full = Path.GetFullPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            PackageArchive.WriteFile(full, contents, reader);
        }

        await stdout.WriteLineAsync(report.Changed
            ? $"rekeyed {report.Rekeyed} secret(s) of {output ?? zip}"
            : "nothing to rekey: the package has no secrets to encrypt.");
        if (report.Failed.Count == 0)
        {
            return ExitCodes.Success;
        }

        await stderr.WriteLineAsync($"error: {report.Failed.Count} secret(s) could not be decrypted and were left as they were (enter them again in the designer): {string.Join("; ", report.Failed)}");
        return ExitCodes.ValidationFailed;
    }

    // ── export-yaml / new-id ────────────────────────────────────────────────

    private static async Task<int> ExportYamlAsync(string source, string? output, YamlReader reader, TextWriter stdout)
    {
        var yaml = Load(source, reader).TryGetText(PackageFormat.WorkflowEntry)
                   ?? throw new UsageException($"'{source}' has no {PackageFormat.WorkflowEntry}.");
        if (output == null)
        {
            await stdout.WriteAsync(yaml.EndsWith('\n') ? yaml : yaml + Environment.NewLine);
            return ExitCodes.Success;
        }

        await File.WriteAllTextAsync(output, yaml, new UTF8Encoding(false));
        await stdout.WriteLineAsync($"wrote {output}");
        return ExitCodes.Success;
    }

    private static async Task<int> NewIdAsync(string zip, string? output, YamlReader reader, TextWriter stdout)
    {
        if (!File.Exists(zip))
        {
            throw new UsageException($"File '{zip}' does not exist.");
        }

        var contents = PackageArchive.Read(zip, reader);
        var manifest = contents.Manifest.Clone();
        manifest.Id = PackageFormat.NewId();
        contents.SetManifest(manifest);
        var target = Path.GetFullPath(output ?? zip);
        PackageArchive.WriteFile(target, contents, reader);
        await stdout.WriteLineAsync($"{manifest.Id}");
        return ExitCodes.Success;
    }
}
