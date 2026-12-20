using AITaskAgent.LLM.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NJsonSchema;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Library;

/// <summary>
/// The library of a workspace (specification §6): <c>&lt;workspace&gt;/library/configs/&lt;name&gt;.zip</c> and
/// <c>library/templates/&lt;name&gt;.zip</c>, zips read and written with the package reader and writer (RN-01..07; the
/// manifest's <c>kind</c> is <c>config</c> or <c>template</c>). Items are always used by copy: applying a configuration or
/// inserting a template leaves the package with its own data and no link back (D4, D5).
/// </summary>
/// <remarks>
/// Configurations: save from a package (keeping the secrets or stripping them), apply to a package (replace or merge), read and
/// edit with the secrets masked, create a package from one. Templates: save a selection of steps as a template (with the
/// parameters the user picks), validate, insert into a package (typed parameter substitution, id remapping, copy or reuse of
/// schemas and prompts, warnings), edit, and tell whether a template changed since a package inserted it. Import, export,
/// rename and delete are common to both.
/// </remarks>
public sealed partial class LibraryStore
{
    private const string Extension = ".zip";

    private readonly Lock _gate = new();
    private readonly YamlReader _reader;
    private readonly StepCatalog _catalog;
    private readonly PackageStore _packages;
    private readonly ISecretProtector _protector;
    private readonly MasterKeyProvider? _keys;
    private readonly bool _requireMasterKey;
    private readonly ILogger _logger;
    private readonly Dictionary<string, (long Size, long Ticks, LibraryItemSummary Summary)> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Opens the library of the workspace of <paramref name="options"/> (creating <c>library/configs</c> and <c>library/templates</c>).</summary>
    public LibraryStore(
        WorkflowDesignerOptions options, YamlReader reader, StepCatalog catalog, PackageStore packages, ISecretProtector protector,
        MasterKeyProvider? keys = null, ILogger<LibraryStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _packages = packages ?? throw new ArgumentNullException(nameof(packages));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _keys = keys;
        _requireMasterKey = options.RequireMasterKeyForNewSecrets;
        _logger = logger ?? NullLogger<LibraryStore>.Instance;
        LibraryDirectory = Path.Combine(Path.GetFullPath(options.Workspace), "library");
        Directory.CreateDirectory(DirectoryOf(LibraryKind.Config));
        Directory.CreateDirectory(DirectoryOf(LibraryKind.Template));
    }

    /// <summary><c>&lt;workspace&gt;/library</c>.</summary>
    public string LibraryDirectory { get; }

    private string DirectoryOf(LibraryKind kind) => Path.Combine(LibraryDirectory, kind.Segment());

    private string PathOf(LibraryKind kind, string name)
    {
        WorkspaceStore.ValidateName(name);
        return Path.Combine(DirectoryOf(kind), name + Extension);
    }

    // ── Common: list, get, import, export, rename, delete ────────────────────

    /// <summary>The items of a kind, sorted by name; a zip that is not a valid item of that kind is listed with a problem.</summary>
    public IReadOnlyList<LibraryItemSummary> List(LibraryKind kind)
    {
        lock (_gate)
        {
            List<LibraryItemSummary> items = [];
            HashSet<string> present = new(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(DirectoryOf(kind), "*" + Extension).Order(StringComparer.OrdinalIgnoreCase))
            {
                string fileName = Path.GetFileName(file);
                if (fileName.StartsWith('.'))
                {
                    continue;
                }

                present.Add(file);
                items.Add(Summarize(kind, file));
            }

            foreach (string gone in _cache.Keys.Where(k => k.StartsWith(DirectoryOf(kind), StringComparison.OrdinalIgnoreCase) && !present.Contains(k)).ToList())
            {
                _cache.Remove(gone);
            }

            return items;
        }
    }

    /// <summary>The summary of one item.</summary>
    /// <exception cref="LibraryItemNotFoundException">No such item.</exception>
    public LibraryItemSummary Get(LibraryKind kind, string name)
    {
        lock (_gate)
        {
            string path = PathOf(kind, name);
            return File.Exists(path) ? Summarize(kind, path) : throw new LibraryItemNotFoundException(kind, name);
        }
    }

    /// <summary>True when the library has an item with that name.</summary>
    public bool Exists(LibraryKind kind, string name) => WorkspaceStore.IsValidName(name) && File.Exists(PathOf(kind, name));

    /// <summary>The zip of an item, to download.</summary>
    /// <exception cref="LibraryItemNotFoundException">No such item.</exception>
    public ExportedPackage Export(LibraryKind kind, string name)
    {
        lock (_gate)
        {
            string path = PathOf(kind, name);
            return File.Exists(path) ? new ExportedPackage(name + Extension, File.ReadAllBytes(path)) : throw new LibraryItemNotFoundException(kind, name);
        }
    }

    /// <summary>
    /// Adds an uploaded zip to the library. It is read and validated completely first (RN-01..05, the kind, and for a template
    /// its steps and parameters), so a zip that is wrong leaves the library untouched. An id already used by another item of
    /// the folder is replaced by a new one.
    /// </summary>
    /// <param name="kind">The folder.</param>
    /// <param name="zip">The zip.</param>
    /// <param name="name">File name to give it; by default the manifest's name.</param>
    /// <exception cref="InvalidPackageException">422: RN-01, 02, 03 or 05, another kind of package, or a template that is not valid (<c>invalid-template</c>).</exception>
    /// <exception cref="PackageTooLargeException">413: RN-04.</exception>
    /// <exception cref="InvalidWorkspaceNameException">The name is not valid.</exception>
    /// <exception cref="LibraryNameConflictException">An item with that name exists.</exception>
    public LibraryItemSummary Import(LibraryKind kind, Stream zip, string? name = null)
    {
        PackageContents contents = PackageArchive.Read(zip, _reader);
        if (contents.Manifest.Kind != kind.ManifestKind())
        {
            throw new InvalidPackageException("wrong-kind", $"The zip is a package of kind '{contents.Manifest.Kind}', not a library {kind.ManifestKind()}.", PackageFormat.ManifestEntry);
        }

        if (kind == LibraryKind.Template)
        {
            CheckTemplateContents(contents);
        }

        string finalName = name ?? contents.Manifest.Name;
        WorkspaceStore.ValidateName(finalName);
        lock (_gate)
        {
            string path = PathOf(kind, finalName);
            if (File.Exists(path))
            {
                throw new LibraryNameConflictException(kind, finalName);
            }

            PackageManifest manifest = contents.Manifest.Clone();
            manifest.Name = finalName;
            if (List(kind).Any(i => i.Id == manifest.Id))
            {
                manifest.Id = PackageFormat.NewId();
            }

            contents.SetManifest(manifest);
            PackageArchive.WriteFile(path, contents, _reader);
            return Summarize(kind, path);
        }
    }

    /// <summary>
    /// Renames an item: the file and <c>manifest.name</c> (and, for a template, <c>template:</c>); the id does not change. Nothing that
    /// was copied from it changes.
    /// </summary>
    /// <exception cref="LibraryItemNotFoundException">No such item.</exception>
    /// <exception cref="LibraryNameConflictException">The new name is taken.</exception>
    public LibraryItemSummary Rename(LibraryKind kind, string name, string newName)
    {
        WorkspaceStore.ValidateName(newName);
        lock (_gate)
        {
            string path = PathOf(kind, name);
            string target = PathOf(kind, newName);
            if (!File.Exists(path))
            {
                throw new LibraryItemNotFoundException(kind, name);
            }

            bool sameFile = string.Equals(path, target, StringComparison.OrdinalIgnoreCase);
            if (!sameFile && File.Exists(target))
            {
                throw new LibraryNameConflictException(kind, newName);
            }

            PackageContents contents = PackageArchive.Read(path, _reader);
            PackageManifest manifest = contents.Manifest.Clone();
            manifest.Name = newName;
            manifest.UpdatedAt = PackageManifest.Now();
            contents.SetManifest(manifest);
            if (kind == LibraryKind.Template && contents.TryGetText(PackageFormat.TemplateEntry) is { } yaml)
            {
                TemplateDocument template = _reader.ReadTemplate(yaml).Template;
                template.Name = newName;
                contents.SetText(PackageFormat.TemplateEntry, YamlEmitter.EmitTemplate(template));
            }

            PackageArchive.WriteFile(path, contents, _reader);
            if (!string.Equals(Path.GetFileName(path), newName + Extension, StringComparison.Ordinal))
            {
                File.Move(path, target, overwrite: sameFile);
            }

            _cache.Remove(path);
            return Summarize(kind, target);
        }
    }

    /// <summary>Deletes an item; no package is affected. False when it did not exist.</summary>
    public bool Delete(LibraryKind kind, string name)
    {
        lock (_gate)
        {
            string path = PathOf(kind, name);
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            _cache.Remove(path);
            return true;
        }
    }

    /// <summary>The <c>Secrets.Verifier</c> values of the library's configurations (distinct): part of what an unlock is checked against.</summary>
    public IReadOnlyList<string> KnownVerifiers()
        => [.. List(LibraryKind.Config).Select(i => i.Name).Select(TryReadConfigObject).Select(c => c == null ? null : ConfigSecrets.GetVerifier(c)).OfType<string>().Distinct(StringComparer.Ordinal)];

    /// <summary>True when a library configuration holds an encrypted secret.</summary>
    public bool HasEncryptedSecrets() => List(LibraryKind.Config).Any(i => i.HasSecrets);

