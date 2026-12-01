using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Packages;

/// <summary>A package laid out as a folder: the file stores the editor, the validator and the engine work on.</summary>
public interface IPackageFolder
{
    /// <summary>The package id (<c>manifest.id</c>).</summary>
    string PackageId { get; }

    /// <summary>The visible name of the package.</summary>
    string PackageName { get; }

    /// <summary>The workflow, layout, schemas and prompts.</summary>
    WorkspaceStore Workspace { get; }

    /// <summary>The configuration (<c>config.json</c>).</summary>
    ConfigStore Config { get; }

    /// <summary>The manifest (<c>requires</c> lists the NuGet packages of the package).</summary>
    PackageManifest Manifest { get; }
}

/// <summary>
/// An open package: its edit session (specification §4.3). The zip was extracted to a working copy; the editor reads and
/// writes it through <see cref="Workspace"/> and <see cref="Config"/>, and <see cref="PackageStore.Save"/> packs it back.
/// The working copy's path never leaves the Core.
/// </summary>
public sealed class PackageSession : IPackageFolder
{
    internal PackageSession(
        string editId, string packageId, string name, string filePath, string workDirectory, WorkspaceStore workspace, ConfigStore config,
        PackageManifest manifest, string originSha256, DateTimeOffset savedAt, Dictionary<string, string> savedFingerprint,
        PackageLock? fileLock, string? lockedBy, bool recovered)
    {
        EditId = editId;
        PackageId = packageId;
        PackageName = name;
        FilePath = filePath;
        WorkDirectory = workDirectory;
        Workspace = workspace;
        Config = config;
        Manifest = manifest;
        OriginSha256 = originSha256;
        SavedAt = savedAt;
        SavedFingerprint = savedFingerprint;
        Lock = fileLock;
        LockedBy = lockedBy;
        Recovered = recovered;
    }

    /// <summary>Id of this edit session (the working copy's folder name).</summary>
    public string EditId { get; }

    /// <inheritdoc/>
    public string PackageId { get; internal set; }

    /// <inheritdoc/>
    public string PackageName { get; internal set; }

    /// <inheritdoc/>
    public WorkspaceStore Workspace { get; }

    /// <inheritdoc/>
    public ConfigStore Config { get; }

    /// <summary>The manifest of the working copy (<c>manifest.json</c>).</summary>
    public PackageManifest Manifest { get; internal set; }

    /// <summary>True when another process holds the package (RN-08): it is open for reading and every write is refused.</summary>
    public bool ReadOnly => Workspace.ReadOnly;

    /// <summary>Who holds the lock when <see cref="ReadOnly"/> (<c>pid 123 on HOST</c>).</summary>
    public string? LockedBy { get; }

    /// <summary>True when the working copy is a recovered one (a previous session ended with unsaved changes).</summary>
    public bool Recovered { get; }

    /// <summary>SHA-256 of the zip as it was when this session opened or last saved it (lower-case hex).</summary>
    public string OriginSha256 { get; internal set; }

    /// <summary>When the zip was last written, as this session knows it.</summary>
    public DateTimeOffset SavedAt { get; internal set; }

    /// <summary>The zip.</summary>
    internal string FilePath { get; set; }

    /// <summary>The working copy: <c>&lt;data&gt;/work/&lt;editId&gt;/</c>.</summary>
    internal string WorkDirectory { get; }

    internal Dictionary<string, string> SavedFingerprint { get; set; }

    internal PackageLock? Lock { get; set; }
}

/// <summary>A package extracted to a folder for a run, a validation or an inspection; disposing deletes the folder when it owns it.</summary>
public sealed class ExtractedPackage : IPackageFolder, IDisposable
{
    private readonly bool _owned;

    internal ExtractedPackage(string directory, PackageManifest manifest, string name, ConfigStore config, WorkspaceStore workspace, bool owned)
    {
        Directory = directory;
        Manifest = manifest;
        PackageName = name;
        Config = config;
        Workspace = workspace;
        _owned = owned;
    }

    /// <summary>The folder (the structure of §4.1).</summary>
    public string Directory { get; }

    /// <summary>The manifest it was extracted with.</summary>
    public PackageManifest Manifest { get; }

