using AITaskAgent.Core.Abstractions;
using AITaskAgent.NugetLoader;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WorkflowDesigner.Core.Plugins;

/// <summary>Values of <see cref="PluginDto.State"/>.</summary>
public static class PluginStates
{
    /// <summary>Registered in this process.</summary>
    public const string Loaded = "loaded";

    /// <summary>Waiting for the user to approve it (nothing of it was loaded).</summary>
    public const string PendingTrust = "pending-trust";

    /// <summary>It could not be loaded: <see cref="PluginDto.Error"/> says why.</summary>
    public const string Error = "error";

    /// <summary>A change (another version, other content, a removal) takes effect when the application restarts.</summary>
    public const string RestartRequired = "restart-required";
}

/// <summary>Values of <see cref="PluginDto.Scope"/> and <see cref="PluginRootDto.Origin"/> (folder plugins).</summary>
public static class PluginScopes
{
    /// <summary>A configured folder (<c>WorkflowDesigner:PluginDirectories</c>, <c>--plugins</c>, <c>WORKFLOW_DESIGNER_PLUGINS</c>) or a folder installed by hand.</summary>
    public const string Explicit = "explicit";

    /// <summary><c>&lt;workspace&gt;/plugins</c>.</summary>
    public const string Workspace = "workspace";

    /// <summary><c>&lt;install dir&gt;/plugins</c>.</summary>
    public const string Install = "install";
}

/// <summary>A step type of a plugin.</summary>
/// <param name="Tag">The tag (<c>[StepTag]</c> or the full class name).</param>
/// <param name="Type">Full name of the class (empty when only the recorded tag is known).</param>
public sealed record PluginStepDto(
    [property: JsonPropertyName("tag")] string Tag,
    [property: JsonPropertyName("type")] string Type);

/// <summary>A hook, validator or result validator of a plugin.</summary>
/// <param name="Name">Registry name.</param>
/// <param name="Kind"><c>hook</c>, <c>validator</c> or <c>resultValidator</c>.</param>
/// <param name="Description">The attribute's description.</param>
public sealed record PluginHookDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("description")] string? Description = null);

/// <summary>A code and its message (the reason of an <c>error</c> state, or a warning of a plugin that loaded).</summary>
public sealed record PluginMessageDto(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message);

/// <summary>A plugin as <c>GET /api/plugins</c> and <c>GET /api/catalog</c> list it (architecture §25.9).</summary>
/// <param name="Id">Id (NuGet id, or the folder plugin's id).</param>
/// <param name="Version">Exact version recorded (the one the next start loads), or the one shown for a folder waiting for trust.</param>
/// <param name="Origin"><c>nuget</c> or <c>folder</c>.</param>
/// <param name="State"><see cref="PluginStates"/>.</param>
/// <param name="Scope">Folder plugins: <see cref="PluginScopes"/>; null for NuGet.</param>
/// <param name="Folder">Folder plugins: the folder (absolute).</param>
/// <param name="Sha512">NuGet: of the <c>.nupkg</c>; folder: of the whole tree; null when unknown.</param>
/// <param name="InstalledAtUtc">When it was recorded; null for a folder never approved.</param>
/// <param name="Description">Manifest description.</param>
/// <param name="Error">Why it is in state <c>error</c> (or <c>pending-trust</c>: <c>not-approved</c>); null otherwise.</param>
/// <param name="LoadedVersion">The version loaded in this process when it is not <paramref name="Version"/>.</param>
/// <param name="Steps">Its step types.</param>
/// <param name="Tools">Names of its tools (loaded plugins only).</param>
/// <param name="Hooks">Its hooks and validators.</param>
/// <param name="ResponseTypes">Names of its <c>[ResponseType]</c> schemas.</param>
/// <param name="HasTemplates">True when it brings a template source.</param>
/// <param name="ConfigurationSchema">JSON Schema of its section <c>Plugins.&lt;id&gt;</c> of <c>config.json</c> (secret fields carry <c>"x-secret": true</c>); loaded plugins only.</param>
/// <param name="RootSections">Sections of its settings lifted to the root of the engine's configuration.</param>
/// <param name="Warnings">Problems that did not stop it (<c>info-mismatch</c>, <c>legacy-manifest</c>…).</param>
/// <param name="Notes">For the record (NuGet notes, assemblies scanned…).</param>
public sealed record PluginDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("origin")] string Origin,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("scope")] string? Scope,
    [property: JsonPropertyName("folder")] string? Folder,
    [property: JsonPropertyName("sha512")] string? Sha512,
    [property: JsonPropertyName("installedAtUtc")] DateTimeOffset? InstalledAtUtc,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("error")] PluginMessageDto? Error,
    [property: JsonPropertyName("loadedVersion")] string? LoadedVersion,
    [property: JsonPropertyName("steps")] IReadOnlyList<PluginStepDto> Steps,
    [property: JsonPropertyName("tools")] IReadOnlyList<string> Tools,
    [property: JsonPropertyName("hooks")] IReadOnlyList<PluginHookDto> Hooks,
    [property: JsonPropertyName("responseTypes")] IReadOnlyList<string> ResponseTypes,
    [property: JsonPropertyName("hasTemplates")] bool HasTemplates,
    [property: JsonPropertyName("configurationSchema")] JsonObject? ConfigurationSchema,
    [property: JsonPropertyName("rootSections")] IReadOnlyList<string> RootSections,
    [property: JsonPropertyName("warnings")] IReadOnlyList<PluginMessageDto> Warnings,
    [property: JsonPropertyName("notes")] IReadOnlyList<string> Notes)
{
    /// <summary>
    /// The plugin's <c>IExtension</c>: the entry point (class name) and, once loaded, what its <c>Info()</c> declared, what <c>Register</c> really
    /// registered and the difference. Null for a plugin without an extension (loaded by type discovery).
    /// </summary>
    [JsonPropertyName("extension")] public PluginExtensionDto? Extension { get; init; }

    /// <summary>The script objects its extension registered (<c>host.&lt;name&gt;.&lt;method&gt;</c>; architecture §18.7); loaded plugins only.</summary>
    [JsonPropertyName("scriptObjects")] public IReadOnlyList<PluginScriptObjectDto> ScriptObjects { get; init; } = [];

    /// <summary>The JavaScript libraries of its <c>js/</c> folder (names); loaded plugins only.</summary>
    [JsonPropertyName("scriptLibraries")] public IReadOnlyList<string> ScriptLibraries { get; init; } = [];
}