    private LibraryItemSummary Summarize(LibraryKind kind, string path)
    {
        FileInfo info = new(path);
        if (_cache.TryGetValue(path, out var cached) && cached.Size == info.Length && cached.Ticks == info.LastWriteTimeUtc.Ticks)
        {
            return cached.Summary;
        }

        string fileName = Path.GetFileName(path);
        string name = fileName[..^Extension.Length];
        LibraryItemSummary Failed(string reason) => new()
        {
            Kind = kind.ManifestKind(), Name = name, File = fileName, UpdatedAt = info.LastWriteTimeUtc, Problems = [$"invalid: {reason}"]
        };

        LibraryItemSummary summary;
        try
        {
            PackageContents contents = PackageArchive.Read(File.ReadAllBytes(path), _reader);
            if (contents.Manifest.Kind != kind.ManifestKind())
            {
                summary = Failed($"it is a package of kind '{contents.Manifest.Kind}', not a library {kind.ManifestKind()}");
            }
            else if (!WorkspaceStore.IsValidName(name))
            {
                summary = Failed("the file name is not a valid library name");
            }
            else if (kind == LibraryKind.Config)
            {
                summary = new LibraryItemSummary
                {
                    Kind = kind.ManifestKind(), Name = name, File = fileName, Id = contents.Manifest.Id, Description = contents.Manifest.Description,
                    UpdatedAt = contents.Manifest.UpdatedAt, HasSecrets = ContainsEncrypted(contents.TryGetText(PackageFormat.ConfigEntry))
                };
            }
            else
            {
                (TemplateDocument template, Dictionary<string, string> prompts, _, _) = LoadTemplate(contents);
                summary = new LibraryItemSummary
                {
                    Kind = kind.ManifestKind(), Name = name, File = fileName, Id = contents.Manifest.Id, Description = contents.Manifest.Description ?? template.Description,
                    UpdatedAt = contents.Manifest.UpdatedAt, Steps = template.AllSteps().Count(),
                    Parameters = [.. (template.Parameters?["properties"] as JsonObject ?? []).Select(p => p.Key)],
                    Requires = TemplateEngine.Requirements(template, [.. prompts.Keys]), Sha256 = HashOf(contents, template)
                };
            }
        }
        catch (InvalidPackageException ex)
        {
            summary = Failed(ex.Message);
        }
        catch (IOException ex)
        {
            summary = Failed("the file cannot be read: " + ex.GetType().Name);
        }

        _cache[path] = (info.Length, info.LastWriteTimeUtc.Ticks, summary);
        return summary;
    }

    private PackageContents ReadContents(LibraryKind kind, string name)
    {
        string path = PathOf(kind, name);
        if (!File.Exists(path))
        {
            throw new LibraryItemNotFoundException(kind, name);
        }

        PackageContents contents = PackageArchive.Read(path, _reader);
        return contents.Manifest.Kind == kind.ManifestKind()
            ? contents
            : throw new InvalidPackageException("wrong-kind", $"'{name}' is a package of kind '{contents.Manifest.Kind}', not a library {kind.ManifestKind()}.", PackageFormat.ManifestEntry);
    }

    private static bool ContainsEncrypted(string? configJson)
    {
        if (configJson == null)
        {
            return false;
        }

        try
        {
            return JsonNode.Parse(configJson) is JsonObject config && SecretSlot.All(config).Any(s => ApiKeySecrets.IsEncrypted(s.Value));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private JsonObject? TryReadConfigObject(string name)
    {
        try
        {
            return JsonNode.Parse(ReadContents(LibraryKind.Config, name).TryGetText(PackageFormat.ConfigEntry) ?? "{}") as JsonObject;
        }
        catch (Exception ex) when (ex is InvalidPackageException or JsonException or FileNotFoundException)
        {
            return null;
        }
    }

    // ── Configurations (RF-10..14) ───────────────────────────────────────────

    /// <summary>
    /// Saves the configuration of an open package (its working copy, as the user sees it) as <c>library/configs/&lt;name&gt;.zip</c>
    /// (RF-10). With <see cref="SecretsExportMode.Keep"/> the secrets stay encrypted (resealed to <c>enc:v2:</c> first when a
    /// password is unlocked); with <see cref="SecretsExportMode.Strip"/> they are removed (§5.6) and the <c>Secrets</c> section dropped.
    /// </summary>
    /// <exception cref="LibraryNameConflictException">The name is taken and <paramref name="overwrite"/> is false.</exception>
    public LibraryItemSummary SaveConfigFromPackage(
        string name, IPackageFolder package, SecretsExportMode secrets, StripStyle style = StripStyle.Variables, string? description = null, bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(package);
        lock (_gate)
        {
            string path = PathOf(LibraryKind.Config, name);
            PackageManifest manifest = PackageManifest.Create(name, PackageFormat.KindConfig, description);
            if (File.Exists(path))
            {
                if (!overwrite)
                {
                    throw new LibraryNameConflictException(LibraryKind.Config, name);
                }

                manifest.Id = TryReadManifest(path)?.Id ?? manifest.Id;
            }

            JsonObject config = (JsonObject?)package.Config.ReadRaw()?.DeepClone() ?? ConfigStore.DefaultConfig();
            if (secrets == SecretsExportMode.Strip)
            {
                PackageSecrets.StripConfig(config, style);
            }
            else
            {
                _ = package.Config.ResealInMemory(config);
            }

            PackageContents contents = new(manifest);
            contents.SetText(PackageFormat.ConfigEntry, ConfigStore.Format(config));
            PackageArchive.WriteFile(path, contents, _reader);
            return Summarize(LibraryKind.Config, path);
        }
    }

    /// <summary>
    /// The configuration of a library item with its secrets masked (<c>GET /library/configs/{n}</c>): the same shape the package's
    /// configuration editor gets.
    /// </summary>
    /// <exception cref="LibraryItemNotFoundException">No such item.</exception>
    public JsonObject ReadConfig(string name) => WithConfig(name, write: false, store => store.Read());

    /// <summary>
    /// Saves an edited configuration into the library item (<c>PUT /library/configs/{n}</c>), with the same rules as a package's
    /// <see cref="ConfigStore.SaveWithReport"/> (masked values keep what is stored, new secrets are encrypted...).
    /// </summary>
    /// <exception cref="LibraryItemNotFoundException">No such item.</exception>
    /// <exception cref="EnvironmentValidationException">The configuration is not valid; nothing was written.</exception>
    /// <exception cref="SecretsLockedException">A new secret needs encrypting and the master password is required and locked.</exception>
    public ConfigSaveResult SaveConfig(string name, JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return WithConfig(name, write: true, store => store.SaveWithReport(config));
    }

    private T WithConfig<T>(string name, bool write, Func<ConfigStore, T> action)
    {
        lock (_gate)
        {
            PackageContents contents = ReadContents(LibraryKind.Config, name);
            string folder = Path.Combine(_packages.DataDirectory, "work", "lib-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(folder);
                WorkspaceStore workspace = new(folder);
                File.WriteAllText(workspace.ConfigPath, contents.TryGetText(PackageFormat.ConfigEntry) ?? "{}", new System.Text.UTF8Encoding(false));
                ConfigStore store = new(workspace, _protector, _keys, _requireMasterKey);
                T result = action(store);
                if (write)
                {
                    contents.SetText(PackageFormat.ConfigEntry, File.ReadAllText(workspace.ConfigPath));
                    PackageManifest manifest = contents.Manifest.Clone();
                    manifest.UpdatedAt = PackageManifest.Now();
                    contents.SetManifest(manifest);
                    PackageArchive.WriteFile(PathOf(LibraryKind.Config, name), contents, _reader);
                }

                return result;
            }
            finally
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("The temporary folder of a library configuration could not be deleted ({Reason}).", ex.GetType().Name);
                }
            }
        }
    }

    /// <summary>
    /// Applies a library configuration to an open package (RF-11, RF-12): the package's working copy changes and stays unsaved until
    /// <see cref="PackageStore.Save"/>. <see cref="ApplyMode.Replace"/>: its <c>config.json</c> becomes the library's.
    /// <see cref="ApplyMode.Merge"/>: providers, profiles, fallbacks and MCP servers the package lacks (by name, ignoring case) are added,
    /// what both have is kept as the package's and listed in <see cref="ConfigApplyResult.Conflicts"/> (unless identical);
    /// <c>Storage</c> and <c>FileTools</c> are copied only when the package has no such section, and <c>DefaultProfile</c> only when the
    /// package has none or had no profiles. A source written with the former keys (<c>Roles</c>, <c>DefaultRole</c>,
    /// <c>RoleDefaults</c>) is read with the current ones. Secrets are copied as they are (<c>enc:v2:</c> values are resealed to the package's salt at the
    /// next save); those that do not decrypt with the current password or user come back in <see cref="ConfigApplyResult.Reenter"/>.
    /// </summary>
    /// <exception cref="LibraryItemNotFoundException">No such item.</exception>
    /// <exception cref="PackageReadOnlyException">The package is open read-only.</exception>
    public ConfigApplyResult ApplyConfig(string name, PackageSession package, ApplyMode mode = ApplyMode.Replace, IEnumerable<string>? sections = null)
    {
        ArgumentNullException.ThrowIfNull(package);
        lock (_gate)
        {
            PackageContents contents = ReadContents(LibraryKind.Config, name);
            JsonObject library = JsonNode.Parse(contents.TryGetText(PackageFormat.ConfigEntry) ?? "{}") as JsonObject ?? [];
            return ApplyConfigObject(library, package, mode, sections);
        }
    }

