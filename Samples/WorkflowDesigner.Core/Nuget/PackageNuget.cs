using AITaskAgent.NugetLoader;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Core.Nuget;

/// <summary>Where a package stands with its NuGet requirements (architecture §16.2).</summary>
public enum NugetStatus
{
    /// <summary>The package declares no NuGet packages.</summary>
    None,

    /// <summary>It declares some and has no lock file: nothing was restored.</summary>
    NotRestored,

    /// <summary>The lock file was made for other declarations.</summary>
    Stale,

    /// <summary>The lock matches the declarations.</summary>
    Ready
}

/// <summary>A package of the trust dialog: what a package would load, as the lock says (or as declared when there is no lock).</summary>
public sealed record NugetTrustItem(
    [property: System.Text.Json.Serialization.JsonPropertyName("id")] string Id,
    [property: System.Text.Json.Serialization.JsonPropertyName("version")] string Version,
    [property: System.Text.Json.Serialization.JsonPropertyName("hash")] string? Hash,
    [property: System.Text.Json.Serialization.JsonPropertyName("direct")] bool Direct);

/// <summary>What <see cref="PackageNuget.RestoreAsync(IReadOnlyList{NugetRequirement}, string?, bool, CancellationToken)"/> did.</summary>
/// <param name="Lock">The lock to keep in the package; null when the package declares no NuGet package.</param>
/// <param name="Resolved">True when versions were resolved again (the lock is new); false when the existing lock was only materialized.</param>
/// <param name="Notes">Messages: packages supplied by the host, conflicts with its versions.</param>
/// <param name="Packages">The packages now in the cache.</param>
public sealed record PackageRestoreOutcome(NugetLock? Lock, bool Resolved, IReadOnlyList<NugetNote> Notes, IReadOnlyList<NugetMaterializedPackage> Packages);

/// <summary>The NuGet situation of a package: declarations, lock and status.</summary>
public sealed record PackageNugetState(IReadOnlyList<NugetRequirement> Requires, NugetLock? Lock, NugetStatus Status, IReadOnlyList<string> Problems);

/// <summary>
/// The NuGet side of a package for the shared designer Core (so the CLI and the Web behave the same): reads its declarations and lock,
/// restores them with the one <see cref="NugetResolver"/> and gives the environment a C# unit compiles and loads against. A run or a
/// validation only <see cref="EnvironmentAsync"/>: nothing resolves ranges at run time.
/// </summary>
public sealed class PackageNuget(WorkflowDesignerOptions options)
{
    private readonly NugetResolver _resolver = new();

    /// <summary>The options of the resolver for this workspace: private cache in <c>&lt;data&gt;/nuget</c>, the configured sources.</summary>
    public NugetOptions ResolverOptions(bool allowNetwork) => new()
    {
        CacheDirectory = options.NuGetCacheDirectory is { Length: > 0 } cache ? Path.GetFullPath(cache) : Path.Combine(options.ResolveDataDirectory(), "nuget"),
        Sources = [.. options.NuGetSources],
        AllowNetwork = allowNetwork
    };

    /// <summary>The sources configured for this workspace.</summary>
    public IReadOnlyList<string> Sources => options.NuGetSources;

    /// <summary>The declarations of a manifest (empty when it has none).</summary>
    public static IReadOnlyList<NugetRequirement> RequirementsOf(PackageManifest manifest) => manifest.Requires?.Nuget ?? [];

    /// <summary>Declarations, lock and status of <paramref name="package"/>.</summary>
    public static PackageNugetState Describe(IPackageFolder package) => Describe(package.Manifest, package.Workspace.ReadNugetLock());

    /// <summary>Declarations, lock and status of a package given its manifest and the text of its lock file (null when it has none).</summary>
    public static PackageNugetState Describe(PackageManifest manifest, string? lockText)
    {
        IReadOnlyList<NugetRequirement> requires = RequirementsOf(manifest);
        NugetLock? lockFile = null;
        List<string> problems = [.. NugetRequirement.Problems(requires)];
        try
        {
            if (lockText != null)
            {
                lockFile = NugetLock.Parse(lockText);
            }
        }
        catch (System.Text.Json.JsonException ex)
        {
            problems.Add($"{PackageFormat.NugetLockEntry} cannot be read: {ex.Message}");
        }

        NugetStatus status = requires.Count == 0
            ? NugetStatus.None
            : lockFile == null ? NugetStatus.NotRestored : lockFile.Matches(requires) ? NugetStatus.Ready : NugetStatus.Stale;
        return new PackageNugetState(requires, lockFile, status, problems);
    }

