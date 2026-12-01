using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Packages;

/// <summary>
/// The packages of a workspace (specification §4): <c>&lt;workspace&gt;/workflows/&lt;name&gt;.zip</c>, their index, their
/// edit sessions (working copies in <c>&lt;data&gt;/work/&lt;editId&gt;/</c>) and everything that changes a zip: create, save
/// (with the 409 of a zip modified from outside), save as, import, export, rename, delete.
/// </summary>
/// <remarks>
/// <para>The file name without <c>.zip</c> is the visible name and <c>manifest.id</c> the identity: renaming or moving a
/// zip does not break what points to its id (sessions, suspended runs). An id shared by two files is reported as
/// <c>duplicate-id</c> and refused until <see cref="AssignNewId"/> resolves it.</para>
/// <para>An open package has one <see cref="PackageSession"/> per process (opening twice returns the same one). A lock
/// file (RN-08) makes a second process open it read-only. A session that ends without <see cref="Close"/> (a crash, or
/// disposing the store) leaves its working copy behind; opening the package again offers it
/// (<see cref="OpenResult.Recoverable"/>).</para>
/// </remarks>
public sealed class PackageStore : IDisposable
{
    private const string Extension = ".zip";
    private static readonly TimeSpan StaleRunFolder = TimeSpan.FromHours(24);
    private static readonly TimeSpan StaleOrphan = TimeSpan.FromDays(30);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _instance = Guid.NewGuid().ToString("N");
    private readonly Lock _gate = new();
    private readonly YamlReader _reader;
    private readonly ISecretProtector _protector;
    private readonly MasterKeyProvider? _keys;
    private readonly bool _requireMasterKey;
    private readonly ILogger _logger;
    private readonly Dictionary<string, PackageSession> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IndexEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Opens the store of the workspace of <paramref name="options"/>, creating its folders.</summary>
    public PackageStore(WorkflowDesignerOptions options, YamlReader reader, ISecretProtector protector, ILogger<PackageStore>? logger = null)
        : this(options, reader, protector, null, logger)
    {
    }

    /// <summary>
    /// Opens the store with a master password provider: its packages' configurations seal new secrets as <c>enc:v2:</c>
    /// while it is unlocked, and <see cref="Save"/> reseals them (specification §5). <paramref name="protector"/> is the
    /// user's own protector, kept to read <c>enc:v1:</c> values.
    /// </summary>
    public PackageStore(WorkflowDesignerOptions options, YamlReader reader, ISecretProtector protector, MasterKeyProvider? keys, ILogger<PackageStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _keys = keys;
        _requireMasterKey = options.RequireMasterKeyForNewSecrets;
        _logger = logger ?? NullLogger<PackageStore>.Instance;

        WorkspaceDirectory = Path.GetFullPath(options.Workspace);
        WorkflowsDirectory = Path.Combine(WorkspaceDirectory, "workflows");
        DataDirectory = options.ResolveDataDirectory();
        WorkDirectory = Path.Combine(DataDirectory, "work");
        IndexPath = Path.Combine(DataDirectory, "packages", "index.json");
        Directory.CreateDirectory(WorkflowsDirectory);
        Directory.CreateDirectory(WorkDirectory);

        LoadIndex();
        Sweep();
    }

    /// <summary>The workspace folder.</summary>
    public string WorkspaceDirectory { get; }

    /// <summary>Where the zips are: <c>&lt;workspace&gt;/workflows</c>.</summary>
    public string WorkflowsDirectory { get; }

    /// <summary>The execution data folder (specification §4.5).</summary>
    public string DataDirectory { get; }

    /// <summary>Working copies and run extractions: <c>&lt;data&gt;/work</c>.</summary>
    internal string WorkDirectory { get; }

    /// <summary><c>&lt;data&gt;/packages/index.json</c>.</summary>
    public string IndexPath { get; }

    /// <summary>Test hook: called with the temporary zip of a save once it has been validated and before it replaces the old one.</summary>
    internal Action<string>? AfterTempValidated { get; set; }

    /// <summary>Where a package's relative <c>Storage</c> directories go: <c>&lt;data&gt;/packages/&lt;id&gt;</c>.</summary>
    /// <exception cref="ArgumentException">Not a package id.</exception>
    public string DataDirectoryOf(string packageId)
        => PackageFormat.IsValidId(packageId)
            ? Path.Combine(DataDirectory, "packages", packageId)
            : throw new ArgumentException($"'{packageId}' is not a package id.", nameof(packageId));

    // ── Listing ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Every zip of <c>workflows/</c> (the index is rebuilt: only changed zips are read again): valid ones with their
    /// manifest data, the others with the reason. Sorted by name.
    /// </summary>
    public IReadOnlyList<PackageSummary> List()
    {
        lock (_gate)
        {
            List<Scanned> scanned = Scan();
            HashSet<string> duplicates = [.. scanned.Where(s => s.Entry?.Id != null).GroupBy(s => s.Entry!.Id!).Where(g => g.Count() > 1).Select(g => g.Key)];
            return [.. scanned.Select(s => Summarize(s, duplicates))];
        }
    }

    /// <summary>The summary of one package.</summary>
    /// <exception cref="PackageNotFoundException">No such id.</exception>
    /// <exception cref="DuplicatePackageIdException">Several files share it.</exception>
    public PackageSummary Get(string packageId)
    {
        lock (_gate)
        {
            Scanned item = Find(packageId);
            return Summarize(item, []);
        }
    }

    /// <summary>True when a package with that id exists (and is not ambiguous).</summary>
    public bool Exists(string packageId)
    {
        lock (_gate)
        {
            return Scan().Count(s => s.Entry?.Id == packageId) == 1;
        }
    }

    // ── Create, import, export ───────────────────────────────────────────────

    /// <summary>
    /// Creates <c>workflows/&lt;name&gt;.zip</c>: a manifest with a new id, an empty workflow (<c>name</c> and <c>steps: []</c>)
    /// and <paramref name="config"/> (as stored: secrets already in their stored form) or an empty configuration.
    /// </summary>
    /// <exception cref="InvalidWorkspaceNameException">Invalid name.</exception>
    /// <exception cref="PackageNameConflictException">The file exists.</exception>
    public PackageSummary Create(string name, string? description = null, JsonObject? config = null)
    {
        WorkspaceStore.ValidateName(name);
        lock (_gate)
        {
            string path = PathOf(name);
            if (File.Exists(path))
            {
                throw new PackageNameConflictException(name);
            }

            PackageContents contents = new(PackageManifest.Create(name, PackageFormat.KindWorkflow, description));
            contents.SetText(PackageFormat.WorkflowEntry, YamlEmitter.Emit(new WorkflowDocument { Name = name, Steps = [] }));
            contents.SetText(PackageFormat.ConfigEntry, ConfigStore.Format(config ?? ConfigStore.DefaultConfig()));
            PackageArchive.WriteFile(path, contents, _reader, afterValidated: AfterTempValidated);
            return Summarize(Scan().First(s => s.FileName == name + Extension), []);
        }
    }