    /// <summary>The sections a library configuration has (the checkboxes of «Aplicar configuración…»).</summary>
    /// <exception cref="LibraryItemNotFoundException">No such item.</exception>
    public IReadOnlyList<ConfigSectionInfo> DescribeConfigSections(string name)
    {
        lock (_gate)
        {
            return ConfigSections.Describe(JsonNode.Parse(ReadContents(LibraryKind.Config, name).TryGetText(PackageFormat.ConfigEntry) ?? "{}") as JsonObject ?? []);
        }
    }

    /// <summary>The sections of the saved <c>config.json</c> of another package of the workspace (the checkboxes of «Otro paquete»).</summary>
    /// <exception cref="PackageNotFoundException">No such package.</exception>
    public IReadOnlyList<ConfigSectionInfo> DescribePackageConfigSections(string packageId)
    {
        lock (_gate)
        {
            return ConfigSections.Describe(JsonNode.Parse(_packages.ReadSaved(packageId).TryGetText(PackageFormat.ConfigEntry) ?? "{}") as JsonObject ?? []);
        }
    }

    /// <summary>
    /// Applies the saved <c>config.json</c> of another package of the workspace (by id) to an open package, with the same rules as
    /// <see cref="ApplyConfig"/> (replace or merge; secrets travel as stored, never in plaintext). Importing providers and profiles from
    /// another zip without going through the library.
    /// </summary>
    /// <exception cref="PackageNotFoundException">No such source package.</exception>
    /// <exception cref="InvalidPackageException">The source package cannot be read.</exception>
    public ConfigApplyResult ApplyConfigFromPackage(string sourcePackageId, PackageSession package, ApplyMode mode = ApplyMode.Merge, IEnumerable<string>? sections = null)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (string.Equals(sourcePackageId, package.PackageId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidPackageException("same-package", "The source package is the one being edited.", PackageFormat.ConfigEntry);
        }

        lock (_gate)
        {
            JsonObject source = JsonNode.Parse(_packages.ReadSaved(sourcePackageId).TryGetText(PackageFormat.ConfigEntry) ?? "{}") as JsonObject ?? [];
            return ApplyConfigObject(source, package, mode, sections);
        }
    }