    /// <summary>
    /// What the trust dialog lists for a package (architecture §16.4): the packages of the lock when it matches the declarations, else the declarations
    /// themselves (without hash).
    /// </summary>
    public static IReadOnlyList<NugetTrustItem> TrustItems(IReadOnlyList<NugetRequirement> requires, string? lockText)
    {
        if (requires.Count == 0)
        {
            return [];
        }

        try
        {
            if (lockText != null && NugetLock.Parse(lockText) is { } lockFile && lockFile.Matches(requires))
            {
                return [.. lockFile.Packages.Select(p => new NugetTrustItem(p.Id, p.Version, p.Hash, p.Direct)).OrderBy(i => i.Id, StringComparer.OrdinalIgnoreCase)];
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // An unreadable lock counts as no lock.
        }

        return [.. requires.Select(r => new NugetTrustItem(r.Id.Trim(), r.Version.Trim(), null, true)).OrderBy(i => i.Id, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// The one restore both hosts use: when the package already has a lock for exactly these declarations (and <paramref name="force"/> is false) the lock
    /// is only materialized (a missing package is fetched by its pinned hash); otherwise the declarations are resolved again. The caller keeps the lock.
    /// </summary>
    /// <exception cref="NugetException">A declaration is not valid, or see <see cref="NugetResolver"/>.</exception>
    public async Task<PackageRestoreOutcome> RestoreAsync(IReadOnlyList<NugetRequirement> requires, string? lockText, bool force, CancellationToken cancellationToken = default)
    {
        if (NugetRequirement.Problems(requires) is { Count: > 0 } problems)
        {
            throw new NugetException(string.Join(" ", problems)) { Code = "invalid" };
        }

        if (requires.Count == 0)
        {
            return new PackageRestoreOutcome(null, false, [], []);
        }

        NugetLock? existing = null;
        try
        {
            existing = lockText == null ? null : NugetLock.Parse(lockText);
        }
        catch (System.Text.Json.JsonException)
        {
            // Unreadable: resolved again below.
        }

        if (existing != null && existing.Matches(requires) && !force)
        {
            NugetEnvironment environment = await _resolver.MaterializeAsync(existing, ResolverOptions(allowNetwork: true), cancellationToken);
            return new PackageRestoreOutcome(existing, false, environment.Notes, environment.Packages);
        }

        NugetRestoreResult restored = await _resolver.RestoreAsync(requires, ResolverOptions(allowNetwork: true), cancellationToken);
        return new PackageRestoreOutcome(restored.Lock, true, restored.Notes, restored.Environment.Packages);
    }

    /// <summary>
    /// Resolves the declarations of <paramref name="requirements"/> and fills the cache. The caller saves the lock (and the declarations)
    /// into the package; restoring is the only operation that reaches the network, so the host asks for trust first.
    /// </summary>
    /// <exception cref="NugetException">See <see cref="NugetResolver.RestoreAsync"/>.</exception>
    public Task<NugetRestoreResult> RestoreAsync(IReadOnlyList<NugetRequirement> requirements, CancellationToken cancellationToken = default)
        => _resolver.RestoreAsync(requirements, ResolverOptions(allowNetwork: true), cancellationToken);

    /// <summary>
    /// What the C# unit of <paramref name="package"/> compiles and loads against: its locked packages from the cache (downloaded by hash
    /// when <paramref name="allowNetwork"/> and a source has them). <see cref="NugetEnvironment.Empty"/> when the package has none.
    /// </summary>
    /// <exception cref="NugetException"><c>not_restored</c>, <c>stale_lock</c>, or what <see cref="NugetResolver.MaterializeAsync"/> throws.</exception>
    public async Task<NugetEnvironment> EnvironmentAsync(IPackageFolder package, bool allowNetwork, CancellationToken cancellationToken = default)
    {
        PackageNugetState state = Describe(package);
        switch (state.Status)
        {
            case NugetStatus.None:
                return NugetEnvironment.Empty;
            case NugetStatus.NotRestored:
                throw new NugetException(
                    $"The package needs NuGet packages ({string.Join(", ", state.Requires.Select(r => r.Id))}) that were never restored: restore them first.") { Code = "not_restored" };
            case NugetStatus.Stale:
                throw new NugetException("The NuGet lock of the package is out of date (its requirements changed): restore it again.") { Code = "stale_lock" };
        }

        if (state.Problems.Count > 0)
        {
            throw new NugetException(string.Join(" ", state.Problems)) { Code = "invalid" };
        }

        return await _resolver.MaterializeAsync(state.Lock!, ResolverOptions(allowNetwork), cancellationToken);
    }
}
