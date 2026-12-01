using AITaskAgent.YAML.Schemas;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Packages;

/// <summary>A workflow of the old flat workspace that became (or would become) a package.</summary>
public sealed record MigratedPackage
{
    /// <summary>The workflow's name (the package's file name without <c>.zip</c>).</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>The package id (the existing one when the zip was already there).</summary>
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    /// <summary>The zip, relative to the workspace.</summary>
    [JsonPropertyName("file")]
    public required string File { get; init; }

    /// <summary>False when a zip with that name already existed and was left alone.</summary>
    [JsonPropertyName("created")]
    public bool Created { get; init; }

    /// <summary>Schemas copied into the package.</summary>
    [JsonPropertyName("schemas")]
    public IReadOnlyList<string> Schemas { get; init; } = [];

    /// <summary>Prompts copied into the package.</summary>
    [JsonPropertyName("prompts")]
    public IReadOnlyList<string> Prompts { get; init; } = [];

    /// <summary>Schemas the workflow names that the workspace does not have (reported, not blocking).</summary>
    [JsonPropertyName("missingSchemas")]
    public IReadOnlyList<string> MissingSchemas { get; init; } = [];
}

/// <summary>What <see cref="WorkspaceMigration.Run"/> did (or, with <c>dryRun</c>, would do).</summary>
public sealed record MigrationReport
{
    /// <summary>True when nothing was written.</summary>
    [JsonPropertyName("dryRun")]
    public bool DryRun { get; init; }

    /// <summary>False when the workspace had nothing to migrate (no <c>environment.json</c> and no <c>workflows/*.yaml</c>).</summary>
    [JsonPropertyName("needed")]
    public bool Needed { get; init; }

    /// <summary>The folder the originals were (or would be) moved to, relative to the workspace (<c>legacy/&lt;date&gt;</c>).</summary>
    [JsonPropertyName("legacyDirectory")]
    public string? LegacyDirectory { get; init; }

    /// <summary>One entry per workflow.</summary>
    [JsonPropertyName("packages")]
    public IReadOnlyList<MigratedPackage> Packages { get; init; } = [];

    /// <summary>The configuration copied to the library (<c>library/configs/default.zip</c>), when there was an <c>environment.json</c>.</summary>
    [JsonPropertyName("configLibrary")]
    public string? ConfigLibrary { get; init; }

    /// <summary>Sessions that got a package id and moved to the data folder.</summary>
    [JsonPropertyName("sessions")]
    public int Sessions { get; init; }

    /// <summary>Suspended-run records that got a package id and moved to the data folder.</summary>
    [JsonPropertyName("suspendedRuns")]
    public int SuspendedRuns { get; init; }

    /// <summary>True when the copied configurations hold <c>enc:v1:</c> keys (valid for this user on this machine; <c>package rekey --from-v1</c> makes them portable once P2 exists).</summary>
    [JsonPropertyName("encryptedKeysPending")]
    public bool EncryptedKeysPending { get; init; }

    /// <summary>Things worth knowing (a zip left alone, a relative storage folder that moved, schemas missing).</summary>
    [JsonPropertyName("warnings")]
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Workflows that could not be migrated and why; when there are any, sessions, suspended runs and the originals stay where they are (run again after fixing).</summary>
    [JsonPropertyName("errors")]
    public IReadOnlyList<string> Errors { get; init; } = [];
}