    /// <summary>
    /// Imports an uploaded zip as <c>workflows/&lt;name&gt;.zip</c> (RF-03): it is read and validated completely first, so
    /// a zip that breaks RN-01..05 leaves <c>workflows/</c> untouched. When another package already has its id, it gets a
    /// new one.
    /// </summary>
    /// <param name="zip">The zip.</param>
    /// <param name="name">File name to give it; by default the manifest's name.</param>
    /// <exception cref="InvalidPackageException">422: RN-01, 02, 03 or 05, or not a workflow package.</exception>
    /// <exception cref="PackageTooLargeException">413: RN-04.</exception>
    /// <exception cref="InvalidWorkspaceNameException">The name is not valid.</exception>
    /// <exception cref="PackageNameConflictException">A package with that name exists.</exception>
    public PackageSummary Import(Stream zip, string? name = null)
    {
        PackageContents contents = PackageArchive.Read(zip, _reader);
        if (contents.Manifest.Kind != PackageFormat.KindWorkflow)
        {
            throw new InvalidPackageException("wrong-kind", $"The zip is a package of kind '{contents.Manifest.Kind}', not a workflow.", PackageFormat.ManifestEntry);
        }

        string finalName = name ?? contents.Manifest.Name;
        WorkspaceStore.ValidateName(finalName);
        lock (_gate)
        {
            string path = PathOf(finalName);
            if (File.Exists(path))
            {
                throw new PackageNameConflictException(finalName);
            }

            PackageManifest manifest = contents.Manifest.Clone();
            manifest.Name = finalName;
            if (Scan().Any(s => s.Entry?.Id == manifest.Id))
            {
                manifest.Id = PackageFormat.NewId();
            }

            contents.SetManifest(manifest);
            PackageArchive.WriteFile(path, contents, _reader, afterValidated: AfterTempValidated);
            return Summarize(Scan().First(s => s.FileName == finalName + Extension), []);
        }
    }

    /// <summary>The saved zip of a package, to download (RF-03). Unsaved changes of an open session are not in it.</summary>
    /// <exception cref="PackageNotFoundException">No such id.</exception>
    public ExportedPackage Export(string packageId)
    {
        lock (_gate)
        {
            Scanned item = Find(packageId);
            return new ExportedPackage(item.FileName, File.ReadAllBytes(item.Path));
        }
    }

    /// <summary>
    /// The saved zip with its secrets removed (specification §5.6): every literal or encrypted secret of <c>config.json</c> becomes
    /// <c>${WD_&lt;SERVER&gt;_&lt;KEY&gt;}</c> (or empty with <see cref="StripStyle.Empty"/>), the <c>Secrets</c> section is dropped, and the
    /// variables the recipient must define come back in <see cref="ExportedPackage.RequiredVariables"/>. <c>${VAR}</c> references
    /// stay. With <see cref="SecretsExportMode.Keep"/> it is <see cref="Export(string)"/>.
    /// </summary>
    /// <exception cref="PackageNotFoundException">No such id.</exception>
    public ExportedPackage Export(string packageId, SecretsExportMode secrets, StripStyle style = StripStyle.Variables)
    {
        if (secrets == SecretsExportMode.Keep)
        {
            return Export(packageId);
        }

        lock (_gate)
        {
            Scanned item = Find(packageId);
            PackageContents contents = PackageArchive.Read(item.Path, _reader);
            StripResult stripped = PackageSecrets.Strip(contents, style);
            return new ExportedPackage(item.FileName, PackageArchive.Write(contents, _reader), stripped.RequiredVariables, stripped.Blanked);
        }
    }

