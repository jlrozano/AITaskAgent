namespace WorkflowDesigner.Core.Packages;

/// <summary>
/// A zip that is not a valid package (422): the entry or the rule it breaks (RN-01..05) is in <see cref="Code"/> and
/// <see cref="Entry"/>. Nothing is written when this is thrown.
/// </summary>
/// <remarks>
/// Codes: <c>not-a-zip</c>, <c>entry-name</c> (traversal, absolute path, <c>\</c>, <c>:</c>, device name),
/// <c>entry-not-allowed</c>, <c>duplicate-entry</c>, <c>symlink</c>, <c>encrypted-entry</c>, <c>compression-ratio</c>,
/// <c>missing-manifest</c>, <c>invalid-manifest</c>, <c>newer-version</c>, <c>wrong-kind</c>, <c>missing-entry</c>,
/// <c>invalid-workflow</c>, <c>invalid-config</c>, <c>invalid-entry</c> (a schema that is not a JSON object).
/// </remarks>
public class InvalidPackageException(string code, string message, string? entry = null) : Exception(message)
{
    /// <summary>Which rule was broken.</summary>
    public string Code { get; } = code;

    /// <summary>The zip entry at fault, when there is one.</summary>
    public string? Entry { get; } = entry;
}

/// <summary>A zip over a limit of RN-04 (zip size, entries, entry size, total size): 413.</summary>
public sealed class PackageTooLargeException(string code, string message, string? entry = null) : InvalidPackageException(code, message, entry);

/// <summary>There is no package with that id (404).</summary>
public sealed class PackageNotFoundException(string packageId)
    : FileNotFoundException($"Package '{packageId}' does not exist.")
{
    /// <summary>The id (or name) that was looked up.</summary>
    public string PackageId { get; } = packageId;
}

/// <summary>The package has no edit session in this process, and the operation needs one (404).</summary>
public sealed class PackageNotOpenException(string packageId)
    : InvalidOperationException($"Package '{packageId}' is not open: open it first.")
{
    /// <summary>The package id.</summary>
    public string PackageId { get; } = packageId;
}

/// <summary>Two or more packages share an id (a zip copied by hand): the id is ambiguous (409). Resolve with <c>PackageStore.AssignNewId</c>.</summary>
public sealed class DuplicatePackageIdException(string packageId, IReadOnlyList<string> files)
    : InvalidOperationException($"Package id '{packageId}' is used by several files ({string.Join(", ", files)}): give one of them a new id.")
{
    /// <summary>The ambiguous id.</summary>
    public string PackageId { get; } = packageId;

    /// <summary>The file names (<c>name.zip</c>) that share it.</summary>
    public IReadOnlyList<string> Files { get; } = files;
}

/// <summary>A package with that name (file) already exists (409).</summary>
public sealed class PackageNameConflictException(string name)
    : InvalidOperationException($"A package named '{name}' already exists.")
{
    /// <summary>The name in use.</summary>
    public string Name { get; } = name;
}

/// <summary>
/// The saved zip is not the one this edit session opened (409): <see cref="Conflict"/> is <c>modified</c> (changed on
/// disk since it was opened) or <c>deleted</c>. Save again with <c>force</c>, save as another package, or reload.
/// </summary>
public sealed class PackageConflictException(string conflict, DateTimeOffset? savedAt)
    : InvalidOperationException(conflict == "deleted"
        ? "The package file no longer exists."
        : "The package file was modified outside this edit session.")
{
    /// <summary><c>modified</c> or <c>deleted</c>.</summary>
    public string Conflict { get; } = conflict;

    /// <summary>When the file on disk was last written (null when it is gone).</summary>
    public DateTimeOffset? SavedAt { get; } = savedAt;
}

/// <summary>The package is open read-only (another process holds its lock, RN-08) or locked, and cannot be changed (423).</summary>
public sealed class PackageReadOnlyException(string message, string? lockedBy = null) : InvalidOperationException(message)
{
    /// <summary>Who holds the lock (<c>pid 123 on HOST</c>), when known.</summary>
    public string? LockedBy { get; } = lockedBy;
}

/// <summary>The edit session has unsaved changes and was closed without <c>discard</c> (409).</summary>
public sealed class PackageHasChangesException(string packageId)
    : InvalidOperationException($"Package '{packageId}' has unsaved changes: save them or close with discard.")
{
    /// <summary>The package id.</summary>
    public string PackageId { get; } = packageId;
}

/// <summary>The package is open in this process and the operation needs it closed (409).</summary>
public sealed class PackageOpenException(string packageId)
    : InvalidOperationException($"Package '{packageId}' is open: close it first.")
{
    /// <summary>The package id.</summary>
    public string PackageId { get; } = packageId;
}