/// <summary>
/// Converts a workspace of the old flat format (<c>environment.json</c>, <c>workflows/&lt;n&gt;.yaml</c> + <c>.layout.json</c>,
/// <c>schemas/</c>, <c>prompts/</c>, <c>sessions/</c>, <c>runs/suspended/</c>) to packages (specification §11). Idempotent:
/// the originals are moved to <c>legacy/&lt;date&gt;/</c>, so a second run finds nothing to do.
/// </summary>
/// <remarks>
/// Everything is validated before anything is written (<c>dryRun</c> stops there). Per workflow: a zip with a new id,
/// its YAML, its layout, a copy of <c>environment.json</c> as <c>config.json</c>, and the schemas and prompts it
/// references. <c>environment.json</c> also becomes <c>library/configs/default.zip</c>. Sessions and suspended-run records
/// get the id of their workflow's package and move to the data folder. <c>enc:v1:</c> keys are copied as they are. A
/// relative <c>Storage</c> directory meant «inside the workspace» and now means «inside the package's data folder»: the
/// old folder is copied there (the original is not touched).
/// </remarks>
public sealed class WorkspaceMigration(YamlReader reader, PackageStore packages, ISecretProtector? protector = null, MasterKeyProvider? keys = null)
{
    private static readonly JsonSerializerOptions FileJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private string Root => packages.WorkspaceDirectory;

    /// <summary>True when the workspace has an <c>environment.json</c> or a <c>workflows/*.yaml</c>.</summary>
    public bool IsLegacy() => File.Exists(Path.Combine(Root, "environment.json")) || YamlFiles().Count > 0;

    private List<string> YamlFiles()
        => Directory.Exists(packages.WorkflowsDirectory)
            ? [.. Directory.EnumerateFiles(packages.WorkflowsDirectory, "*.yaml").Where(f => f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase)]
            : [];