    /// <summary>
    /// Re-encrypts the saved zip of a package (<c>package rekey</c>): v1 values to v2, or every v2 value from
    /// <see cref="RekeyRequest.OldPassword"/> to <see cref="RekeyRequest.NewPassword"/>. The package must not be open here.
    /// </summary>
    /// <exception cref="PackageNotFoundException">No such id.</exception>
    /// <exception cref="PackageOpenException">The package is open in this process.</exception>
    /// <exception cref="PackageReadOnlyException">Another process holds it.</exception>
    /// <exception cref="WrongMasterKeyException">The old password does not open the package.</exception>
    public RekeyReport Rekey(string packageId, RekeyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            Scanned item = Find(packageId);
            if (_open.ContainsKey(packageId))
            {
                throw new PackageOpenException(packageId);
            }

            using (AcquireOrThrow(item.Path))
            {
                PackageContents contents = PackageArchive.Read(item.Path, _reader);
                RekeyReport report = PackageSecrets.Rekey(contents, request, _protector);
                if (report.Changed)
                {
                    PackageManifest manifest = contents.Manifest.Clone();
                    manifest.UpdatedAt = PackageManifest.Now();
                    contents.SetManifest(manifest);
                    PackageArchive.WriteFile(item.Path, contents, _reader, afterValidated: AfterTempValidated);
                }

                _cache.Remove(item.FileName);
                return report;
            }
        }
    }

    /// <summary>The <c>Secrets.Verifier</c> values of the saved packages (distinct): what an unlock is checked against.</summary>
    public IReadOnlyList<string> KnownVerifiers()
    {
        lock (_gate)
        {
            return [.. Scan().Select(s => s.Entry?.Verifier).OfType<string>().Distinct(StringComparer.Ordinal)];
        }
    }

    /// <summary>True when some saved package holds an encrypted secret (<c>enc:</c>).</summary>
    public bool HasEncryptedSecrets()
    {
        lock (_gate)
        {
            return Scan().Any(s => s.Entry is { HasSecrets: true });
        }
    }

    // ── Open, save, close ────────────────────────────────────────────────────

    /// <summary>The open session of a package, or null.</summary>
    public PackageSession? GetOpen(string packageId)
    {
        lock (_gate)
        {
            return _open.GetValueOrDefault(packageId);
        }
    }

    /// <summary>The open session of a package.</summary>
    /// <exception cref="PackageNotOpenException">It is not open.</exception>
    public PackageSession RequireOpen(string packageId) => GetOpen(packageId) ?? throw new PackageNotOpenException(packageId);

    /// <summary>The open session with that edit id, or null.</summary>
    public PackageSession? GetByEditId(string editId)
    {
        lock (_gate)
        {
            return _open.Values.FirstOrDefault(s => s.EditId == editId);
        }
    }

    /// <summary>The open sessions.</summary>
    public IReadOnlyList<PackageSession> OpenSessions()
    {
        lock (_gate)
        {
            return [.. _open.Values];
        }
    }

    /// <summary>
    /// Opens a package for editing: validates the zip (RN-01..05), takes its lock (RN-08; held by another process = read-only
    /// session) and extracts it to a working copy. Opening an open package returns its session.
    /// </summary>
    /// <param name="packageId">The package id.</param>
    /// <param name="recovery">What to do when a previous session of this package left unsaved changes (same zip as
    /// origin): <see cref="RecoveryChoice.Ask"/> returns <see cref="OpenResult.Recoverable"/> without opening.</param>
    /// <exception cref="PackageNotFoundException">No such id.</exception>
    /// <exception cref="DuplicatePackageIdException">The id is shared.</exception>
    /// <exception cref="InvalidPackageException">The zip is no longer valid.</exception>
    public OpenResult Open(string packageId, RecoveryChoice recovery = RecoveryChoice.Ask)
    {
        lock (_gate)
        {
            if (_open.TryGetValue(packageId, out PackageSession? existing))
            {
                return new OpenResult { Session = existing };
            }

            Scanned item = Find(packageId);
            byte[] bytes = File.ReadAllBytes(item.Path);
            string sha = PackageArchive.Sha256Of(bytes);
            PackageContents contents = PackageArchive.Read(bytes, _reader);
            DateTimeOffset savedAt = File.GetLastWriteTimeUtc(item.Path);

            PackageLock? fileLock = PackageLock.TryAcquire(item.Path, _instance, out PackageLockInfo? holder);
            bool readOnly = fileLock == null;
            string name = item.FileName[..^Extension.Length];

            string editId = Guid.NewGuid().ToString("N");
            bool recovered = false;
            if (!readOnly)
            {
                List<EditRecord> orphans = Orphans(packageId);
                EditRecord? match = orphans.FirstOrDefault(o => o.OriginSha256 == sha && Directory.Exists(Path.Combine(WorkDirectory, o.EditId)));
                if (match != null && !DiffersFrom(match.EditId, contents))
                {
                    // Nothing was left unsaved: there is nothing to recover.
                    DeleteEdit(match.EditId);
                    match = null;
                }

                if (match != null && recovery == RecoveryChoice.Ask)
                {
                    fileLock!.Dispose();
                    return new OpenResult { Recoverable = true };
                }

                if (match != null && recovery == RecoveryChoice.Recover)
                {
                    editId = match.EditId;
                    recovered = true;
                }

                if (recovery == RecoveryChoice.Discard || (match != null && !recovered))
                {
                    foreach (EditRecord orphan in orphans)
                    {
                        DeleteEdit(orphan.EditId);
                    }
                }
            }

            string workDirectory = Path.Combine(WorkDirectory, editId);
            if (!recovered)
            {
                if (Directory.Exists(workDirectory))
                {
                    Directory.Delete(workDirectory, recursive: true);
                }

                PackageArchive.ExtractTo(contents, workDirectory);
            }

            PackageManifest manifest = recovered ? ReadManifest(workDirectory) ?? contents.Manifest : contents.Manifest;
            WorkspaceStore workspace = new(workDirectory, readOnly);
            ConfigStore config = new(workspace, _protector, _keys, _requireMasterKey);
            PackageSession session = new(
                editId, packageId, name, item.Path, workDirectory, workspace, config, manifest, sha, savedAt, contents.Fingerprint(),
                fileLock, readOnly ? holder?.Describe() : null, recovered);
            _open[packageId] = session;
            WriteEdit(session, readOnly);
            return new OpenResult { Session = session };
        }
    }

    /// <summary>
    /// True when the working copy differs from the saved zip (documents, layout, configuration, schemas, prompts or
    /// README; <c>manifest.updatedAt</c> does not count).
    /// </summary>
    public bool HasChanges(PackageSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            return !SameFingerprint(Current(session).Fingerprint(), session.SavedFingerprint);
        }
    }

    /// <summary>
    /// Packs the working copy into the zip (RN-06, RN-07). Nothing is written when nothing changed. The zip must still be
    /// the one the session opened (same SHA-256) unless <paramref name="force"/>.
    /// </summary>
    /// <exception cref="PackageReadOnlyException">The session is read-only.</exception>
    /// <exception cref="PackageConflictException">The zip was modified or deleted since it was opened (409).</exception>
    /// <exception cref="InvalidPackageException">The working copy is not a valid package (for instance a workflow that cannot be read).</exception>
    public SaveResult Save(PackageSession session, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            EnsureOwned(session);
            if (session.ReadOnly)
            {
                throw new PackageReadOnlyException("The package is open read-only: another process holds it" + (session.LockedBy is { } by ? $" ({by})." : "."), session.LockedBy);
            }

            bool exists = File.Exists(session.FilePath);
            if (!force)
            {
                if (!exists)
                {
                    throw new PackageConflictException("deleted", null);
                }

                if (PackageArchive.Sha256Of(session.FilePath) != session.OriginSha256)
                {
                    throw new PackageConflictException("modified", File.GetLastWriteTimeUtc(session.FilePath));
                }
            }

            // Secrets are brought to enc:v2 with the configuration's salt before packing (nothing happens while locked).
            ConfigSaveResult resealed = session.Config.Reseal();
            PackageContents contents = Current(session);
            PackageManifest manifest = contents.Manifest.Clone();
            manifest.Name = session.PackageName;
            manifest.Id = session.PackageId;
            contents.SetManifest(manifest);
            bool changed = !SameFingerprint(contents.Fingerprint(), session.SavedFingerprint);
            if (changed)
            {
                manifest.UpdatedAt = PackageManifest.Now();
                contents.SetManifest(manifest);
            }
            else if (exists && PackageArchive.Sha256Of(session.FilePath) == session.OriginSha256)
            {
                return new SaveResult(Summarize(ScanOne(session.FilePath), []), Changed: false, resealed.Warnings);
            }

            PackageArchive.WriteFile(session.FilePath, contents, _reader, afterValidated: AfterTempValidated);
            Commit(session, contents);
            return new SaveResult(Summarize(ScanOne(session.FilePath), []), Changed: changed, resealed.Warnings);
        }
    }

    /// <summary>
    /// Partial save: writes into the zip only <paramref name="entries"/> (for instance <c>config.json</c>) taken from the working
    /// copy; every other entry stays exactly as the zip on disk has it (an unsaved workflow, schema or prompt is not packed) and
    /// <c>manifest.updatedAt</c> is refreshed. Same guarantees as <see cref="Save"/> (409, 423, RN-01..07, resealing of
    /// <c>config.json</c>). An entry missing from the working copy is removed from the zip. Nothing is written when the entries
    /// already equal the saved ones. Afterwards the session's saved state covers only those entries: <see cref="HasChanges"/> keeps
    /// reporting whatever else is pending.
    /// </summary>
    /// <exception cref="ArgumentException">An entry is the manifest.</exception>
    /// <exception cref="InvalidPackageException">The result is not a valid package (for instance <c>workflow.yaml</c> removed or unreadable): the zip stays as it was.</exception>
    /// <exception cref="PackageReadOnlyException">The session is read-only.</exception>
    /// <exception cref="PackageConflictException">The zip was modified or deleted since it was opened (409).</exception>
    public SaveResult SaveEntries(PackageSession session, IReadOnlyCollection<string> entries, bool force = false)
        => SaveEntries(session, entries, null, force);

    /// <summary>
    /// <see cref="SaveEntries(PackageSession, IReadOnlyCollection{string}, bool)"/> with an explicit list of entries to delete from
    /// the zip as well (<paramref name="delete"/>; the same as naming an entry the working copy no longer has).
    /// </summary>
    public SaveResult SaveEntries(PackageSession session, IReadOnlyCollection<string> entries, IReadOnlyCollection<string>? delete, bool force = false)
    {
        delete ??= [];
        entries = [.. entries, .. delete];
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(entries);
        foreach (string entry in entries)
        {
            if (entry == PackageFormat.ManifestEntry)
            {
                throw new ArgumentException("'manifest.json' cannot be saved on its own.", nameof(entries));
            }
        }

        lock (_gate)
        {
            EnsureOwned(session);
            if (session.ReadOnly)
            {
                throw new PackageReadOnlyException("The package is open read-only: another process holds it" + (session.LockedBy is { } by ? $" ({by})." : "."), session.LockedBy);
            }

            bool exists = File.Exists(session.FilePath);
            if (!force)
            {
                if (!exists)
                {
                    throw new PackageConflictException("deleted", null);
                }

                if (PackageArchive.Sha256Of(session.FilePath) != session.OriginSha256)
                {
                    throw new PackageConflictException("modified", File.GetLastWriteTimeUtc(session.FilePath));
                }
            }

            IReadOnlyList<string> warnings = [];
            if (entries.Contains(PackageFormat.ConfigEntry))
            {
                warnings = session.Config.Reseal().Warnings;
            }

            PackageContents working = Current(session);
            PackageContents contents = exists ? PackageArchive.Read(session.FilePath, _reader) : working;
            bool changed = false;
            foreach (string entry in entries.Distinct(StringComparer.Ordinal))
            {
                byte[]? wanted = delete.Contains(entry) ? null : working.TryGet(entry);
                byte[]? saved = contents.TryGet(entry);
                if (wanted == null ? saved != null : saved == null || !wanted.AsSpan().SequenceEqual(saved))
                {
                    changed = true;
                    if (wanted == null)
                    {
                        contents.Remove(entry);
                    }
                    else
                    {
                        contents.Set(entry, wanted);
                    }
                }
            }

            // The lock travels with the declarations it was made for (architecture §16.2): saving the lock saves manifest.requires too; so does
            // saving the workflow, which is where the extensions a package needs are derived (architecture §17.4).
            bool syncRequires = entries.Contains(PackageFormat.NugetLockEntry) || entries.Contains(PackageFormat.WorkflowEntry)
                || entries.Any(e => e.StartsWith(PackageFormat.ScriptsFolder + "/", StringComparison.Ordinal));
            bool requiresChanged = syncRequires
                && RequiresJson(contents.Manifest) != RequiresJson(working.Manifest);
            changed |= requiresChanged;

            if (!changed && exists)
            {
                return new SaveResult(Summarize(ScanOne(session.FilePath), []), Changed: false, warnings);
            }

            PackageManifest manifest = contents.Manifest.Clone();
            manifest.Name = session.PackageName;
            manifest.Id = session.PackageId;
            manifest.UpdatedAt = PackageManifest.Now();
            if (syncRequires)
            {
                manifest.Requires = working.Manifest.Clone().Requires;
            }

            contents.SetManifest(manifest);
            PackageArchive.WriteFile(session.FilePath, contents, _reader, afterValidated: AfterTempValidated);

            // The session now matches the zip for these entries only; the rest of the saved state stays as it was.
            foreach (string entry in entries)
            {
                if (contents.TryGet(entry) is { } bytes)
                {
                    session.SavedFingerprint[entry] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                }
                else
                {
                    session.SavedFingerprint.Remove(entry);
                }
            }

            session.OriginSha256 = PackageArchive.Sha256Of(session.FilePath);
            session.SavedAt = File.GetLastWriteTimeUtc(session.FilePath);
            PackageManifest working2 = ReadManifest(session.WorkDirectory) ?? manifest;
            working2.UpdatedAt = manifest.UpdatedAt;
            WorkspaceStore.WriteAtomic(Path.Combine(session.WorkDirectory, PackageFormat.ManifestEntry), System.Text.Encoding.UTF8.GetString(working2.ToBytes()));
            session.Manifest = working2;
            _cache.Remove(Path.GetFileName(session.FilePath));
            WriteEdit(session, session.ReadOnly);
            return new SaveResult(Summarize(ScanOne(session.FilePath), []), Changed: true, warnings);
        }
    }

    /// <summary>
    /// Saves the working copy as a new package <c>workflows/&lt;name&gt;.zip</c> with a new id, and rebinds the edit
    /// session to it (like Save As in an office program: the original zip is left as it is on disk and the session now
    /// edits the new one). Works on a read-only session too: the copy is writable.
    /// </summary>
    /// <exception cref="InvalidWorkspaceNameException">Invalid name.</exception>
    /// <exception cref="PackageNameConflictException">The file exists.</exception>
    public PackageSummary SaveAs(PackageSession session, string name)
    {
        ArgumentNullException.ThrowIfNull(session);
        WorkspaceStore.ValidateName(name);
        lock (_gate)
        {
            EnsureOwned(session);
            string path = PathOf(name);
            if (File.Exists(path))
            {
                throw new PackageNameConflictException(name);
            }

            PackageContents contents = Current(session);
            PackageManifest manifest = contents.Manifest.Clone();
            PackageManifest fresh = PackageManifest.Create(name, PackageFormat.KindWorkflow, manifest.Description);
            manifest.Id = fresh.Id;
            manifest.Name = name;
            manifest.CreatedAt = fresh.CreatedAt;
            manifest.UpdatedAt = fresh.UpdatedAt;
            contents.SetManifest(manifest);
            PackageArchive.WriteFile(path, contents, _reader, afterValidated: AfterTempValidated);

            PackageLock? newLock = PackageLock.TryAcquire(path, _instance, out _);
            session.Lock?.Dispose();
            _open.Remove(session.PackageId);
            session.Lock = newLock;
            session.PackageId = manifest.Id;
            session.PackageName = name;
            session.FilePath = path;
            session.Workspace.ReadOnly = false;
            _open[session.PackageId] = session;
            Commit(session, contents);
            return Summarize(ScanOne(path), []);
        }
    }

    /// <summary>
    /// Ends an edit session and deletes its working copy. With unsaved changes and no <paramref name="discard"/> it refuses.
    /// </summary>
    /// <exception cref="PackageHasChangesException">There are unsaved changes.</exception>
    public void Close(PackageSession session, bool discard = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (!_open.TryGetValue(session.PackageId, out PackageSession? current) || current != session)
            {
                return;
            }

            if (!discard && !session.ReadOnly && !SameFingerprint(Current(session).Fingerprint(), session.SavedFingerprint))
            {
                throw new PackageHasChangesException(session.PackageId);
            }

            _open.Remove(session.PackageId);
            session.Lock?.Dispose();
            session.Lock = null;
            DeleteEdit(session.EditId);
        }
    }

    // ── Rename, delete, new id ───────────────────────────────────────────────

    /// <summary>
    /// Renames the file and <c>manifest.name</c>; the id does not change, so sessions and suspended runs stay linked.
    /// An open session follows (its unsaved changes stay unsaved).
    /// </summary>
    /// <exception cref="InvalidWorkspaceNameException">Invalid name.</exception>
    /// <exception cref="PackageNameConflictException">Another package has that name.</exception>
    /// <exception cref="PackageReadOnlyException">Another process holds the package.</exception>
    public PackageSummary Rename(string packageId, string newName)
    {
        WorkspaceStore.ValidateName(newName);
        lock (_gate)
        {
            Scanned item = Find(packageId);
            string target = PathOf(newName);
            bool sameFile = string.Equals(Path.GetFullPath(target), Path.GetFullPath(item.Path), StringComparison.OrdinalIgnoreCase);
            if (!sameFile && File.Exists(target))
            {
                throw new PackageNameConflictException(newName);
            }

            _open.TryGetValue(packageId, out PackageSession? session);
            if (session is { ReadOnly: true })
            {
                throw new PackageReadOnlyException("The package is open read-only: another process holds it.", session.LockedBy);
            }

            using PackageLock? taken = session == null ? AcquireOrThrow(item.Path) : null;

            PackageContents contents = PackageArchive.Read(item.Path, _reader);
            PackageManifest manifest = contents.Manifest.Clone();
            manifest.Name = newName;
            manifest.UpdatedAt = PackageManifest.Now();
            contents.SetManifest(manifest);
            PackageArchive.WriteFile(item.Path, contents, _reader, afterValidated: AfterTempValidated);

            if (session != null)
            {
                session.Lock?.Dispose();
                session.Lock = null;
            }

            taken?.Dispose();
            if (!string.Equals(Path.GetFileName(item.Path), newName + Extension, StringComparison.Ordinal))
            {
                File.Move(item.Path, target, overwrite: sameFile);
            }

            if (session != null)
            {
                session.FilePath = target;
                session.PackageName = newName;
                session.Lock = PackageLock.TryAcquire(target, _instance, out _);
                PackageManifest working = ReadManifest(session.WorkDirectory) ?? manifest;
                working.Name = newName;
                WorkspaceStore.WriteAtomic(Path.Combine(session.WorkDirectory, PackageFormat.ManifestEntry), System.Text.Encoding.UTF8.GetString(working.ToBytes()));
                session.Manifest = working;
                session.OriginSha256 = PackageArchive.Sha256Of(target);
                session.SavedAt = File.GetLastWriteTimeUtc(target);
                session.SavedFingerprint = contents.Fingerprint();
                WriteEdit(session, session.ReadOnly);
            }

            _cache.Remove(Path.GetFileName(item.Path));
            return Summarize(ScanOne(target), []);
        }
    }

    /// <summary>
    /// Deletes the zip (and closes its edit session, discarding it). Sessions and suspended runs of the package stay and are
    /// listed as orphans; the package's data folder is left alone. False when there is no such package.
    /// </summary>
    /// <exception cref="PackageReadOnlyException">Another process holds the package.</exception>
    public bool Delete(string packageId)
    {
        lock (_gate)
        {
            Scanned item;
            try
            {
                item = Find(packageId);
            }
            catch (PackageNotFoundException)
            {
                return false;
            }

            if (_open.TryGetValue(packageId, out PackageSession? session))
            {
                Close(session, discard: true);
            }

            using (AcquireOrThrow(item.Path))
            {
                File.Delete(item.Path);
            }

            _cache.Remove(item.FileName);
            return true;
        }
    }

    /// <summary>
    /// Gives the package in <c>workflows/&lt;name&gt;.zip</c> a new id (the way out of <c>duplicate-id</c> after a zip was
    /// copied by hand; addressed by file name because the id is ambiguous). Its sessions and suspended runs keep pointing at
    /// the old id.
    /// </summary>
    /// <exception cref="PackageNotFoundException">No such file.</exception>
    /// <exception cref="PackageOpenException">The package is open in this process.</exception>
    /// <exception cref="PackageReadOnlyException">Another process holds it.</exception>
    public PackageSummary AssignNewId(string name)
    {
        WorkspaceStore.ValidateName(name);
        lock (_gate)
        {
            string path = PathOf(name);
            if (!File.Exists(path))
            {
                throw new PackageNotFoundException(name);
            }

            if (_open.Values.Any(s => string.Equals(s.FilePath, path, StringComparison.OrdinalIgnoreCase)))
            {
                throw new PackageOpenException(name);
            }

            using (AcquireOrThrow(path))
            {
                PackageContents contents = PackageArchive.Read(path, _reader);
                PackageManifest manifest = contents.Manifest.Clone();
                manifest.Id = PackageFormat.NewId();
                manifest.UpdatedAt = PackageManifest.Now();
                contents.SetManifest(manifest);
                PackageArchive.WriteFile(path, contents, _reader, afterValidated: AfterTempValidated);
            }

            _cache.Remove(name + Extension);
            return Summarize(ScanOne(path), []);
        }
    }

    // ── Reading what is saved ────────────────────────────────────────────────

    /// <summary>The saved contents of a package (validated).</summary>
    /// <exception cref="PackageNotFoundException">No such id.</exception>
    public PackageContents ReadSaved(string packageId)
    {
        string path;
        lock (_gate)
        {
            path = Find(packageId).Path;
        }

        return PackageArchive.Read(path, _reader);
    }

    /// <summary>The saved <c>config.json</c> of a package as stored (secrets encrypted): never send it to a client. Null when the package does not exist.</summary>
    internal JsonObject? ReadSavedConfig(string packageId)
    {
        try
        {
            return JsonNode.Parse(ReadSaved(packageId).TryGetText(PackageFormat.ConfigEntry) ?? "{}") as JsonObject;
        }
        catch (Exception ex) when (ex is PackageNotFoundException or InvalidPackageException or DuplicatePackageIdException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Extracts a saved package to <paramref name="directory"/>; disposing the result deletes the folder.</summary>
    /// <exception cref="PackageNotFoundException">No such id.</exception>
    public ExtractedPackage ExtractSaved(string packageId, string directory)
        => Extract(ReadSaved(packageId), directory, owned: true);

    /// <summary>Reads (RN-01..05) and extracts a zip anywhere on disk (the CLI's <c>run x.zip</c>); disposing deletes the folder.</summary>
    public ExtractedPackage ExtractFile(string zipPath, string directory)
        => Extract(PackageArchive.Read(zipPath, _reader), directory, owned: true);

    /// <summary>Wraps a folder with the structure of §4.1 (a dump made by <c>package unpack</c>, or a source folder) without copying it.</summary>
    /// <exception cref="InvalidPackageException">No manifest.json.</exception>
    public ExtractedPackage OpenFolder(string directory)
    {
        PackageContents contents = PackageArchive.FromDirectory(directory);
        return Wrap(contents.Manifest, directory, owned: false);
    }

    /// <summary>Extracts contents to a folder.</summary>
    internal ExtractedPackage Extract(PackageContents contents, string directory, bool owned)
    {
        PackageArchive.ExtractTo(contents, directory);
        return Wrap(contents.Manifest, directory, owned);
    }

    private ExtractedPackage Wrap(PackageManifest manifest, string directory, bool owned)
    {
        // A folder the store does not own (OpenFolder: the user's source folder) is left exactly as it is.
        WorkspaceStore workspace = new(directory, createFolders: owned);
        return new ExtractedPackage(Path.GetFullPath(directory), manifest, manifest.Name, new ConfigStore(workspace, _protector, _keys, _requireMasterKey), workspace, owned);
    }

    /// <summary>The working-copy sessions' folder for runs of the package <paramref name="runId"/>: <c>&lt;data&gt;/work/run-&lt;runId&gt;</c>.</summary>
    internal string RunDirectory(string runId) => Path.Combine(WorkDirectory, "run-" + runId);

    // ── Internals ────────────────────────────────────────────────────────────

    private string PathOf(string name) => Path.Combine(WorkflowsDirectory, name + Extension);

    private void EnsureOwned(PackageSession session)
    {
        if (!_open.TryGetValue(session.PackageId, out PackageSession? current) || current != session)
        {
            throw new PackageNotOpenException(session.PackageId);
        }
    }

    private PackageLock AcquireOrThrow(string path)
    {
        PackageLock? taken = PackageLock.TryAcquire(path, _instance, out PackageLockInfo? holder);
        return taken ?? throw new PackageReadOnlyException(
            $"The package is held by another process ({holder?.Describe()}).", holder?.Describe());
    }

    /// <summary>The working copy as package contents.</summary>
    private static string RequiresJson(PackageManifest manifest) => System.Text.Json.JsonSerializer.Serialize(manifest.Requires, PackageFormat.Json);

    /// <summary>
    /// Records the NuGet declarations and the lock made for them in the open package and saves both to the zip (architecture §16.2): the
    /// manifest's <c>requires</c> and <c>nuget.lock.json</c>. A null <paramref name="lockFile"/> removes the lock (declarations changed or removed).
    /// </summary>
    /// <exception cref="PackageReadOnlyException">The session is read-only.</exception>
    /// <exception cref="PackageConflictException">The zip changed since it was opened.</exception>
    public SaveResult SaveNuget(PackageSession session, IReadOnlyList<AITaskAgent.NugetLoader.NugetRequirement> requires, AITaskAgent.NugetLoader.NugetLock? lockFile, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(requires);
        UpdateManifest(session, manifest =>
        {
            if (requires.Count == 0)
            {
                if (manifest.Requires != null)
                {
                    manifest.Requires.Nuget = null;
                    if (manifest.Requires.IsEmpty)
                    {
                        manifest.Requires = null;
                    }
                }
            }
            else
            {
                manifest.Requires ??= new ManifestRequires();
                manifest.Requires.Nuget = [.. requires.Select(r => new AITaskAgent.NugetLoader.NugetRequirement(r.Id.Trim(), r.Version.Trim()))];
            }
        });
        if (lockFile != null)
        {
            session.Workspace.SaveNugetLock(lockFile.ToBytes());
        }
        else
        {
            session.Workspace.DeleteNugetLock();
        }

        return SaveEntries(session, [PackageFormat.NugetLockEntry], force);
    }

    /// <summary>
    /// Records the host functions the package's scripts ask for (architecture §18.4) and saves them to the zip. An empty list removes the
    /// request (and the whole <c>requires</c> when nothing else is in it). The workflow is saved with it, which is what carries <c>requires</c>.
    /// </summary>
    /// <exception cref="PackageReadOnlyException">The session is read-only.</exception>
    /// <exception cref="PackageConflictException">The zip changed since it was opened.</exception>
    public SaveResult SaveScriptHost(PackageSession session, IReadOnlyList<string> hostFunctions, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(hostFunctions);
        UpdateManifest(session, manifest =>
        {
            List<string> names = [.. hostFunctions.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            if (names.Count == 0)
            {
                if (manifest.Requires != null)
                {
                    manifest.Requires.HostFunctions = null;
                    if (manifest.Requires.IsEmpty)
                    {
                        manifest.Requires = null;
                    }
                }
            }
            else
            {
                manifest.Requires ??= new ManifestRequires();
                manifest.Requires.HostFunctions = names;
            }
        });
        return SaveEntries(session, [PackageFormat.WorkflowEntry], force);
    }

    /// <summary>
    /// Records in the working copy's manifest the plugins the package needs (architecture §25.9). Nothing reaches the zip until the workflow
    /// (or the whole package) is saved. An empty list removes the entry, and the whole <c>requires</c> when nothing else is in it.
    /// </summary>
    /// <exception cref="PackageReadOnlyException">The session is read-only.</exception>
    public void DeclarePlugins(PackageSession session, IReadOnlyList<WorkflowDesigner.Core.Plugins.PluginRequirement> requires)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(requires);
        string current = System.Text.Json.JsonSerializer.Serialize(session.Manifest.Requires?.Plugins ?? [], PackageFormat.Json);
        if (current == System.Text.Json.JsonSerializer.Serialize(requires, PackageFormat.Json))
        {
            return;
        }

        UpdateManifest(session, manifest =>
        {
            if (requires.Count == 0)
            {
                if (manifest.Requires != null)
                {
                    manifest.Requires.Plugins = null;
                    if (manifest.Requires.IsEmpty)
                    {
                        manifest.Requires = null;
                    }
                }
            }
            else
            {
                manifest.Requires ??= new ManifestRequires();
                manifest.Requires.Plugins = [.. requires];
            }
        });
    }

    private static PackageContents Current(PackageSession session) => PackageArchive.FromDirectory(session.WorkDirectory);

    private static bool SameFingerprint(Dictionary<string, string> a, Dictionary<string, string> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out string? h) && h == kv.Value);

    /// <summary>After a successful write: the session now corresponds to the zip on disk.</summary>
    private void Commit(PackageSession session, PackageContents written)
    {
        session.OriginSha256 = PackageArchive.Sha256Of(session.FilePath);
        session.SavedAt = File.GetLastWriteTimeUtc(session.FilePath);
        session.SavedFingerprint = written.Fingerprint();
        session.Manifest = written.Manifest;
        WorkspaceStore.WriteAtomic(Path.Combine(session.WorkDirectory, PackageFormat.ManifestEntry), System.Text.Encoding.UTF8.GetString(written.TryGet(PackageFormat.ManifestEntry)!));
        _cache.Remove(Path.GetFileName(session.FilePath));
        WriteEdit(session, session.ReadOnly);
    }

    /// <summary>Changes the manifest of an open session's working copy (a template insertion records its origin there).</summary>
    internal void UpdateManifest(PackageSession session, Action<PackageManifest> change)
    {
        lock (_gate)
        {
            EnsureOwned(session);
            session.Workspace.EnsureWritable();
            PackageManifest manifest = ReadManifest(session.WorkDirectory) ?? session.Manifest.Clone();
            change(manifest);
            WorkspaceStore.WriteAtomic(Path.Combine(session.WorkDirectory, PackageFormat.ManifestEntry), System.Text.Encoding.UTF8.GetString(manifest.ToBytes()));
            session.Manifest = manifest;
        }
    }

    private static PackageManifest? ReadManifest(string directory)
    {
        try
        {
            return PackageManifest.Parse(File.ReadAllText(Path.Combine(directory, PackageFormat.ManifestEntry)));
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    // ── Index ────────────────────────────────────────────────────────────────

    private sealed record IndexEntry
    {
        [JsonPropertyName("id")] public string? Id { get; init; }
        [JsonPropertyName("file")] public required string File { get; init; }
        [JsonPropertyName("name")] public required string Name { get; init; }
        [JsonPropertyName("sha256")] public string? Sha256 { get; init; }
        [JsonPropertyName("seenAt")] public DateTimeOffset SeenAt { get; init; }
        [JsonPropertyName("size")] public long Size { get; init; }
        [JsonPropertyName("modifiedTicks")] public long ModifiedTicks { get; init; }
        [JsonPropertyName("updatedAt")] public DateTimeOffset UpdatedAt { get; init; }
        [JsonPropertyName("description")] public string? Description { get; init; }
        [JsonPropertyName("hasSecrets")] public bool HasSecrets { get; init; }
        [JsonPropertyName("verifier")] public string? Verifier { get; init; }
        [JsonPropertyName("error")] public string? Error { get; init; }
    }

    private sealed record IndexFile
    {
        [JsonPropertyName("version")] public int Version { get; init; } = 2;
        [JsonPropertyName("packages")] public Dictionary<string, IndexEntry> Packages { get; init; } = [];
    }

    private sealed record Scanned(string FileName, string Path, IndexEntry? Entry, string? Error);

    private void LoadIndex()
    {
        try
        {
            // Version 1 did not know the verifiers: it is rebuilt from the zips.
            if (File.Exists(IndexPath) && JsonSerializer.Deserialize<IndexFile>(File.ReadAllText(IndexPath), Json) is { Version: >= 2 } index)
            {
                foreach (IndexEntry entry in index.Packages.Values)
                {
                    _cache[entry.File] = entry;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The package index could not be read; it is rebuilt from the zips ({Reason}).", ex.GetType().Name);
        }
    }

    private void SaveIndex()
    {
        try
        {
            IndexFile file = new() { Packages = _cache.Values.Where(e => e.Id != null && e.Error == null).GroupBy(e => e.Id!).ToDictionary(g => g.Key, g => g.OrderBy(e => e.File, StringComparer.OrdinalIgnoreCase).First()) };
            WorkspaceStore.WriteAtomic(IndexPath, JsonSerializer.Serialize(file, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The package index could not be written ({Reason}).", ex.GetType().Name);
        }
    }

    /// <summary>Reads the zips of <c>workflows/</c>; an unchanged zip (same size and write time) comes from the cache. Under the lock.</summary>
    private List<Scanned> Scan()
    {
        List<Scanned> result = [];
        HashSet<string> present = new(StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (string file in Directory.EnumerateFiles(WorkflowsDirectory, "*" + Extension).Order(StringComparer.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(file);
            if (fileName.StartsWith('.') || !fileName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            present.Add(fileName);
            FileInfo info = new(file);
            string name = fileName[..^Extension.Length];
            if (_cache.TryGetValue(fileName, out IndexEntry? cached) && cached.Size == info.Length && cached.ModifiedTicks == info.LastWriteTimeUtc.Ticks)
            {
                result.Add(new Scanned(fileName, file, cached.Error == null ? cached : null, cached.Error));
                continue;
            }

            IndexEntry entry = Read(file, fileName, name, info);
            _cache[fileName] = entry;
            changed = true;
            result.Add(new Scanned(fileName, file, entry.Error == null ? entry : null, entry.Error));
        }

        foreach (string gone in _cache.Keys.Where(k => !present.Contains(k)).ToList())
        {
            _cache.Remove(gone);
            changed = true;
        }

        if (changed)
        {
            SaveIndex();
        }

        return result;
    }

    private Scanned ScanOne(string path)
    {
        string fileName = Path.GetFileName(path);
        return Scan().First(s => string.Equals(s.FileName, fileName, StringComparison.OrdinalIgnoreCase));
    }

    private IndexEntry Read(string path, string fileName, string name, FileInfo info)
    {
        IndexEntry Failed(string reason) => new()
        {
            File = fileName, Name = name, Size = info.Length, ModifiedTicks = info.LastWriteTimeUtc.Ticks, SeenAt = DateTimeOffset.UtcNow,
            UpdatedAt = info.LastWriteTimeUtc, Error = reason
        };

        if (!WorkspaceStore.IsValidName(name))
        {
            return Failed("the file name is not a valid package name");
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            PackageContents contents = PackageArchive.Read(bytes, _reader);
            if (contents.Manifest.Kind != PackageFormat.KindWorkflow)
            {
                return Failed($"it is a package of kind '{contents.Manifest.Kind}', not a workflow");
            }

            return new IndexEntry
            {
                Id = contents.Manifest.Id,
                File = fileName,
                Name = name,
                Sha256 = PackageArchive.Sha256Of(bytes),
                SeenAt = DateTimeOffset.UtcNow,
                Size = info.Length,
                ModifiedTicks = info.LastWriteTimeUtc.Ticks,
                UpdatedAt = contents.Manifest.UpdatedAt,
                Description = contents.Manifest.Description,
                HasSecrets = HasSecrets(contents.TryGetText(PackageFormat.ConfigEntry)),
                Verifier = VerifierOf(contents.TryGetText(PackageFormat.ConfigEntry))
            };
        }
        catch (InvalidPackageException ex)
        {
            return Failed(ex.Message);
        }
        catch (IOException ex)
        {
            return Failed("the file cannot be read: " + ex.GetType().Name);
        }
    }

    private static string? VerifierOf(string? configJson)
    {
        if (configJson == null)
        {
            return null;
        }

        try
        {
            return ConfigSecrets.GetVerifier(JsonNode.Parse(configJson) as JsonObject);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool HasSecrets(string? configJson)
    {
        if (configJson == null)
        {
            return false;
        }

        try
        {
            return ContainsEncrypted(JsonNode.Parse(configJson));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ContainsEncrypted(JsonNode? node) => node switch
    {
        JsonValue value => value.TryGetValue(out string? text) && text.StartsWith("enc:", StringComparison.Ordinal),
        JsonObject obj => obj.Any(kv => ContainsEncrypted(kv.Value)),
        JsonArray array => array.Any(ContainsEncrypted),
        _ => false
    };

    /// <summary>The package with that id, or <see cref="PackageNotFoundException"/> / <see cref="DuplicatePackageIdException"/>. Under the lock.</summary>
    private Scanned Find(string packageId)
    {
        List<Scanned> matches = [.. Scan().Where(s => s.Entry?.Id == packageId)];
        return matches.Count switch
        {
            0 => throw new PackageNotFoundException(packageId),
            1 => matches[0],
            _ => throw new DuplicatePackageIdException(packageId, [.. matches.Select(m => m.FileName)])
        };
    }

    /// <summary>The file path of a package. Under the lock.</summary>
    internal string ResolveFile(string packageId)
    {
        lock (_gate)
        {
            return Find(packageId).Path;
        }
    }

    private PackageSummary Summarize(Scanned item, HashSet<string> duplicates)
    {
        string name = item.FileName[..^Extension.Length];
        if (item.Entry == null)
        {
            return new PackageSummary
            {
                Name = name,
                File = item.FileName,
                UpdatedAt = File.GetLastWriteTimeUtc(item.Path),
                Problems = [$"invalid: {item.Error}"]
            };
        }

        IndexEntry e = item.Entry;
        List<string> problems = [];
        if (duplicates.Contains(e.Id!))
        {
            problems.Add("duplicate-id");
        }

        PackageSession? session = _open.Values.FirstOrDefault(s => string.Equals(s.FilePath, item.Path, StringComparison.OrdinalIgnoreCase));
        bool readOnly = session?.ReadOnly ?? false;
        if (session == null && PackageLock.Inspect(item.Path) is { } holder && holder.Instance != _instance)
        {
            problems.Add($"locked: {holder.Describe()}");
            readOnly = true;
        }

        return new PackageSummary
        {
            Id = e.Id,
            Name = name,
            File = item.FileName,
            UpdatedAt = e.UpdatedAt,
            Description = e.Description,
            HasSecrets = e.HasSecrets,
            Open = session != null,
            ReadOnly = readOnly ? true : null,
            Problems = problems
        };
    }

    // ── Working copies on disk ───────────────────────────────────────────────

    private sealed record EditRecord
    {
        [JsonPropertyName("editId")] public required string EditId { get; init; }
        [JsonPropertyName("packageId")] public required string PackageId { get; init; }
        [JsonPropertyName("file")] public string? File { get; init; }
        [JsonPropertyName("originSha256")] public string? OriginSha256 { get; init; }
        [JsonPropertyName("openedAt")] public DateTimeOffset OpenedAt { get; init; }
        [JsonPropertyName("owner")] public string? Owner { get; init; }
        [JsonPropertyName("readOnly")] public bool ReadOnly { get; init; }
    }

    private string EditRecordPath(string editId) => Path.Combine(WorkDirectory, editId + ".json");

    private void WriteEdit(PackageSession session, bool readOnly, string? owner = null)
    {
        EditRecord record = new()
        {
            EditId = session.EditId,
            PackageId = session.PackageId,
            File = Path.GetFileName(session.FilePath),
            OriginSha256 = session.OriginSha256,
            OpenedAt = DateTimeOffset.UtcNow,
            Owner = owner ?? ProcessOwner.Current,
            ReadOnly = readOnly
        };
        WorkspaceStore.WriteAtomic(EditRecordPath(session.EditId), JsonSerializer.Serialize(record, Json));
    }

    /// <summary>Working copies of a package that no live session owns (their process died or the store was disposed).</summary>
    private List<EditRecord> Orphans(string packageId)
    {
        List<EditRecord> orphans = [];
        foreach (string file in Directory.EnumerateFiles(WorkDirectory, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<EditRecord>(File.ReadAllText(file), Json) is { ReadOnly: false } record
                    && record.PackageId == packageId
                    && !_open.Values.Any(s => s.EditId == record.EditId)
                    && (record.Owner == null || !ProcessOwner.IsAlive(record.Owner)))
                {
                    orphans.Add(record);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // A damaged sidecar is not an orphan to offer.
            }
        }

        return orphans;
    }

    /// <summary>
    /// True when the working copy of <paramref name="editId"/> holds something the zip does not (a damaged copy counts as nothing).
    /// <paramref name="keepWhenUnreadable"/>: a file that cannot be read right now (in use, a scanner) counts as «differs», so that
    /// closing the store never deletes a working copy it could not compare.
    /// </summary>
    private bool DiffersFrom(string editId, PackageContents saved, bool keepWhenUnreadable = false)
    {
        try
        {
            return !SameFingerprint(PackageArchive.FromDirectory(Path.Combine(WorkDirectory, editId)).Fingerprint(), saved.Fingerprint());
        }
        catch (Exception ex) when (ex is InvalidPackageException or IOException or UnauthorizedAccessException)
        {
            return keepWhenUnreadable && ex is not InvalidPackageException;
        }
    }

    private void DeleteEdit(string editId)
    {
        try
        {
            string folder = Path.Combine(WorkDirectory, editId);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            File.Delete(EditRecordPath(editId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The working copy {EditId} could not be deleted ({Reason}).", editId, ex.GetType().Name);
        }
    }

    /// <summary>Deletes run extractions older than a day (a crashed CLI left them) and orphan working copies older than 30 days.</summary>
    private void Sweep()
    {
        try
        {
            foreach (string folder in Directory.EnumerateDirectories(WorkDirectory, "run-*"))
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) > StaleRunFolder)
                {
                    Directory.Delete(folder, recursive: true);
                }
            }

            foreach (string file in Directory.EnumerateFiles(WorkDirectory, "*.json"))
            {
                EditRecord? record = JsonSerializer.Deserialize<EditRecord>(File.ReadAllText(file), Json);
                if (record != null && (record.Owner == null || !ProcessOwner.IsAlive(record.Owner)) && DateTimeOffset.UtcNow - record.OpenedAt > StaleOrphan)
                {
                    DeleteEdit(record.EditId);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("Sweeping old working copies failed ({Reason}).", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Releases the locks and leaves the working copies of the sessions still open on disk (marked as released), so the next
    /// store offers to recover them: what a clean shutdown with unsaved changes looks like.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            foreach (PackageSession session in _open.Values)
            {
                session.Lock?.Dispose();
                session.Lock = null;
                try
                {
                    if (session.ReadOnly || !DiffersFrom(session.EditId, SavedAsContents(session), keepWhenUnreadable: true))
                    {
                        DeleteEdit(session.EditId);
                    }
                    else
                    {
                        WriteEditReleased(session);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The record keeps this process as owner; it is an orphan once the process ends.
                }
            }

            _open.Clear();
        }
    }

    /// <summary>The saved zip of a session as contents (what its working copy is compared with).</summary>
    private static PackageContents SavedAsContents(PackageSession session)
    {
        try
        {
            return PackageArchive.Read(session.FilePath);
        }
        catch (Exception ex) when (ex is InvalidPackageException or IOException or UnauthorizedAccessException)
        {
            return new PackageContents(PackageManifest.Create(session.PackageName)); // Unreadable: keep the copy (it differs from this).
        }
    }

    private void WriteEditReleased(PackageSession session)
    {
        EditRecord record = new()
        {
            EditId = session.EditId,
            PackageId = session.PackageId,
            File = Path.GetFileName(session.FilePath),
            OriginSha256 = session.OriginSha256,
            OpenedAt = DateTimeOffset.UtcNow,
            Owner = null
        };
        WorkspaceStore.WriteAtomic(EditRecordPath(session.EditId), JsonSerializer.Serialize(record, Json));
    }
}