    /// <inheritdoc/>
    public string PackageId => Manifest.Id;

    /// <inheritdoc/>
    public string PackageName { get; }

    /// <inheritdoc/>
    public WorkspaceStore Workspace { get; }

    /// <inheritdoc/>
    public ConfigStore Config { get; }

    /// <summary>Deletes the folder when this object extracted it.</summary>
    public void Dispose()
    {
        if (!_owned)
        {
            return;
        }

        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Stale extraction folders are swept later (PackageStore, runs older than a day).
        }
    }
}

/// <summary>A package in a listing (<c>GET /packages</c>).</summary>
public sealed record PackageSummary
{
    /// <summary>The id; null for a zip that is not a valid package (see <see cref="Problems"/>).</summary>
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    /// <summary>The visible name: the file name without <c>.zip</c>.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>The file name (<c>name.zip</c>), never a path.</summary>
    [JsonPropertyName("file")]
    public required string File { get; init; }

    /// <summary>When the manifest says the content last changed (the file's write time for an invalid zip).</summary>
    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>The manifest's description.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>True when <c>config.json</c> holds secrets (an <c>enc:</c> value).</summary>
    [JsonPropertyName("hasSecrets")]
    public bool HasSecrets { get; init; }

    /// <summary>True when this process has an edit session of it.</summary>
    [JsonPropertyName("open")]
    public bool Open { get; init; }

    /// <summary>True when it is held by another process (RN-08) or this session opened it read-only.</summary>
    [JsonPropertyName("readOnly")]
    public bool? ReadOnly { get; init; }

    /// <summary><c>duplicate-id</c>, <c>invalid: &lt;reason&gt;</c>, <c>locked: &lt;holder&gt;</c>.</summary>
    [JsonPropertyName("problems")]
    public IReadOnlyList<string> Problems { get; init; } = [];
}

/// <summary>The outcome of <see cref="PackageStore.Open"/>.</summary>
public sealed record OpenResult
{
    /// <summary>The edit session; null when <see cref="Recoverable"/> (nothing was opened yet).</summary>
    public PackageSession? Session { get; init; }

    /// <summary>True when an earlier session left unsaved changes that can be recovered: call <c>Open</c> again with <see cref="RecoveryChoice.Recover"/> or <see cref="RecoveryChoice.Discard"/>.</summary>
    public bool Recoverable { get; init; }

    /// <summary>True when the session is the recovered working copy.</summary>
    public bool Recovered => Session?.Recovered == true;
}

/// <summary>What to do with an orphan working copy when opening a package.</summary>
public enum RecoveryChoice
{
    /// <summary>Do not open: report <see cref="OpenResult.Recoverable"/> so the user decides.</summary>
    Ask,

    /// <summary>Open the orphan working copy, with its unsaved changes.</summary>
    Recover,

    /// <summary>Delete the orphan working copy and open the saved zip.</summary>
    Discard
}

/// <summary>The outcome of <see cref="PackageStore.Save"/>.</summary>
/// <param name="Package">The package after the save.</param>
/// <param name="Changed">False when nothing had changed and the zip was left alone.</param>
/// <param name="Warnings">Secrets that could not be resealed to <c>enc:v2:</c> (no master password unlocked, a value that does not decrypt...); the save went ahead.</param>
public sealed record SaveResult(PackageSummary Package, bool Changed, IReadOnlyList<string>? Warnings = null);

/// <summary>A zip ready to download (<see cref="PackageStore.Export(string)"/>).</summary>
/// <param name="FileName">Suggested file name (<c>name.zip</c>).</param>
/// <param name="Content">The zip.</param>
/// <param name="RequiredVariables">When exported without secrets: the <c>${WD_...}</c> variables the recipient must define (<c>X-Required-Variables</c>).</param>
/// <param name="Blanked">When exported without secrets and <see cref="StripStyle.Empty"/>: what was emptied ("Proveedor 'X'..."), to enter again.</param>
public sealed record ExportedPackage(string FileName, byte[] Content, IReadOnlyList<string>? RequiredVariables = null, IReadOnlyList<string>? Blanked = null);