    /// <summary>Migrates the workspace; with <paramref name="dryRun"/> only reports.</summary>
    public MigrationReport Run(bool dryRun = false)
    {
        string envPath = Path.Combine(Root, "environment.json");
        List<string> yamls = YamlFiles();
        if (!File.Exists(envPath) && yamls.Count == 0)
        {
            return new MigrationReport { DryRun = dryRun, Needed = false };
        }

        List<string> warnings = [];
        List<string> errors = [];
        byte[]? envBytes = null;
        if (File.Exists(envPath))
        {
            envBytes = File.ReadAllBytes(envPath);
            try
            {
                if (JsonNode.Parse(PackageContents.DecodeText(envBytes)) is not JsonObject)
                {
                    errors.Add("environment.json must contain a JSON object.");
                }
            }
            catch (JsonException)
            {
                errors.Add("environment.json is not valid JSON.");
            }
        }

        if (errors.Count > 0)
        {
            return new MigrationReport { DryRun = dryRun, Needed = true, Errors = errors };
        }

        string configText = envBytes != null ? PackageContents.DecodeText(envBytes) : ConfigStore.Format(ConfigStore.DefaultConfig());
        JsonObject config = (JsonObject)JsonNode.Parse(configText)!;
        if (keys is { IsUnlocked: true } && protector != null && ConfigStore.ResealInMemory(config, protector, keys) is { Changed: true } resealed)
        {
            // Specification §11.3: with the master password unlocked, the enc:v1 keys that decrypt are written as enc:v2.
            configText = ConfigStore.Format(config);
            warnings.AddRange(resealed.Warnings);
        }

        bool encrypted = configText.Contains("\"enc:v1:", StringComparison.Ordinal);
        Dictionary<string, PackageSummary> existing = packages.List()
            .Where(p => p.Id != null && !p.Problems.Contains("duplicate-id"))
            .ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

        // 1. Packages: built and validated in memory first.
        List<(MigratedPackage Info, PackageContents? Contents, string Path, string Yaml)> work = [];
        Dictionary<string, string> idByName = new(StringComparer.OrdinalIgnoreCase);
        foreach (string yamlPath in yamls)
        {
            string name = Path.GetFileNameWithoutExtension(yamlPath);
            string zipRelative = Path.Combine("workflows", name + ".zip");
            if (!WorkspaceStore.IsValidName(name))
            {
                errors.Add($"Workflow '{name}': the name is not valid for a package.");
                continue;
            }

            if (existing.TryGetValue(name, out PackageSummary? already))
            {
                idByName[name] = already.Id!;
                warnings.Add($"Package '{name}' already exists; the workflow was not converted again.");
                work.Add((new MigratedPackage { Name = name, Id = already.Id, File = zipRelative, Created = false }, null, string.Empty, string.Empty));
                continue;
            }

            string yaml = File.ReadAllText(yamlPath);
            WorkflowDocument document;
            try
            {
                document = reader.Read(yaml).Document;
            }
            catch (WorkflowYamlException ex)
            {
                errors.Add($"Workflow '{name}' cannot be read (line {ex.Errors[0].Line}): {ex.Errors[0].Message}");
                continue;
            }

            PackageContents contents = new(PackageManifest.Create(name, PackageFormat.KindWorkflow));
            contents.SetText(PackageFormat.WorkflowEntry, yaml);
            if (Path.Combine(packages.WorkflowsDirectory, name + ".layout.json") is { } layoutPath && File.Exists(layoutPath))
            {
                contents.Set(PackageFormat.LayoutEntry, File.ReadAllBytes(layoutPath));
            }

            contents.SetText(PackageFormat.ConfigEntry, configText);
            (List<string> schemas, List<string> missing) = CopySchemas(document, contents);
            List<string> prompts = CopyPrompts(document, contents);
            if (missing.Count > 0)
            {
                warnings.Add($"Workflow '{name}' names schema(s) the workspace does not have: {string.Join(", ", missing)}.");
            }

            try
            {
                PackageArchive.Validate(contents, reader);
            }
            catch (InvalidPackageException ex)
            {
                errors.Add($"Workflow '{name}' would not make a valid package: {ex.Message}");
                continue;
            }

            idByName[name] = contents.Manifest.Id;
            work.Add((new MigratedPackage
            {
                Name = name, Id = contents.Manifest.Id, File = zipRelative, Created = true,
                Schemas = schemas, Prompts = prompts, MissingSchemas = missing
            }, contents, Path.Combine(packages.WorkflowsDirectory, name + ".zip"), yaml));
        }

        // 2. The configuration library.
        string? library = null;
        PackageContents? libraryContents = null;
        string libraryPath = Path.Combine(Root, "library", "configs", "default.zip");
        if (envBytes != null)
        {
            if (File.Exists(libraryPath))
            {
                warnings.Add("library/configs/default.zip already exists; environment.json was not copied there.");
            }
            else
            {
                libraryContents = new PackageContents(PackageManifest.Create("default", PackageFormat.KindConfig, "Configuration of the old workspace (environment.json)"));
                libraryContents.SetText(PackageFormat.ConfigEntry, configText);
                try
                {
                    PackageArchive.Validate(libraryContents);
                    library = Path.Combine("library", "configs", "default.zip");
                }
                catch (InvalidPackageException ex)
                {
                    errors.Add("environment.json cannot become a library configuration: " + ex.Message);
                    libraryContents = null;
                }
            }
        }

        // 3. Relative storage folders change meaning: they were inside the workspace, now they are inside the package's data.
        List<(string Source, string Directory)> storage = RelativeStorage(config);
        foreach ((string source, string directory) in storage.Where(s => Directory.Exists(s.Source)))
        {
            warnings.Add($"Storage directory '{directory}' is now relative to each package's data folder (data/packages/<id>/{directory}); the existing contents are copied there and the original is left in place.");
        }

        // 4. Sessions and suspended-run records are migrated only when every workflow went through.
        bool complete = errors.Count == 0;
        List<(string Path, JsonObject Node)> sessions = complete ? ReadJsonFiles(Path.Combine(Root, "sessions"), warnings) : [];
        List<(string Path, JsonObject Node)> suspended = complete ? ReadJsonFiles(Path.Combine(Root, "runs", "suspended"), warnings) : [];
        foreach ((string path, JsonObject node) in sessions)
        {
            if (node["session"] is JsonObject session && session["workflow"]?.GetValue<string>() is { } workflow && !idByName.ContainsKey(workflow) && !existing.ContainsKey(workflow))
            {
                warnings.Add($"Session '{Path.GetFileName(path)}' belongs to workflow '{workflow}', which has no package: it is kept as an orphan.");
            }
        }

        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string legacy = Path.Combine(Root, "legacy", stamp);
        for (int n = 2; Directory.Exists(legacy); n++)
        {
            legacy = Path.Combine(Root, "legacy", $"{stamp}-{n}");
        }

        MigrationReport Report() => new()
        {
            DryRun = dryRun,
            Needed = true,
            LegacyDirectory = complete ? Path.GetRelativePath(Root, legacy) : null,
            Packages = [.. work.Select(w => w.Info)],
            ConfigLibrary = library,
            Sessions = sessions.Count,
            SuspendedRuns = suspended.Count,
            EncryptedKeysPending = encrypted,
            Warnings = warnings,
            Errors = errors
        };

        if (dryRun)
        {
            return Report();
        }

        // 5. Write: packages, library, data, then move the originals.
        foreach ((MigratedPackage info, PackageContents? contents, string path, string _) in work.Where(w => w.Contents != null))
        {
            PackageArchive.WriteFile(path, contents!, reader);
            foreach ((string source, string directory) in storage.Where(s => Directory.Exists(s.Source)))
            {
                CopyDirectory(source, Path.Combine(packages.DataDirectoryOf(info.Id!), directory));
            }
        }

        if (libraryContents != null)
        {
            PackageArchive.WriteFile(libraryPath, libraryContents);
        }

        if (!complete)
        {
            // Moves only what is fully converted: the workflows that went through (their .yaml and layout).
            foreach ((MigratedPackage info, PackageContents? contents, string _, string _) in work.Where(w => w.Contents != null))
            {
                MoveToLegacy(legacy, Path.Combine(packages.WorkflowsDirectory, info.Name + ".yaml"));
                MoveToLegacy(legacy, Path.Combine(packages.WorkflowsDirectory, info.Name + ".layout.json"));
            }

            return Report();
        }

        foreach ((string path, JsonObject node) in sessions)
        {
            if (node["session"] is JsonObject session)
            {
                string? workflow = session["workflow"]?.GetValue<string>();
                if (workflow != null && (idByName.TryGetValue(workflow, out string? id) || (existing.TryGetValue(workflow, out PackageSummary? p) && (id = p.Id) != null)))
                {
                    session["packageId"] = id;
                }
            }

            WriteData(Path.Combine(packages.DataDirectory, "sessions"), path, node);
        }

        foreach ((string path, JsonObject node) in suspended)
        {
            string? workflow = node["workflow"]?.GetValue<string>();
            if (workflow != null && (idByName.TryGetValue(workflow, out string? id) || (existing.TryGetValue(workflow, out PackageSummary? p) && (id = p.Id) != null)))
            {
                node["packageId"] = id;
                node["packageName"] = workflow;
            }

            node["version"] = 2;
            WriteData(Path.Combine(packages.DataDirectory, "runs", "suspended"), path, node);
        }

        foreach (string yamlPath in yamls)
        {
            string name = Path.GetFileNameWithoutExtension(yamlPath);
            MoveToLegacy(legacy, yamlPath);
            MoveToLegacy(legacy, Path.Combine(packages.WorkflowsDirectory, name + ".layout.json"));
        }

        MoveToLegacy(legacy, envPath);
        MoveToLegacy(legacy, Path.Combine(Root, "schemas"));
        MoveToLegacy(legacy, Path.Combine(Root, "prompts"));
        foreach ((string path, _) in sessions.Concat(suspended))
        {
            MoveToLegacy(legacy, path);
        }

        return Report();
    }