    /// <summary>The shared body of <see cref="ApplyConfig"/> and <see cref="ApplyConfigFromPackage"/>: <paramref name="library"/> is the source configuration.</summary>
    /// <param name="library">The source configuration.</param>
    /// <param name="package">The open package that receives it.</param>
    /// <param name="mode">Replace or merge, applied only to the selected sections when <paramref name="sections"/> is given.</param>
    /// <param name="sections">Ids of <see cref="ConfigSections"/>; <c>null</c> = the whole configuration (the behaviour before sections).</param>
    /// <exception cref="ArgumentException">Unknown section ids, or an empty list.</exception>
    public ConfigApplyResult ApplyConfigObject(JsonObject library, PackageSession package, ApplyMode mode = ApplyMode.Replace, IEnumerable<string>? sections = null)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(package);
        IReadOnlyList<string>? selected = ConfigSections.Normalize(sections);
        // A source written before plugins (Extensions.<Name>) is read as Plugins.<id>, and one written before profiles (Roles,
        // DefaultRole, RoleDefaults) with the current keys, like the package's own configuration.
        library = (JsonObject)library.DeepClone();
        ConfigStore.Migrate(library);
        lock (_gate)
        {
            JsonObject current = package.Config.ReadRaw() ?? ConfigStore.DefaultConfig();
            List<ConfigConflict> conflicts = [];
            HashSet<string> addedProviders = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> addedServers = new(StringComparer.OrdinalIgnoreCase);
            JsonObject result;
            List<string> importedProfiles = [];
            if (selected != null)
            {
                result = (JsonObject)current.DeepClone();
                ApplySections(result, library, mode, selected, conflicts, addedProviders, addedServers, importedProfiles);
            }
            else if (mode == ApplyMode.Replace)
            {
                result = (JsonObject)library.DeepClone();
            }
            else
            {
                result = (JsonObject)current.DeepClone();
                MergeConfig(result, library, conflicts, addedProviders, addedServers);
            }

            package.Config.WriteRaw(result);

            List<string> reenter = [];
            List<string> warnings = [];
            int unchecked_ = 0;
            string? verifier = ConfigSecrets.GetVerifier(library);
            bool verifierOpens = _keys is { IsUnlocked: true } && verifier != null && _keys.Opens(verifier);
            foreach (SecretSlot slot in SecretSlot.All(result))
            {
                bool fromLibrary = (selected == null && mode == ApplyMode.Replace) || (slot.IsProvider ? addedProviders.Contains(slot.Owner)
                    : slot.IsPlugin ? EnvironmentJson.GetObject(EnvironmentJson.GetObject(library, EnvironmentSections.Plugins), slot.Owner) != null
                    : addedServers.Contains(slot.Owner));
                if (!fromLibrary || slot.Value is not { Length: > 0 } value || ConfigStore.IsVariable(value) || value == ConfigStore.Mask)
                {
                    continue;
                }

                if (ApiKeySecrets.IsV1(value))
                {
                    try
                    {
                        _ = ApiKeySecrets.Decrypt(_protector, slot.Name, value);
                    }
                    catch (ApiKeyDecryptionException)
                    {
                        reenter.Add(slot.Display);
                    }
                }
                else if (ApiKeySecrets.IsV2(value))
                {
                    if (_keys is not { IsUnlocked: true })
                    {
                        unchecked_++;
                    }
                    else if (verifier != null && !verifierOpens)
                    {
                        reenter.Add(slot.Display);
                    }
                    else
                    {
                        try
                        {
                            _ = ApiKeySecrets.DecryptV2(_keys, slot.Name, slot.Subject, value);
                        }
                        catch (ApiKeyDecryptionException)
                        {
                            reenter.Add(slot.Display);
                        }
                    }
                }
            }

            if (unchecked_ > 0)
            {
                warnings.Add($"{unchecked_} clave(s) cifrada(s) con contraseña maestra no se han podido comprobar porque no hay ninguna desbloqueada; se recifrarán al guardar si es la misma contraseña.");
            }

            if (importedProfiles.Count > 0)
            {
                JsonObject providers = EnvironmentJson.GetObject(result, "Providers") ?? [];
                JsonObject profiles = EnvironmentJson.GetObject(result, LlmEnvironmentMigrator.ProfilesKey) ?? [];
                string[] missing = [.. importedProfiles
                    .Select(r => EnvironmentJson.FindKey(profiles, r) is { } k ? EnvironmentJson.GetString(profiles[k] as JsonObject, "Provider") : null)
                    .Where(p => !string.IsNullOrWhiteSpace(p) && EnvironmentJson.FindKey(providers, p!) == null)
                    .Select(p => p!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)];
                if (missing.Length > 0)
                {
                    warnings.Add($"Los perfiles importados apuntan a proveedores que el paquete no tiene: {string.Join(", ", missing.Select(m => $"'{m}'"))}. Importa también los proveedores o cambia el proveedor de esos perfiles.");
                }
            }

            warnings.AddRange(ConfigStore.Validate(result).Select(e => "Configuración resultante: " + e));
            warnings.AddRange(EnvironmentSections.Validate(result).Select(e => "Configuración resultante: " + e));
            return new ConfigApplyResult { Mode = mode == ApplyMode.Merge ? "merge" : "replace", Conflicts = conflicts, Reenter = reenter, Warnings = warnings, Sections = selected };
        }
    }

    /// <summary>
    /// Applies only the selected sections of <paramref name="source"/> to <paramref name="target"/> (a clone of the package's
    /// configuration). Replace: each selected section the source has takes the source's value and the rest of the package stays as it
    /// was. Merge: the rules of <see cref="MergeConfig"/> for the selected sections, plus the selected plugins' own sections
    /// (added when the package has none by that name; kept and listed as a conflict when it has a different one).
    /// </summary>
    private static void ApplySections(JsonObject target, JsonObject source, ApplyMode mode, IReadOnlyList<string> selected, List<ConfigConflict> conflicts, HashSet<string> addedProviders, HashSet<string> addedServers, List<string> importedProfiles)
    {
        bool providers = selected.Contains(ConfigSections.Providers);
        bool profiles = selected.Contains(ConfigSections.Profiles);
        bool mcp = selected.Contains(ConfigSections.Mcp);
        if (mode == ApplyMode.Merge)
        {
            JsonObject filtered = [];
            void Take(string key)
            {
                if (EnvironmentJson.FindKey(source, key) is { } k)
                {
                    filtered[key] = source[k]?.DeepClone();
                }
            }

            if (providers)
            {
                Take("Providers");
                Take("FallbackProviders");
            }

            if (profiles)
            {
                Take(LlmEnvironmentMigrator.ProfilesKey);
                Take(LlmEnvironmentMigrator.DefaultProfileKey);
                Take(LlmConfigValidation.ProfileDefaults);
            }

            if (mcp)
            {
                Take(EnvironmentSections.Mcp);
            }

            if (selected.Contains(ConfigSections.Timeouts))
            {
                Take(EnvironmentSections.Timeouts);
            }

            if (selected.Contains(ConfigSections.Storage))
            {
                Take(EnvironmentSections.Storage);
            }

            if (selected.Contains(ConfigSections.FileTools))
            {
                Take(EnvironmentSections.FileTools);
            }

            JsonObject profilesBefore = (EnvironmentJson.GetObject(target, LlmEnvironmentMigrator.ProfilesKey) ?? []).DeepClone() as JsonObject ?? [];
            MergeConfig(target, filtered, conflicts, addedProviders, addedServers);
            if (profiles && EnvironmentJson.GetObject(filtered, LlmEnvironmentMigrator.ProfilesKey) is { } sourceProfiles)
            {
                importedProfiles.AddRange(sourceProfiles.Select(p => p.Key).Where(n => EnvironmentJson.FindKey(profilesBefore, n) == null));
            }
        }
        else
        {
            void Replace(string key)
            {
                if (EnvironmentJson.FindKey(source, key) is not { } k)
                {
                    return;
                }

                if (EnvironmentJson.FindKey(target, key) is { } own)
                {
                    target.Remove(own);
                }

                target[key] = source[k]?.DeepClone();
            }

            if (providers)
            {
                Replace("Providers");
                Replace("FallbackProviders");
                foreach (KeyValuePair<string, JsonNode?> p in EnvironmentJson.GetObject(source, "Providers") ?? [])
                {
                    addedProviders.Add(p.Key);
                }
            }

            if (profiles)
            {
                Replace(LlmEnvironmentMigrator.ProfilesKey);
                Replace(LlmEnvironmentMigrator.DefaultProfileKey);
                Replace(LlmConfigValidation.ProfileDefaults);
                importedProfiles.AddRange((EnvironmentJson.GetObject(source, LlmEnvironmentMigrator.ProfilesKey) ?? []).Select(p => p.Key));
            }

            if (mcp)
            {
                Replace(EnvironmentSections.Mcp);
                foreach (JsonObject server in (EnvironmentJson.Get(source, EnvironmentSections.Mcp) as JsonArray ?? []).OfType<JsonObject>())
                {
                    addedServers.Add(EnvironmentJson.GetString(server, "Name")?.Trim() ?? string.Empty);
                }
            }

            if (selected.Contains(ConfigSections.Timeouts))
            {
                Replace(EnvironmentSections.Timeouts);
            }

            if (selected.Contains(ConfigSections.Storage))
            {
                Replace(EnvironmentSections.Storage);
            }

            if (selected.Contains(ConfigSections.FileTools))
            {
                Replace(EnvironmentSections.FileTools);
            }
        }

        foreach (string id in selected.Where(s => s.StartsWith(ConfigSections.PluginPrefix, StringComparison.Ordinal)))
        {
            string name = id[ConfigSections.PluginPrefix.Length..];
            JsonObject? from = EnvironmentJson.GetObject(source, EnvironmentSections.Plugins);
            if (from == null || EnvironmentJson.FindKey(from, name) is not { } sourceKey)
            {
                continue;
            }

            string key = EnvironmentJson.FindKey(target, EnvironmentSections.Plugins) ?? EnvironmentSections.Plugins;
            JsonObject own = target[key] as JsonObject ?? [];
            target[key] = own;
            JsonNode? value = from[sourceKey];
            if (EnvironmentJson.FindKey(own, name) is { } existing)
            {
                if (mode == ApplyMode.Replace)
                {
                    own[existing] = value?.DeepClone();
                }
                else if (!JsonNode.DeepEquals(own[existing], value))
                {
                    conflicts.Add(new ConfigConflict("plugin", name));
                }
            }
            else
            {
                own[name] = value?.DeepClone();
            }
        }
    }

    private static void MergeConfig(JsonObject target, JsonObject library, List<ConfigConflict> conflicts, HashSet<string> addedProviders, HashSet<string> addedServers)
    {
        bool hadProfiles = (EnvironmentJson.GetObject(target, LlmEnvironmentMigrator.ProfilesKey) ?? []).Count > 0;
        (string Section, string Kind, HashSet<string>? Added)[] sections = [("Providers", "provider", addedProviders), (LlmEnvironmentMigrator.ProfilesKey, "profile", null)];
        foreach ((string section, string kind, HashSet<string>? added) in sections)
        {
            if (EnvironmentJson.GetObject(library, section) is not { } source)
            {
                continue;
            }

            string key = EnvironmentJson.FindKey(target, section) ?? section;
            JsonObject destination = target[key] as JsonObject ?? [];
            target[key] = destination;
            foreach ((string name, JsonNode? node) in source)
            {
                if (EnvironmentJson.FindKey(destination, name) is { } existing)
                {
                    if (!JsonNode.DeepEquals(destination[existing], node))
                    {
                        conflicts.Add(new ConfigConflict(kind, name));
                    }
                }
                else
                {
                    destination[name] = node?.DeepClone();
                    added?.Add(name);
                }
            }
        }

        if (EnvironmentJson.Get(library, "FallbackProviders") is JsonArray fallbacks)
        {
            string key = EnvironmentJson.FindKey(target, "FallbackProviders") ?? "FallbackProviders";
            JsonArray destination = target[key] as JsonArray ?? [];
            target[key] = destination;
            foreach (JsonNode? fallback in fallbacks)
            {
                if (!destination.Any(d => JsonNode.DeepEquals(d, fallback) || (d is JsonValue dv && fallback is JsonValue fv && string.Equals(dv.ToString(), fv.ToString(), StringComparison.OrdinalIgnoreCase))))
                {
                    destination.Add(fallback?.DeepClone());
                }
            }
        }

        if (EnvironmentJson.Get(library, EnvironmentSections.Mcp) is JsonArray servers)
        {
            string key = EnvironmentJson.FindKey(target, EnvironmentSections.Mcp) ?? EnvironmentSections.Mcp;
            JsonArray destination = target[key] as JsonArray ?? [];
            target[key] = destination;
            foreach (JsonObject server in servers.OfType<JsonObject>())
            {
                string serverName = EnvironmentJson.GetString(server, "Name")?.Trim() ?? string.Empty;
                JsonObject? existing = destination.OfType<JsonObject>().FirstOrDefault(d => string.Equals(EnvironmentJson.GetString(d, "Name")?.Trim(), serverName, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    destination.Add(server.DeepClone());
                    addedServers.Add(serverName);
                }
                else if (!JsonNode.DeepEquals(existing, server))
                {
                    conflicts.Add(new ConfigConflict("mcp", serverName));
                }
            }
        }

        // Whole sections: added when the package has none; the package's own is kept as it is (ProfileDefaults travels with the profiles).
        foreach (string section in new[] { EnvironmentSections.Storage, EnvironmentSections.FileTools, EnvironmentSections.Timeouts, LlmConfigValidation.ProfileDefaults })
        {
            if (EnvironmentJson.FindKey(target, section) == null && EnvironmentJson.Get(library, section) is { } value)
            {
                target[section] = value.DeepClone();
            }
        }

        if (EnvironmentJson.Get(library, LlmEnvironmentMigrator.DefaultProfileKey) is { } defaultProfile
            && (string.IsNullOrEmpty(EnvironmentJson.GetString(target, LlmEnvironmentMigrator.DefaultProfileKey)) || !hadProfiles))
        {
            target[EnvironmentJson.FindKey(target, LlmEnvironmentMigrator.DefaultProfileKey) ?? LlmEnvironmentMigrator.DefaultProfileKey] = defaultProfile.DeepClone();
        }
    }

    /// <summary>
    /// Creates a package from a library configuration (RF-13, <c>POST /packages { name, fromConfig }</c>): an empty workflow with a
    /// copy of the configuration (secrets as they are; the verifier travels with them).
    /// </summary>
    /// <exception cref="LibraryItemNotFoundException">No such configuration.</exception>
    /// <exception cref="PackageNameConflictException">A package with that name exists.</exception>
    public PackageSummary CreatePackage(string packageName, string configName, string? description = null)
    {
        JsonObject config = JsonNode.Parse(ReadContents(LibraryKind.Config, configName).TryGetText(PackageFormat.ConfigEntry) ?? "{}") as JsonObject ?? ConfigStore.DefaultConfig();
        ConfigStore.Migrate(config);
        return _packages.Create(packageName, description, config);
    }

    // ── Templates: reading ───────────────────────────────────────────────────

    /// <summary>A template with its steps, layout, parameters and requirements (RF-20: what the list, the preview and the insertion form show).</summary>
    /// <exception cref="LibraryItemNotFoundException">No such template.</exception>
    /// <exception cref="InvalidPackageException"><c>invalid-template</c>: its <c>template.yaml</c> cannot be read.</exception>
    public async Task<TemplateDetail> GetTemplateAsync(string name)
    {
        PackageContents contents;
        lock (_gate)
        {
            contents = ReadContents(LibraryKind.Template, name);
        }

        (TemplateDocument template, Dictionary<string, string> prompts, Dictionary<string, string> schemas, WorkflowLayout? layout) = LoadTemplate(contents);
        (_, List<string> warnings) = await TemplateEngine.ValidateAsync(template, prompts, [.. schemas.Keys]);
        return new TemplateDetail
        {
            Manifest = contents.Manifest,
            Template = template,
            Layout = layout,
            Parameters = template.Parameters,
            Requires = TemplateEngine.Requirements(template, [.. prompts.Keys]),
            Schemas = [.. schemas.Keys.Order(StringComparer.Ordinal)],
            Prompts = [.. prompts.Keys.Order(StringComparer.Ordinal)],
            Sha256 = HashOf(contents, template),
            Warnings = warnings
        };
    }

    private (TemplateDocument Template, Dictionary<string, string> Prompts, Dictionary<string, string> Schemas, WorkflowLayout? Layout) LoadTemplate(PackageContents contents)
    {
        string yaml = contents.TryGetText(PackageFormat.TemplateEntry) ?? throw new InvalidPackageException("missing-entry", "The package has no template.yaml.", PackageFormat.TemplateEntry);
        TemplateDocument template;
        try
        {
            template = _reader.ReadTemplate(yaml).Template;
        }
        catch (WorkflowYamlException ex)
        {
            WorkflowError first = ex.Errors[0];
            throw new InvalidPackageException("invalid-template", $"template.yaml cannot be read{(first.Line is { } line ? $" (line {line})" : string.Empty)}: {first.Message}", PackageFormat.TemplateEntry);
        }

        Dictionary<string, string> prompts = contents.PromptNames.ToDictionary(n => n, n => contents.TryGetText($"{PackageFormat.PromptsFolder}/{n}.md")!, StringComparer.Ordinal);
        Dictionary<string, string> schemas = contents.SchemaNames.ToDictionary(n => n, n => contents.TryGetText($"{PackageFormat.SchemasFolder}/{n}.json")!, StringComparer.Ordinal);
        WorkflowLayout? layout = null;
        if (contents.TryGetText(PackageFormat.LayoutEntry) is { } layoutJson)
        {
            try
            {
                layout = WorkflowJson.Deserialize<WorkflowLayout>(layoutJson);
            }
            catch (JsonException)
            {
                // Layout is cosmetic.
            }
        }

        return (template, prompts, schemas, layout);
    }

    /// <summary>The content hash of a template (see <see cref="TemplateEngine.ContentHash"/>): the name is left out, the YAML is the canonical emission.</summary>
    private static string HashOf(PackageContents contents, TemplateDocument template)
    {
        TemplateDocument unnamed = new() { Name = string.Empty, Description = template.Description, Parameters = template.Parameters, Steps = template.Steps };
        return TemplateEngine.ContentHash(contents, YamlEmitter.EmitTemplate(unnamed));
    }

    private void CheckTemplateContents(PackageContents contents)
    {
        (TemplateDocument template, Dictionary<string, string> prompts, Dictionary<string, string> schemas, _) = LoadTemplate(contents);
        (List<string> errors, _) = TemplateEngine.ValidateAsync(template, prompts, [.. schemas.Keys]).GetAwaiter().GetResult();
        if (errors.Count > 0)
        {
            throw new InvalidPackageException("invalid-template", "template.yaml is not a valid template: " + string.Join(" ", errors), PackageFormat.TemplateEntry);
        }
    }

    private static PackageManifest? TryReadManifest(string path)
    {
        try
        {
            return PackageArchive.Read(path).Manifest;
        }
        catch (InvalidPackageException)
        {
            return null;
        }
    }

    // ── Templates: writing ───────────────────────────────────────────────────

    /// <summary>Creates a template from its content (an import by hand, a test, an editor that starts from nothing).</summary>
    /// <exception cref="InvalidTemplateException">The template breaks §7.1; nothing was written.</exception>
    /// <exception cref="LibraryNameConflictException">The name is taken.</exception>
    public Task<LibraryItemSummary> CreateTemplateAsync(string name, TemplateContent content)
        => WriteTemplateAsync(name, content, create: true, overwrite: false, null);

    /// <summary>
    /// Replaces the description, parameters, steps and layout of a template, and its schemas and prompts when
    /// <see cref="TemplateContent.Schemas"/> / <see cref="TemplateContent.Prompts"/> are sent; a resource kind that is not sent keeps what
    /// the template had (<c>PUT /library/templates/{n}</c>, RF-24 and RF-25; <c>GET</c> returns only the names of the resources, so an
    /// editor that cannot show them must not lose them). The manifest keeps its id and creation date.
    /// </summary>
    /// <exception cref="LibraryItemNotFoundException">No such template.</exception>
    /// <exception cref="InvalidTemplateException">The template breaks §7.1; nothing was written.</exception>
    public Task<LibraryItemSummary> SaveTemplateAsync(string name, TemplateContent content)
        => WriteTemplateAsync(name, content, create: false, overwrite: true, null);

    private async Task<LibraryItemSummary> WriteTemplateAsync(string name, TemplateContent content, bool create, bool overwrite, PackageManifest? manifestOverride)
    {
        ArgumentNullException.ThrowIfNull(content);
        WorkspaceStore.ValidateName(name);

        // A kind of resource that was not sent is kept (when replacing) or empty (when creating).
        Dictionary<string, string> schemaTexts = content.Schemas ?? [];
        Dictionary<string, string> promptTexts = content.Prompts ?? [];
        if (!create && (content.Schemas == null || content.Prompts == null))
        {
            PackageContents existing;
            lock (_gate)
            {
                existing = ReadContents(LibraryKind.Template, name);
            }

            (_, Dictionary<string, string> keptPrompts, Dictionary<string, string> keptSchemas, _) = LoadTemplate(existing);
            schemaTexts = content.Schemas ?? keptSchemas;
            promptTexts = content.Prompts ?? keptPrompts;
        }

        foreach (string schema in schemaTexts.Keys)
        {
            WorkspaceStore.ValidateName(schema);
        }

        foreach (string prompt in promptTexts.Keys)
        {
            WorkspaceStore.ValidateName(prompt);
        }

        TemplateDocument template = new()
        {
            Name = name,
            Description = string.IsNullOrWhiteSpace(content.Description) ? null : content.Description,
            Parameters = content.Parameters is { Count: > 0 } ? content.Parameters : null,
            Steps = content.Steps
        };
        (List<string> errors, _) = await TemplateEngine.ValidateAsync(template, promptTexts, [.. schemaTexts.Keys]);
        foreach ((string schemaName, string json) in schemaTexts)
        {
            try
            {
                if (JsonNode.Parse(json) is not JsonObject)
                {
                    errors.Add($"El schema '{schemaName}' debe ser un objeto JSON.");
                }
                else
                {
                    _ = await JsonSchema.FromJsonAsync(json);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                errors.Add($"El schema '{schemaName}' no es un JSON Schema válido.");
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidTemplateException(errors);
        }

        lock (_gate)
        {
            string path = PathOf(LibraryKind.Template, name);
            bool exists = File.Exists(path);
            if (create && exists)
            {
                throw new LibraryNameConflictException(LibraryKind.Template, name);
            }

            if (!create && !exists)
            {
                throw new LibraryItemNotFoundException(LibraryKind.Template, name);
            }

            PackageManifest manifest;
            if (exists && overwrite)
            {
                manifest = ReadContents(LibraryKind.Template, name).Manifest.Clone();
                manifest.Description = template.Description;
                manifest.UpdatedAt = PackageManifest.Now();
            }
            else
            {
                manifest = manifestOverride ?? PackageManifest.Create(name, PackageFormat.KindTemplate, template.Description);
            }

            PackageContents contents = new(manifest);
            contents.SetText(PackageFormat.TemplateEntry, YamlEmitter.EmitTemplate(template));
            if (content.Layout != null)
            {
                contents.SetText(PackageFormat.LayoutEntry, WorkflowJson.Serialize(content.Layout, indented: true));
            }

            foreach ((string schemaName, string json) in schemaTexts)
            {
                contents.SetText($"{PackageFormat.SchemasFolder}/{schemaName}.json", json);
            }

            foreach ((string promptName, string text) in promptTexts)
            {
                contents.SetText($"{PackageFormat.PromptsFolder}/{promptName}.md", text);
            }

            PackageArchive.WriteFile(path, contents, _reader);
            return Summarize(LibraryKind.Template, path);
        }
    }

    // ── Templates: save a selection (§7.6) ───────────────────────────────────

    [GeneratedRegex("""context\.(?:set|get)\(\s*(["'])([^"'\\\r\n]+)\1""")]
    private static partial Regex ContextKeyCall();

    /// <summary>
    /// What the dialog «Guardar como plantilla» shows (§7.6): the selection resolved (one step with its subtree, or consecutive
    /// siblings of one list), the schemas and prompts it would carry, and the candidates to turn into parameters: <c>profileName</c>
    /// (ticked), prompt names that are files of the package, <c>maxIterations</c> and the literal keys of <c>context.set("…")</c> /
    /// <c>context.get("…")</c> found by regular expression in the <c>script</c>s (approximate: a computed key is not found).
    /// </summary>
    /// <param name="session">The open package.</param>
    /// <param name="stepIds">The selected ids.</param>
    /// <param name="document">The document as edited (it may have unsaved steps); by default the working copy's <c>workflow.yaml</c>.</param>
    /// <exception cref="InvalidTemplateSelectionException">A step does not exist, or several are not consecutive siblings of one list.</exception>
    public TemplateSelectionInfo SuggestTemplateParameters(PackageSession session, IReadOnlyList<string> stepIds, WorkflowDocument? document = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        WorkflowDocument doc = document ?? ReadWorkingDocument(session);
        List<StepNode> chosen = ResolveSelection(doc, stepIds);
        IReadOnlyList<string> packagePrompts = session.Workspace.ListPrompts();
        List<ParameterCandidate> candidates = Candidates(chosen, packagePrompts);
        (List<string> schemas, List<string> prompts, List<string> warnings) = CarriedResources(chosen, session.Workspace);
        if (chosen.SelectMany(s => s.SelfAndDescendants()).Any(s => s.DependsOn is { Count: > 0 }))
        {
            warnings.Add("Algún step usa dependsOn: la plantilla lo omite (el orden es el de la lista).");
        }

        return new TemplateSelectionInfo { StepIds = [.. chosen.Select(s => s.Id)], Candidates = candidates, Schemas = schemas, Prompts = prompts, Warnings = warnings };
    }

    /// <summary>
    /// Saves a selection of steps as <c>library/templates/&lt;name&gt;.zip</c> (RF-23): the steps (copied, <c>dependsOn</c> dropped,
    /// literal <c>${{</c> escaped), the schemas and prompts they reference (copied), a <c>layout.json</c> with their positions relative to
    /// the top-left one, and the parameters the user chose: each chosen candidate is replaced by <c>${{ params.name }}</c> and
    /// declared in <c>parameters</c> with its current value as <c>default</c> (so inserting with no values reproduces the original).
    /// </summary>
    /// <exception cref="InvalidTemplateSelectionException">The selection is not valid (see <see cref="SuggestTemplateParameters"/>).</exception>
    /// <exception cref="InvalidTemplateException">A chosen key is not a candidate, a name is not valid or repeated, or the result breaks §7.1.</exception>
    /// <exception cref="LibraryNameConflictException">The name is taken and <see cref="CreateTemplateRequest.Overwrite"/> is false.</exception>
    public async Task<LibraryItemSummary> CreateTemplateFromSelectionAsync(PackageSession session, CreateTemplateRequest request)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        WorkspaceStore.ValidateName(request.Name);
        WorkflowDocument doc = request.Document ?? ReadWorkingDocument(session);
        List<StepNode> chosen = ResolveSelection(doc, request.StepIds);
        List<ParameterCandidate> candidates = Candidates(chosen, session.Workspace.ListPrompts());
        Dictionary<string, ParameterCandidate> byKey = candidates.ToDictionary(c => c.Key, StringComparer.Ordinal);

        List<string> errors = [];
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (TemplateParameterChoice choice in request.Parameters)
        {
            if (!byKey.ContainsKey(choice.Key))
            {
                errors.Add($"'{choice.Key}' no es un candidato a parámetro de la selección.");
            }

            if (!TemplateEngine.IsParameterName(choice.Name))
            {
                errors.Add($"El nombre de parámetro '{choice.Name}' no es válido: letras, dígitos y '_' (sin empezar por dígito), y no puede ser id, type ni steps.");
            }
            else if (!names.Add(choice.Name))
            {
                errors.Add($"El parámetro '{choice.Name}' está repetido.");
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidTemplateException(errors);
        }

        List<StepNode> steps = [.. chosen.Select(TemplateEngine.Clone)];
        foreach (StepNode node in steps.SelectMany(s => s.SelfAndDescendants()))
        {
            node.DependsOn = null;
        }

        steps.ForEach(EscapeStep);
        Dictionary<string, StepNode> byId = steps.SelectMany(s => s.SelfAndDescendants()).ToDictionary(s => s.Id, StringComparer.Ordinal);

        JsonObject properties = [];
        JsonArray required = [];
        foreach (TemplateParameterChoice choice in request.Parameters)
        {
            ParameterCandidate candidate = byKey[choice.Key];
            string token = "${{ params." + choice.Name + " }}";
            JsonObject definition = [];
            switch (candidate.Kind)
            {
                case "profile":
                case "prompt":
                    byId[candidate.StepId!].Properties[candidate.Property!] = token;
                    definition["type"] = "string";
                    definition["default"] = candidate.Value.DeepClone();
                    definition["x-editor"] = candidate.Kind;
                    break;
                case "maxIterations":
                    byId[candidate.StepId!].Properties[candidate.Property!] = token;
                    definition["type"] = "integer";
                    definition["default"] = candidate.Value.DeepClone();
                    definition["minimum"] = 1;
                    break;
                default:
                    foreach (StepNode node in byId.Values.Where(n => TemplateEngine.StringProperty(n, "script") != null))
                    {
                        string script = TemplateEngine.StringProperty(node, "script")!;
                        string replaced = ContextKeyCall().Replace(script, m => m.Groups[2].Value == candidate.Value.GetValue<string>()
                            ? m.Value.Replace(m.Groups[1].Value + m.Groups[2].Value + m.Groups[1].Value, m.Groups[1].Value + token + m.Groups[1].Value, StringComparison.Ordinal)
                            : m.Value);
                        node.Properties["script"] = replaced;
                    }

                    definition["type"] = "string";
                    definition["default"] = candidate.Value.DeepClone();
                    break;
            }

            definition["description"] = choice.Description ?? DefaultDescription(candidate);
            properties[choice.Name] = definition;
        }

        JsonObject? parameters = properties.Count == 0 ? null : new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
            ["additionalProperties"] = false
        };

        (List<string> schemaNames, List<string> promptNames, _) = CarriedResources(chosen, session.Workspace);
        Dictionary<string, string> carriedSchemas = [];
        foreach (string schema in schemaNames)
        {
            carriedSchemas[schema] = session.Workspace.ReadSchema(schema);
        }

        Dictionary<string, string> carriedPrompts = [];
        foreach (string prompt in promptNames)
        {
            carriedPrompts[prompt] = TemplateEngine.Escape(session.Workspace.ReadPrompt(prompt));
        }

        TemplateContent content = new() { Description = request.Description, Parameters = parameters, Steps = steps, Schemas = carriedSchemas, Prompts = carriedPrompts };
        content.Layout = RelativeLayout(session.Workspace.ReadLayout(), steps);
        return await WriteTemplateAsync(request.Name, content, create: !request.Overwrite, overwrite: request.Overwrite, null);
    }

    private static string DefaultDescription(ParameterCandidate candidate) => candidate.Kind switch
    {
        "profile" => $"Perfil LLM del step '{candidate.StepId}'",
        "prompt" => $"Nombre del prompt ({candidate.Property}) del step '{candidate.StepId}'",
        "maxIterations" => $"Máximo de iteraciones del step '{candidate.StepId}'",
        _ => $"Clave de context.set/get: «{candidate.Value}»"
    };

    private WorkflowDocument ReadWorkingDocument(PackageSession session)
    {
        try
        {
            return _reader.Read(session.Workspace.ReadWorkflow()).Document;
        }
        catch (Exception ex) when (ex is WorkflowYamlException or FileNotFoundException)
        {
            throw new InvalidTemplateSelectionException("No se puede leer el workflow del paquete para elegir los steps.");
        }
    }

    /// <summary>The steps of the selection: a single one (the subtree comes with it) or consecutive siblings of one list, in document order.</summary>
    private static List<StepNode> ResolveSelection(WorkflowDocument document, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0)
        {
            throw new InvalidTemplateSelectionException("No hay ningún step seleccionado.");
        }

        Dictionary<string, (List<StepNode> List, int Index)> where = new(StringComparer.Ordinal);
        void Walk(List<StepNode> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                where.TryAdd(list[i].Id, (list, i));
                foreach (StepContainer container in list[i].Containers?.Values ?? Enumerable.Empty<StepContainer>())
                {
                    if (container.Steps != null)
                    {
                        Walk(container.Steps);
                    }
                    else
                    {
                        foreach (List<StepNode> branch in container.Map!.Values)
                        {
                            Walk(branch);
                        }
                    }
                }
            }
        }

        Walk(document.Steps);
        List<string> distinct = [.. ids.Distinct(StringComparer.Ordinal)];
        foreach (string id in distinct)
        {
            if (!where.ContainsKey(id))
            {
                throw new InvalidTemplateSelectionException($"El step '{id}' no existe en el documento.");
            }
        }

        if (distinct.Count == 1)
        {
            (List<StepNode> list, int index) = where[distinct[0]];
            return [list[index]];
        }

        List<StepNode> first = where[distinct[0]].List;
        if (distinct.Any(id => !ReferenceEquals(where[id].List, first)))
        {
            throw new InvalidTemplateSelectionException("Los steps elegidos tienen que ser hermanos de una misma lista.");
        }

        List<int> indexes = [.. distinct.Select(id => where[id].Index).Order()];
        if (indexes[^1] - indexes[0] + 1 != indexes.Count)
        {
            throw new InvalidTemplateSelectionException("Los steps elegidos tienen que ser consecutivos (sin steps en medio que no estén elegidos).");
        }

        return [.. indexes.Select(i => first[i])];
    }

    private static List<ParameterCandidate> Candidates(IReadOnlyList<StepNode> chosen, IReadOnlyCollection<string> packagePrompts)
    {
        List<ParameterCandidate> candidates = [];
        HashSet<string> used = new(StringComparer.Ordinal);
        string Unique(string name)
        {
            string candidate = name;
            for (int n = 2; !used.Add(candidate); n++)
            {
                candidate = name + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return candidate;
        }

        HashSet<string> contextKeys = new(StringComparer.Ordinal);
        List<(string Key, string Value)> contextCandidates = [];
        foreach (StepNode step in chosen.SelectMany(s => s.SelfAndDescendants()))
        {
            if (TemplateEngine.StringProperty(step, "profileName") is { Length: > 0 } profile && !profile.Contains("${{", StringComparison.Ordinal))
            {
                candidates.Add(new ParameterCandidate
                {
                    Key = $"profileName:{step.Id}", Kind = "profile", StepId = step.Id, Property = "profileName", Value = JsonValue.Create(profile)!,
                    SuggestedName = Unique("perfil"), Selected = true
                });
            }

            foreach ((string property, string suggestion) in new[] { ("systemPrompt", "promptSistema"), ("userPrompt", "promptUsuario") })
            {
                if (TemplateEngine.StringProperty(step, property) is { } prompt && packagePrompts.Contains(prompt.Trim(), StringComparer.Ordinal))
                {
                    candidates.Add(new ParameterCandidate
                    {
                        Key = $"prompt:{step.Id}:{property}", Kind = "prompt", StepId = step.Id, Property = property, Value = JsonValue.Create(prompt.Trim())!,
                        SuggestedName = Unique(suggestion)
                    });
                }
            }

            if (step.Properties["maxIterations"] is JsonValue iterations && iterations.GetValueKind() == JsonValueKind.Number)
            {
                candidates.Add(new ParameterCandidate
                {
                    Key = $"maxIterations:{step.Id}", Kind = "maxIterations", StepId = step.Id, Property = "maxIterations", Value = iterations.DeepClone(),
                    SuggestedName = Unique("maxIterations")
                });
            }

            if (TemplateEngine.StringProperty(step, "script") is { } script)
            {
                foreach (Match match in ContextKeyCall().Matches(script))
                {
                    string key = match.Groups[2].Value;
                    if (contextKeys.Add(key))
                    {
                        contextCandidates.Add(($"contextKey:{key}", key));
                    }
                }
            }
        }

        foreach ((string key, string value) in contextCandidates)
        {
            candidates.Add(new ParameterCandidate
            {
                Key = key, Kind = "contextKey", Value = JsonValue.Create(value)!, SuggestedName = Unique(ContextParameterName(value))
            });
        }

        return candidates;
    }

    private static string ContextParameterName(string key)
    {
        string clean = Regex.Replace(key, "[^A-Za-z0-9_]", "_");
        string name = "clave" + (clean.Length > 0 ? char.ToUpperInvariant(clean[0]) + clean[1..] : string.Empty);
        return TemplateEngine.IsParameterName(name) ? name : "claveContexto";
    }

    /// <summary>Schemas and prompts referenced by the steps that the package has (and the template will carry), plus what is missing.</summary>
    private static (List<string> Schemas, List<string> Prompts, List<string> Warnings) CarriedResources(IEnumerable<StepNode> chosen, WorkspaceStore workspace)
    {
        List<string> schemas = [];
        List<string> prompts = [];
        List<string> warnings = [];
        IReadOnlyList<string> packageSchemas = workspace.ListSchemas();
        IReadOnlyList<string> packagePrompts = workspace.ListPrompts();
        foreach (StepNode step in chosen.SelectMany(s => s.SelfAndDescendants()))
        {
            foreach (string? schema in new[] { step.InputSchema, step.OutputSchema })
            {
                if (schema == null || schemas.Contains(schema, StringComparer.Ordinal))
                {
                    continue;
                }

                if (packageSchemas.Contains(schema, StringComparer.OrdinalIgnoreCase))
                {
                    schemas.Add(packageSchemas.First(s => string.Equals(s, schema, StringComparison.OrdinalIgnoreCase)));
                }
                else
                {
                    warnings.Add($"El schema '{schema}' del step '{step.Id}' no existe en el paquete: la plantilla no lo llevará.");
                }
            }

            foreach (string key in new[] { "systemPrompt", "userPrompt" })
            {
                if (TemplateEngine.StringProperty(step, key) is { } value && packagePrompts.Contains(value.Trim(), StringComparer.Ordinal) && !prompts.Contains(value.Trim(), StringComparer.Ordinal))
                {
                    prompts.Add(value.Trim());
                }
            }
        }

        return (schemas, prompts, warnings);
    }

    private static WorkflowLayout? RelativeLayout(WorkflowLayout? layout, IEnumerable<StepNode> steps)
    {
        if (layout == null)
        {
            return null;
        }

        HashSet<string> ids = [.. steps.SelectMany(s => s.SelfAndDescendants()).Select(s => s.Id)];
        List<KeyValuePair<string, LayoutPoint>> kept = [.. layout.Positions.Where(p => ids.Contains(p.Key))];
        List<string> collapsed = [.. layout.Collapsed.Where(ids.Contains)];
        // The canvas lays boxes out by itself (positions are legacy and may be empty): direction and folds are what a template keeps.
        if (kept.Count == 0 && collapsed.Count == 0 && layout.Direction == null)
        {
            return null;
        }

        double minX = kept.Count == 0 ? 0 : kept.Min(p => p.Value.X);
        double minY = kept.Count == 0 ? 0 : kept.Min(p => p.Value.Y);
        return new WorkflowLayout
        {
            Positions = kept.ToDictionary(p => p.Key, p => new LayoutPoint(p.Value.X - minX, p.Value.Y - minY), StringComparer.Ordinal),
            Collapsed = collapsed,
            Direction = layout.Direction
        };
    }

    private static void EscapeStep(StepNode step)
    {
        static JsonNode? EscapeNode(JsonNode? node)
        {
            switch (node)
            {
                case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                    return JsonValue.Create(TemplateEngine.Escape(value.GetValue<string>()));
                case JsonObject obj:
                    JsonObject copy = [];
                    foreach ((string key, JsonNode? child) in obj)
                    {
                        copy[TemplateEngine.Escape(key)] = EscapeNode(child);
                    }

                    return copy;
                case JsonArray array:
                    return new JsonArray([.. array.Select(EscapeNode)]);
                default:
                    return node?.DeepClone();
            }
        }

        JsonObject properties = [];
        foreach ((string key, JsonNode? value) in step.Properties)
        {
            properties[key] = EscapeNode(value);
        }

        step.Properties = properties;
        step.InputSchema = step.InputSchema == null ? null : TemplateEngine.Escape(step.InputSchema);
        step.OutputSchema = step.OutputSchema == null ? null : TemplateEngine.Escape(step.OutputSchema);
        if (step.Containers != null)
        {
            foreach ((_, StepContainer container) in step.Containers)
            {
                if (container.Steps != null)
                {
                    container.Steps.ForEach(EscapeStep);
                }
                else
                {
                    foreach (List<StepNode> branch in container.Map!.Values)
                    {
                        branch.ForEach(EscapeStep);
                    }
                }
            }

            // Map keys: rebuild the maps with escaped keys.
            OrderedDictionary<string, StepContainer> containers = [];
            foreach ((string key, StepContainer container) in step.Containers)
            {
                if (container.Map == null)
                {
                    containers[key] = container;
                    continue;
                }

                OrderedDictionary<string, List<StepNode>> map = [];
                foreach ((string name, List<StepNode> branch) in container.Map)
                {
                    map[TemplateEngine.Escape(name)] = branch;
                }

                containers[key] = StepContainer.FromMap(map);
            }

            step.Containers = containers;
        }
    }

    // ── Templates: insertion (§7.3-§7.5, §7.7) ───────────────────────────────

    /// <summary>
    /// Inserts a template into an open package (RF-21, RF-22), by copy: validates the values against the template's <c>parameters</c>,
    /// substitutes <c>${{ params.x }}</c> in the steps and in the prompts (a value that is exactly one reference keeps its JSON type; an
    /// optional parameter without value or default removes the property), remaps ids (<c>prefix_id</c>, then <c>_2</c>, <c>_3</c>… against
    /// the ids already in the document), copies or reuses the schemas and prompts the steps name (same name and same content: reused;
    /// same name, other content: the first free <c>name_2</c>, <c>name_3</c>… with the same content, or a new one; references are
    /// rewritten), writes them and an entry in <c>manifest.templates</c> to the working copy, and returns the steps for the frontend to
    /// put in the document (one undo step there). Nothing in the result refers to the template.
    /// </summary>
    /// <param name="templateName">The library template.</param>
    /// <param name="target">The open package.</param>
    /// <param name="request">Values, prefix, ids already in use, position.</param>
    /// <param name="availableTools">The tools the package offers (from <c>ToolCatalog</c>); when given, tools the template names that are not among them produce a warning.</param>
    /// <exception cref="LibraryItemNotFoundException">No such template.</exception>
    /// <exception cref="TemplateParameterException">The values do not fit the parameters (422, <c>invalid_parameters</c>); nothing was written.</exception>
    /// <exception cref="ArgumentException">The prefix is not valid.</exception>
    /// <exception cref="PackageReadOnlyException">The package is open read-only.</exception>
    public async Task<InstantiateResult> InstantiateAsync(
        string templateName, PackageSession target, InstantiateRequest request, IReadOnlyCollection<string>? availableTools = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(request);
        target.Workspace.EnsureWritable();
        if (!string.IsNullOrEmpty(request.Prefix) && !TemplateEngine.IsPrefix(request.Prefix))
        {
            throw new ArgumentException("El prefijo de instancia solo admite letras, dígitos, '_', '-' y '.', y no puede empezar por un dígito.", nameof(request));
        }

        PackageContents contents;
        lock (_gate)
        {
            contents = ReadContents(LibraryKind.Template, templateName);
        }

        (TemplateDocument template, Dictionary<string, string> prompts, Dictionary<string, string> schemas, WorkflowLayout? layout) = LoadTemplate(contents);
        (List<string> templateErrors, _) = await TemplateEngine.ValidateAsync(template, prompts, [.. schemas.Keys]);
        if (templateErrors.Count > 0)
        {
            throw new InvalidTemplateException(templateErrors);
        }

        (Dictionary<string, JsonNode?> values, HashSet<string> absent) = await TemplateEngine.ResolveParametersAsync(template, request.Params);
        List<string> warnings = [];
        TemplateEngine.Substituter substitute = new(values, absent, warnings);

        List<StepNode> steps = [.. template.Steps.Select(TemplateEngine.Clone)];
        steps.ForEach(substitute.Step);
        Dictionary<string, string> promptTexts = prompts.ToDictionary(p => p.Key, p => substitute.Text(p.Value), StringComparer.Ordinal);

        // Ids.
        HashSet<string> taken = new(request.ExistingIds ?? [], StringComparer.Ordinal);
        foreach (string id in WorkingDocumentIds(target))
        {
            taken.Add(id);
        }

        Dictionary<string, string> idMap = TemplateEngine.RemapIds(steps, request.Prefix, taken);

        // Resources.
        Dictionary<string, string> packageSchemas = target.Workspace.ListSchemas().ToDictionary(n => n, n => target.Workspace.ReadSchema(n), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> packagePrompts = target.Workspace.ListPrompts().ToDictionary(n => n, n => target.Workspace.ReadPrompt(n), StringComparer.Ordinal);

        Dictionary<string, string> schemaNames = new(StringComparer.Ordinal);
        Dictionary<string, string> promptNames = new(StringComparer.Ordinal);
        List<string> writtenSchemas = [];
        List<string> writtenPrompts = [];
        List<string> reused = [];
        Dictionary<string, string> renamed = new(StringComparer.Ordinal);
        List<(string Name, string Json)> schemaWrites = [];
        List<(string Name, string Text)> promptWrites = [];

        string ResolveSchema(string name)
        {
            if (schemaNames.TryGetValue(name, out string? done))
            {
                return done;
            }

            if (!schemas.TryGetValue(name, out string? json))
            {
                return name; // The package is expected to have it.
            }

            JsonNode? wanted = JsonNode.Parse(json);
            string final = name;
            for (int n = 2; ; n++)
            {
                bool inPackage = packageSchemas.TryGetValue(final, out string? existing);
                (string? pendingName, string? pendingJson) = schemaWrites.FirstOrDefault(w => string.Equals(w.Name, final, StringComparison.OrdinalIgnoreCase));
                string? current = existing ?? (pendingName != null ? pendingJson : null);
                if (current == null)
                {
                    schemaWrites.Add((final, json));
                    writtenSchemas.Add(final);
                    break;
                }

                if (JsonNode.DeepEquals(JsonNode.Parse(current), wanted))
                {
                    if (inPackage)
                    {
                        reused.Add($"schemas/{final}");
                    }

                    break;
                }

                final = name + "_" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (final != name)
            {
                renamed[$"schemas/{name}"] = final;
            }

            schemaNames[name] = final;
            return final;
        }

        string ResolvePrompt(string name)
        {
            if (promptNames.TryGetValue(name, out string? done))
            {
                return done;
            }

            string text = promptTexts[name];
            string final = name;
            for (int n = 2; ; n++)
            {
                bool inPackage = packagePrompts.TryGetValue(final, out string? existing);
                (string? pendingName, string? pendingText) = promptWrites.FirstOrDefault(w => w.Name == final);
                string? current = existing ?? (pendingName != null ? pendingText : null);
                if (current == null)
                {
                    promptWrites.Add((final, text));
                    writtenPrompts.Add(final);
                    break;
                }

                if (current == text)
                {
                    if (inPackage)
                    {
                        reused.Add($"prompts/{final}");
                    }

                    break;
                }

                final = name + "_" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (final != name)
            {
                renamed[$"prompts/{name}"] = final;
            }

            promptNames[name] = final;
            return final;
        }

        HashSet<string> profileNames = [.. ConfigStore.ProfileNames(target.Config.ReadRaw())];
        foreach (StepNode step in steps.SelectMany(s => s.SelfAndDescendants()))
        {
            if (step.InputSchema != null)
            {
                step.InputSchema = ResolveSchema(step.InputSchema);
            }

            if (step.OutputSchema != null)
            {
                step.OutputSchema = ResolveSchema(step.OutputSchema);
            }

            foreach (string key in new[] { "systemPrompt", "userPrompt" })
            {
                if (TemplateEngine.StringProperty(step, key) is { } value && promptTexts.ContainsKey(value.Trim()))
                {
                    step.Properties[key] = ResolvePrompt(value.Trim());
                }
            }

            // Warnings (§7.3, §7.5): never block.
            if (_catalog.Find(step.Type) == null)
            {
                warnings.Add($"El step '{step.Id}' es de tipo '{step.Type}', que este diseñador no conoce.");
            }

            if (TemplateEngine.StringProperty(step, "profileName") is { Length: > 0 } profile && !profileNames.Contains(profile, StringComparer.OrdinalIgnoreCase))
            {
                string available = profileNames.Count > 0 ? string.Join(", ", profileNames) : "(ninguno configurado)";
                warnings.Add($"El perfil '{profile}' del step '{step.Id}' no existe en la configuración del paquete. Perfiles disponibles: {available}.");
            }

            if (availableTools != null && step.Properties["tools"] is JsonArray tools)
            {
                foreach (string tool in tools.OfType<JsonValue>().Select(t => t.TryGetValue(out string? n) ? n : null).OfType<string>())
                {
                    if (!availableTools.Contains(tool, StringComparer.OrdinalIgnoreCase))
                    {
                        warnings.Add($"La tool '{tool}' del step '{step.Id}' no está disponible en el paquete. Disponibles: {(availableTools.Count > 0 ? string.Join(", ", availableTools.Order(StringComparer.OrdinalIgnoreCase)) : "(ninguna)")}.");
                    }
                }
            }
        }

        foreach (StepNode step in steps.SelectMany(s => s.SelfAndDescendants()))
        {
            foreach (string? schema in new[] { step.InputSchema, step.OutputSchema })
            {
                if (schema != null && !packageSchemas.ContainsKey(schema) && !schemaWrites.Any(w => string.Equals(w.Name, schema, StringComparison.OrdinalIgnoreCase)))
                {
                    warnings.Add($"El schema '{schema}' del step '{step.Id}' no existe en el paquete ni en la plantilla.");
                }
            }
        }

        // Write (only now that nothing failed): resources, then the origin.
        foreach ((string schemaName, string json) in schemaWrites)
        {
            await target.Workspace.SaveSchemaAsync(schemaName, json);
        }

        foreach ((string promptName, string text) in promptWrites)
        {
            target.Workspace.SavePrompt(promptName, text);
        }

        List<string> stepIds = [.. steps.SelectMany(s => s.SelfAndDescendants()).Select(s => s.Id)];
        JsonObject origin = new()
        {
            ["template"] = templateName,
            ["templateId"] = contents.Manifest.Id,
            ["sha256"] = HashOf(contents, template),
            ["insertedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["stepIds"] = new JsonArray([.. stepIds.Select(i => (JsonNode?)JsonValue.Create(i))])
        };
        _packages.UpdateManifest(target, manifest => (manifest.Templates ??= []).Add(origin));

        return new InstantiateResult
        {
            Steps = steps,
            StepIds = stepIds,
            Layout = MapLayout(layout, idMap, request.X ?? 0, request.Y ?? 0),
            Resources = new InstantiatedResources { Schemas = writtenSchemas, Prompts = writtenPrompts, Reused = reused, Renamed = renamed },
            Warnings = warnings
        };
    }

    private static WorkflowLayout MapLayout(WorkflowLayout? layout, Dictionary<string, string> idMap, double x, double y)
    {
        WorkflowLayout result = new();
        if (layout == null)
        {
            return result;
        }

        List<KeyValuePair<string, LayoutPoint>> kept = [.. layout.Positions.Where(p => idMap.ContainsKey(p.Key))];
        if (kept.Count == 0)
        {
            return result;
        }

        double minX = kept.Min(p => p.Value.X);
        double minY = kept.Min(p => p.Value.Y);
        foreach ((string id, LayoutPoint point) in kept)
        {
            result.Positions[idMap[id]] = new LayoutPoint(point.X - minX + x, point.Y - minY + y);
        }

        result.Collapsed = [.. layout.Collapsed.Where(idMap.ContainsKey).Select(id => idMap[id])];
        return result;
    }

    private IEnumerable<string> WorkingDocumentIds(PackageSession session)
    {
        try
        {
            return [.. _reader.Read(session.Workspace.ReadWorkflow()).Document.AllSteps().Select(s => s.Id)];
        }
        catch (Exception ex) when (ex is WorkflowYamlException or FileNotFoundException)
        {
            return [];
        }
    }

    // ── Origin of what was inserted (§7.7) ───────────────────────────────────

    /// <summary>
    /// The templates a package says it inserted (<c>manifest.templates</c>), compared with the library by id (then by name): whether
    /// each one is <c>unchanged</c>, <c>changed</c> since the insertion (what the UI shows as «la plantilla ha cambiado desde la inserción»)
    /// or <c>missing</c>. Informative: nothing reads it to run or to propagate anything.
    /// </summary>
    public IReadOnlyList<TemplateOrigin> TemplateOrigins(PackageManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        List<TemplateOrigin> origins = [];
        if (manifest.Templates == null)
        {
            return origins;
        }

        IReadOnlyList<LibraryItemSummary> library = List(LibraryKind.Template);
        foreach (JsonObject entry in manifest.Templates.OfType<JsonObject>())
        {
            string name = EnvironmentJson.GetString(entry, "template") ?? string.Empty;
            string? id = EnvironmentJson.GetString(entry, "templateId");
            string? sha = EnvironmentJson.GetString(entry, "sha256");
            LibraryItemSummary? now = library.FirstOrDefault(i => id != null && i.Id == id && i.Problems.Count == 0)
                ?? library.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase) && i.Problems.Count == 0);
            DateTimeOffset? insertedAt = DateTimeOffset.TryParse(EnvironmentJson.GetString(entry, "insertedAt"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out DateTimeOffset at) ? at : null;
            origins.Add(new TemplateOrigin
            {
                Template = name,
                TemplateId = id,
                Sha256 = sha,
                InsertedAt = insertedAt,
                StepIds = [.. (EnvironmentJson.Get(entry, "stepIds") as JsonArray ?? []).OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : null).OfType<string>()],
                Status = now == null ? "missing" : now.Sha256 == sha ? "unchanged" : "changed"
            });
        }

        return origins;
    }
}