/// <summary>The <c>IExtension</c> that drives a plugin and the comparison of its declaration with its registration.</summary>
/// <param name="Type">Full class name of the extension.</param>
/// <param name="Declared">What <c>Info()</c> announced (empty before the plugin is loaded: nothing of it runs before approval).</param>
/// <param name="Registered">What <c>Register</c> really registered.</param>
/// <param name="Missing">Declared and not registered.</param>
/// <param name="Extra">Registered and not declared.</param>
public sealed record PluginExtensionDto(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("declared")] IReadOnlyList<ExtensionEntry> Declared,
    [property: JsonPropertyName("registered")] IReadOnlyList<ExtensionEntry> Registered,
    [property: JsonPropertyName("missing")] IReadOnlyList<ExtensionEntry> Missing,
    [property: JsonPropertyName("extra")] IReadOnlyList<ExtensionEntry> Extra);

/// <summary>The plugin a step type comes from (<c>StepTypeDto.plugin</c>).</summary>
/// <param name="Id">Plugin id.</param>
/// <param name="Version">Exact version loaded in this process.</param>
/// <param name="Origin"><c>nuget</c> or <c>folder</c>.</param>
public sealed record PluginOriginDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("origin")] string Origin);

/// <summary>A problem of the registry file, of a plugin, or of a step type the catalog could not describe.</summary>
/// <param name="Id">The plugin (null for the registry file or a step of no plugin).</param>
/// <param name="Version">Its version, or null.</param>
/// <param name="Code">The loader's code (<c>store-corrupt</c>, <c>collision</c>, <c>not-approved</c>…) or <c>step-describe-failed</c>.</param>
/// <param name="Message">For the user.</param>
/// <param name="Folder">The folder of a folder plugin; the assembly name for <c>step-describe-failed</c>.</param>
/// <param name="Step">The step tag of <c>step-describe-failed</c>.</param>
public sealed record PluginProblemDto(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("folder")] string? Folder = null,
    [property: JsonPropertyName("step")] string? Step = null);

/// <summary>A folder searched for folder plugins.</summary>
/// <param name="Path">Absolute path.</param>
/// <param name="Origin"><see cref="PluginScopes"/>.</param>
public sealed record PluginRootDto(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("origin")] string Origin)
{
    /// <summary>True when the folder exists now (a root that does not exist yet is searched all the same).</summary>
    [JsonPropertyName("exists")]
    public bool Exists => Directory.Exists(Path);

    /// <summary>True for the legacy <c>&lt;workspace&gt;/extensions</c> root of the extension era (its <c>extension.json</c> is read as <c>plugin.json</c>, with a warning).</summary>
    [JsonPropertyName("legacy")]
    public bool Legacy { get; init; }
}

/// <summary>A package of the closure of a trust request.</summary>
public sealed record TrustDependencyDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("sha512")] string Sha512);