    // ── Pieces ───────────────────────────────────────────────────────────────

    private (List<string> Copied, List<string> Missing) CopySchemas(WorkflowDocument document, PackageContents contents)
    {
        string folder = Path.Combine(Root, "schemas");
        Dictionary<string, string> files = Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.json").Select(f => (Name: Path.GetFileNameWithoutExtension(f), Path: f))
                .Where(f => WorkspaceStore.IsValidName(f.Name))
                .GroupBy(f => SchemaRegistry.Normalize(f.Name), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Path, StringComparer.OrdinalIgnoreCase)
            : [];
        List<string> copied = [];
        List<string> missing = [];
        foreach (string name in document.AllSteps().SelectMany(s => new[] { s.InputSchema, s.OutputSchema }).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (files.TryGetValue(SchemaRegistry.Normalize(name), out string? path))
            {
                string actual = Path.GetFileNameWithoutExtension(path);
                contents.Set($"{PackageFormat.SchemasFolder}/{actual}.json", File.ReadAllBytes(path));
                copied.Add(actual);
            }
            else
            {
                missing.Add(name);
            }
        }

        return (copied, missing);
    }

    private List<string> CopyPrompts(WorkflowDocument document, PackageContents contents)
    {
        string folder = Path.Combine(Root, "prompts");
        Dictionary<string, string> files = Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.md").Select(f => (Name: Path.GetFileNameWithoutExtension(f), Path: f))
                .Where(f => WorkspaceStore.IsValidName(f.Name))
                .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Path, StringComparer.OrdinalIgnoreCase)
            : [];
        List<string> copied = [];
        foreach (string value in document.AllSteps()
            .SelectMany(s => new[] { "systemPrompt", "userPrompt" }.Select(k => s.Properties[k]))
            .Select(n => n is JsonValue v && v.TryGetValue(out string? text) ? text?.Trim() : null)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (files.TryGetValue(value, out string? path))
            {
                string actual = Path.GetFileNameWithoutExtension(path);
                contents.Set($"{PackageFormat.PromptsFolder}/{actual}.md", File.ReadAllBytes(path));
                copied.Add(actual);
            }
        }

        return copied;
    }

    /// <summary>Relative, variable-free <c>Storage.*.Directory</c> values of a configuration, with the old absolute location.</summary>
    private List<(string Source, string Directory)> RelativeStorage(JsonObject config)
    {
        List<(string, string)> result = [];
        JsonObject? storage = EnvironmentJson.GetObject(config, EnvironmentSections.Storage);
        foreach (string entry in new[] { "Context", "Conversation" })
        {
            if (EnvironmentJson.GetString(EnvironmentJson.GetObject(storage, entry), "Directory") is { Length: > 0 } directory
                && !directory.Contains("${", StringComparison.Ordinal) && !Path.IsPathRooted(directory)
                && !result.Any(r => r.Item2 == directory))
            {
                result.Add((Path.GetFullPath(directory, Root), directory));
            }
        }

        return result;
    }

    private static List<(string Path, JsonObject Node)> ReadJsonFiles(string folder, List<string> warnings)
    {
        List<(string, JsonObject)> result = [];
        if (!Directory.Exists(folder))
        {
            return result;
        }

        foreach (string file in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is JsonObject node)
                {
                    result.Add((file, node));
                    continue;
                }
            }
            catch (JsonException)
            {
                // Falls through to the warning.
            }

            warnings.Add($"'{Path.GetFileName(file)}' in {Path.GetFileName(folder)} is not a JSON object and was left where it is.");
        }

        return result;
    }

    private static void WriteData(string folder, string originalPath, JsonObject node)
    {
        string target = Path.Combine(folder, Path.GetFileName(originalPath));
        if (!File.Exists(target))
        {
            WorkspaceStore.WriteAtomic(target, node.ToJsonString(FileJson));
        }
    }

    private void MoveToLegacy(string legacy, string source)
    {
        if (!File.Exists(source) && !Directory.Exists(source))
        {
            return;
        }

        string target = Path.Combine(legacy, Path.GetRelativePath(Root, source));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (Directory.Exists(source))
        {
            Directory.Move(source, target);
        }
        else
        {
            File.Move(source, target, overwrite: true);
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            string destination = Path.Combine(target, Path.GetFileName(file));
            if (!File.Exists(destination))
            {
                File.Copy(file, destination);
            }
        }

        foreach (string directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }
}