/// <summary>A trust request waiting for the user.</summary>
/// <param name="Id">The plugin.</param>
/// <param name="Version">The exact version: send it back in the approval (NuGet).</param>
/// <param name="Sha512">SHA-512 of the <c>.nupkg</c> or of the folder's tree: send it back as <c>approvedSha512</c>.</param>
/// <param name="Closure">Digest of the whole request: may be sent back as <c>approvedClosure</c>.</param>
/// <param name="Dependencies">The rest of the NuGet closure, with hashes (empty for a folder).</param>
/// <param name="Assemblies">File names of every managed assembly that may load.</param>
/// <param name="Kind"><c>install</c>, <c>update</c> or <c>changed</c>.</param>
/// <param name="AskedAtUtc">When it was asked.</param>
/// <param name="Origin"><c>nuget</c> or <c>folder</c>.</param>
/// <param name="Folder">The folder of a folder plugin (send it back to approve it); null for NuGet.</param>
/// <param name="Contributions">What it would bring (steps, tools, hooks…), read from metadata; null when not read.</param>
/// <param name="NativeLibraries">File names of the native libraries of the closure; null (absent) when there are none.</param>
public sealed record TrustRequestDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("sha512")] string Sha512,
    [property: JsonPropertyName("closure")] string Closure,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<TrustDependencyDto> Dependencies,
    [property: JsonPropertyName("assemblies")] IReadOnlyList<string> Assemblies,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("askedAtUtc")] DateTimeOffset AskedAtUtc,
    [property: JsonPropertyName("origin")] string Origin,
    [property: JsonPropertyName("folder")] string? Folder,
    [property: JsonPropertyName("contributions")] PluginContributions? Contributions,
    [property: JsonPropertyName("nativeLibraries")] IReadOnlyList<string>? NativeLibraries = null)
{
    /// <summary>The DTO of a pending request.</summary>
    public static TrustRequestDto From(PendingTrust pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        TrustRequest r = pending.Request;
        return new TrustRequestDto(
            r.Id, r.Version, r.Sha512, pending.Closure,
            [.. r.Dependencies.Select(d => new TrustDependencyDto(d.Id, d.Version, d.Sha512))],
            [.. r.Assemblies],
            r.Kind.ToString().ToLowerInvariant(),
            pending.AskedAtUtc,
            PluginIdentity.OriginText(r.Origin),
            r.Folder,
            r.Contributions,
            r.NativeLibraries.Count == 0 ? null : [.. r.NativeLibraries]);
    }
}

/// <summary>A step type registered by an install.</summary>
public sealed record RegisteredStepDto(
    [property: JsonPropertyName("tag")] string Tag,
    [property: JsonPropertyName("type")] string Type);

/// <summary>A step type an install left out (<c>not-public</c>, <c>generic</c>, <c>type-load-failed</c>…).</summary>
public sealed record SkippedStepDto(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("message")] string Message);

/// <summary>The loader's <see cref="LoadReport"/> as JSON.</summary>
public sealed record LoadReportDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("origin")] string Origin,
    [property: JsonPropertyName("folder")] string? Folder,
    [property: JsonPropertyName("approved")] bool Approved,
    [property: JsonPropertyName("recorded")] bool Recorded,
    [property: JsonPropertyName("registered")] IReadOnlyList<RegisteredStepDto> Registered,
    [property: JsonPropertyName("skipped")] IReadOnlyList<SkippedStepDto> Skipped,
    [property: JsonPropertyName("problems")] IReadOnlyList<PluginMessageDto> Problems,
    [property: JsonPropertyName("notes")] IReadOnlyList<string> Notes,
    [property: JsonPropertyName("restartRequired")] bool RestartRequired)
{
    /// <summary>The DTO of a report.</summary>
    public static LoadReportDto From(LoadReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return new LoadReportDto(
            report.Id, report.Version, PluginIdentity.OriginText(report.Origin), report.Folder, report.Approved, report.Recorded,
            [.. report.Registered.Select(s => new RegisteredStepDto(s.Tag, s.Type.FullName ?? s.Type.Name))],
            [.. report.Skipped.Select(s => new SkippedStepDto(s.Type, s.Reason, s.Message))],
            [.. report.Problems.Select(p => new PluginMessageDto(p.Code, p.Message))],
            [.. report.Notes],
            report.RestartRequired);
    }
}

/// <summary>What <see cref="PluginService.ListAsync"/> returns (<c>GET /api/plugins</c>).</summary>
/// <param name="Plugins">Recorded plugins and folders found in the roots that wait for trust or failed.</param>
/// <param name="Problems">Problems of <c>plugins.json</c> and of the last load of each plugin (start-up, rescan or install).</param>
/// <param name="Pending">Requests the trust policy refused and the user can still approve.</param>
/// <param name="Roots">Folders searched for folder plugins, in order (explicit, workspace, install).</param>
/// <param name="InstallDirectory">Folder of <c>plugins.json</c> and the NuGet locks (<c>&lt;data&gt;/plugins</c>).</param>
/// <param name="CacheDirectory">The NuGet cache the plugins are materialized from.</param>
/// <param name="RepositoryDirectory">The local repository of <c>.nupkg</c> files (<c>&lt;data&gt;/nuget-repo</c>), always a source.</param>
/// <param name="Sources">The NuGet sources an install reads, the local repository first.</param>
/// <param name="Offline">True when no remote (<c>https</c>) source is configured: installs read the local repository, folder sources and the cache.</param>
/// <param name="RestartRequired">True when something installed or removed only takes effect after a restart.</param>
public sealed record PluginListDto(
    [property: JsonPropertyName("plugins")] IReadOnlyList<PluginDto> Plugins,
    [property: JsonPropertyName("problems")] IReadOnlyList<PluginProblemDto> Problems,
    [property: JsonPropertyName("pending")] IReadOnlyList<TrustRequestDto> Pending,
    [property: JsonPropertyName("roots")] IReadOnlyList<PluginRootDto> Roots,
    [property: JsonPropertyName("installDirectory")] string InstallDirectory,
    [property: JsonPropertyName("cacheDirectory")] string CacheDirectory,
    [property: JsonPropertyName("repositoryDirectory")] string RepositoryDirectory,
    [property: JsonPropertyName("sources")] IReadOnlyList<string> Sources,
    [property: JsonPropertyName("offline")] bool Offline,
    [property: JsonPropertyName("restartRequired")] bool RestartRequired);

/// <summary>What <see cref="PluginService.InstallAsync"/> and <see cref="PluginService.InstallFolderAsync"/> did.</summary>
/// <param name="Report">The loader's report.</param>
/// <param name="Pending">The request left for the user to approve when the trust policy refused it; null otherwise.</param>
/// <param name="Installed">True when <c>plugins.json</c> now has the plugin at <see cref="LoadReport.Version"/> (loaded now, or for the next start).</param>
public sealed record PluginInstallResult(LoadReport Report, PendingTrust? Pending, bool Installed);

/// <summary>A dependency of a <c>.nupkg</c> of the local repository.</summary>
/// <param name="Id">Package id.</param>
/// <param name="Range">Version range, as the nuspec writes it.</param>
/// <param name="AvailableIn"><c>local-repository</c> when the repository has a version that satisfies it; null otherwise («sube también este .nupkg» unless another source has it).</param>
public sealed record NupkgDependencyDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("range")] string Range,
    [property: JsonPropertyName("availableIn")] string? AvailableIn = null);

/// <summary>What adding one <c>.nupkg</c> to the local repository did (<c>POST /api/plugins/files</c>): nothing is installed or loaded.</summary>
/// <param name="Id">Id read from the nuspec.</param>
/// <param name="Version">Normalized version read from the nuspec.</param>
/// <param name="Sha512">SHA-512 of the file (<c>sha512-&lt;base64&gt;</c>).</param>
/// <param name="Size">Bytes.</param>
/// <param name="AlreadyPresent">True when the repository already had these exact bytes.</param>
/// <param name="Dependencies">Its dependencies for the designer's framework.</param>
public sealed record AddNupkgResultDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("sha512")] string Sha512,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("alreadyPresent")] bool AlreadyPresent,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<NupkgDependencyDto> Dependencies)
{
    /// <summary>The DTO of an add.</summary>
    public static AddNupkgResultDto From(NupkgAddResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        NupkgInspection p = result.Package;
        return new AddNupkgResultDto(p.Id, p.Version, p.Sha512, p.Size, result.AlreadyPresent, [.. p.Dependencies.Select(d => new NupkgDependencyDto(d.Id, d.Range, d.AvailableIn))]);
    }
}

/// <summary>One file of a folder imported into the local repository: its result, or why it was refused.</summary>
/// <param name="File">The file name.</param>
/// <param name="Result">What adding it did; null when it was refused.</param>
/// <param name="Error">Why it was refused (<c>invalid_nupkg</c>, <c>package_conflict</c>, <c>too_large</c>); null when it was added.</param>
public sealed record AddNupkgFolderItemDto(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("result")] AddNupkgResultDto? Result,
    [property: JsonPropertyName("error")] PluginMessageDto? Error);

/// <summary>A package of the local repository (<c>GET /api/plugins/repo</c>).</summary>
public sealed record NupkgPackageDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("sha512")] string Sha512,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<NupkgDependencyDto> Dependencies);

/// <summary>The local repository of <c>.nupkg</c> files: its folder, its packages and the files that are not valid packages.</summary>
public sealed record NupkgRepositoryDto(
    [property: JsonPropertyName("directory")] string Directory,
    [property: JsonPropertyName("packages")] IReadOnlyList<NupkgPackageDto> Packages,
    [property: JsonPropertyName("problems")] IReadOnlyList<PluginMessageDto> Problems);
