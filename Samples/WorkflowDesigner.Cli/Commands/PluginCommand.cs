using AITaskAgent.NugetLoader;
using NuGet.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Plugins;

namespace WorkflowDesigner.Cli.Commands;

/// <summary>
/// <c>plugin list | info | install | remove | rescan | verify | trust | repo</c> (architecture §25.11): the plugins of the designer, NuGet or folder.
/// Loading a plugin executes its code with the permissions of the process of whoever runs a step of it, so what would be loaded is always shown
/// first (hashes included) and only <c>--trust</c> (install) or <c>plugin trust</c> approves it. Plugins are recorded in <c>&lt;data&gt;/plugins</c>; the
/// <c>.nupkg</c> files the user adds live in the local repository <c>&lt;data&gt;/nuget-repo</c>, always a source of the plugins.
/// </summary>
internal static class PluginCommand
{
    private const string Usage = """
        plugin list [--plugins <dir>]... [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
                plugin info <id | folder | file.nupkg> [--plugins <dir>]... [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
                plugin install <id> [--version <version | range>] [--trust] [--nuget-source <folder|url>]... [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
                plugin install --file <x.nupkg> [--trust] [--nuget-source <folder|url>]... [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
                plugin install --folder <dir> [--id <id>] [--trust] [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
                plugin remove <id> [--data <dir>] [--workspace <dir>] [--json]
                plugin rescan [--plugins <dir>]... [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
                plugin verify <folder | file.nupkg>
                plugin trust <id | folder> [--plugins <dir>]... [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
                plugin repo add <file.nupkg | folder> [--data <dir>] [--workspace <dir>] [--json]
                plugin repo list [--data <dir>] [--workspace <dir>] [--json]
                plugin repo remove <id> --version <version> [--data <dir>] [--workspace <dir>] [--json]
        """;

    private static readonly OptionSpec[] Options =
    [
        new("version", true), new("trust", false), new("json", false), new("data", true), new("workspace", true), new("file", true), new("folder", true),
        new("id", true), PluginSummary.Option, new("nuget-source", true, null, true), new("nuget-cache", true)
    ];

    private static readonly JsonSerializerOptions Pretty = new(WorkflowJson.Options) { WriteIndented = true };

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested || parsed.Positionals.Count == 0)
        {
            await stdout.WriteLineAsync(Help.ForCommand(Usage));
            return parsed.HelpRequested ? ExitCodes.Success : ExitCodes.Usage;
        }

        var action = parsed.Positionals[0];
        var rest = parsed.Positionals.Skip(1).ToList();
        if (action == "repo")
        {
            return await RepoAsync(parsed, rest, stdout, stderr, cancellation);
        }

        string[] allowed = action switch
        {
            "list" => ["plugins", "json", "data", "workspace", "nuget-cache"],
            "info" => ["plugins", "json", "data", "workspace", "nuget-cache"],
            "install" => ["version", "trust", "json", "data", "workspace", "nuget-source", "nuget-cache", "file", "folder", "id"],
            "remove" => ["json", "data", "workspace"],
            "rescan" => ["plugins", "json", "data", "workspace", "nuget-cache"],
            "verify" => [],
            "trust" => ["plugins", "json", "data", "workspace", "nuget-cache"],
            _ => throw new UsageException($"Unknown plugin action '{action}' (list, info, install, remove, rescan, verify, trust, repo).")
        };
        RejectMisplaced(parsed, allowed, $"plugin {action}");

        switch (action)
        {
            case "list":
            case "rescan":
                return rest.Count != 0
                    ? throw new UsageException($"plugin {action} takes no arguments.")
                    : await ListAsync(parsed, rescan: action == "rescan", stdout, cancellation);
            case "install":
                return await InstallAsync(parsed, rest, stdout, stderr, cancellation);
            default:
                break;
        }

        if (rest.Count != 1)
        {
            throw new UsageException($"plugin {action} needs exactly one {(action == "remove" ? "plugin id" : action == "verify" ? "folder or .nupkg" : action == "trust" ? "plugin id or folder" : "plugin id, folder or .nupkg")}.");
        }

        return action switch
        {
            "info" => await InfoAsync(rest[0], parsed, stdout, stderr, cancellation),
            "verify" => await VerifyAsync(rest[0], stdout, stderr),
            "trust" => await TrustAsync(rest[0], parsed, stdout, stderr, cancellation),
            _ => await RemoveAsync(rest[0], parsed, stdout, stderr, cancellation)
        };
    }

    private static void RejectMisplaced(CliArguments parsed, string[] allowed, string command)
    {
        foreach (var option in Options.Select(o => o.Name).Where(o => parsed.Has(o) && !allowed.Contains(o)))
        {
            throw new UsageException($"Option '--{option}' does not apply to '{command}'.");
        }
    }

    private static CliHost Open(CliArguments parsed, ITrustPolicy trust, bool withSources = false)
        => CliHost.Open(
            parsed.Get("workspace"), parsed.Get("data"), key: null, withSources ? parsed.GetAll("nuget-source") : null, parsed.Get("nuget-cache"),
            parsed.GetAll("plugins"), scriptRoots: null, pluginTrust: trust);

    // ── list / rescan ───────────────────────────────────────────────────────

    private static async Task<int> ListAsync(CliArguments parsed, bool rescan, TextWriter stdout, CancellationToken cancellation)
    {
        // Loading with no approval is what shows a plugin that is no longer the approved one (it stays unloaded and is listed as pending), and
        // what finds the folders of the roots that were never approved. Nothing is recorded: NeverTrust.
        await using var host = Open(parsed, NeverTrust.Instance);
        var service = host.Plugins!;
        var reports = await service.LoadAsync(cancellation);
        var list = await service.ListAsync(cancellation);
        var neverApproved = list.Plugins.Where(p => p.InstalledAtUtc == null).Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A folder never approved waits for the user: it is listed, it is not a failure. A recorded plugin that cannot load is.
        var failures = list.Problems.Where(p => !CliPluginCodes.Warnings.Contains(p.Code) && !(p.Code == "not-approved" && p.Id != null && neverApproved.Contains(p.Id))).ToList();
        var exit = failures.Count == 0 ? ExitCodes.Success : ExitCodes.ValidationFailed;

        if (rescan)
        {
            var found = list.Plugins.Where(p => p.InstalledAtUtc == null).ToList();
            if (parsed.Has("json"))
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(new { roots = list.Roots, found, reports = reports.Select(LoadReportDto.From), pending = list.Pending, problems = failures }, Pretty));
                return found.Any(p => p.State == PluginStates.Error) ? ExitCodes.ValidationFailed : ExitCodes.Success;
            }

            await stdout.WriteLineAsync($"searched: {(list.Roots.Count == 0 ? "(no folders)" : string.Join("; ", list.Roots.Select(r => $"{r.Path}{(r.Exists ? string.Empty : " (does not exist)")}")))}");
            if (found.Count == 0)
            {
                await stdout.WriteLineAsync("no new folder plugin found.");
            }

            foreach (var plugin in found)
            {
                await stdout.WriteLineAsync($"{plugin.Id} {plugin.Version}  [{plugin.Scope}]  {plugin.State.ToUpperInvariant()}  steps: {(plugin.Steps.Count == 0 ? "(none)" : string.Join(", ", plugin.Steps.Select(s => s.Tag)))}");
                await stdout.WriteLineAsync($"    {plugin.Folder}");
                if (plugin.Error != null)
                {
                    await stdout.WriteLineAsync($"    {plugin.Error.Code}: {plugin.Error.Message}");
                }
            }

            foreach (var request in list.Pending)
            {
                await stdout.WriteLineAsync($"  approve: {PluginSupport.ApproveCommand(request)}");
            }

            return found.Any(p => p.State == PluginStates.Error) ? ExitCodes.ValidationFailed : ExitCodes.Success;
        }

        if (parsed.Has("json"))
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(list, Pretty));
            return exit;
        }

        await stdout.WriteLineAsync($"folder: {service.LoaderOptions.InstallDirectory}");
        await stdout.WriteLineAsync($"repository: {list.RepositoryDirectory}");
        await stdout.WriteLineAsync($"sources: {string.Join("; ", list.Sources)}{(list.Offline ? " (no remote source: offline)" : string.Empty)}");
        await stdout.WriteLineAsync($"searched: {(list.Roots.Count == 0 ? "(no folders)" : string.Join("; ", list.Roots.Select(r => r.Path)))}");
        if (list.Plugins.Count == 0)
        {
            await stdout.WriteLineAsync("no plugin installed.");
        }

        foreach (var plugin in list.Plugins)
        {
            var steps = plugin.Steps.Count == 0 ? "(none)" : string.Join(", ", plugin.Steps.Select(s => s.Tag));
            var hash = plugin.Sha512 == null ? "(not recorded)" : NugetSummary.Short(plugin.Sha512);
            var when = plugin.InstalledAtUtc is { } at ? $"installed {at:yyyy-MM-dd HH:mm}Z" : "not installed";
            var where = plugin.Origin == "folder" ? $"folder, {plugin.Scope}" : "nuget";
            await stdout.WriteLineAsync($"{plugin.Id} {plugin.Version}  [{where}]  sha512 {hash}  {when}  {(plugin.State == PluginStates.Loaded ? "loaded" : plugin.State.ToUpperInvariant())}  steps: {steps}");
            if (plugin.Folder != null)
            {
                await stdout.WriteLineAsync($"    {plugin.Folder}");
            }
        }

        foreach (var problem in failures)
        {
            var who = problem.Id == null ? "install file" : $"{problem.Id} {problem.Version}";
            await stdout.WriteLineAsync($"PROBLEM ({problem.Code}) [{who}]: {problem.Message}");
        }

        foreach (var request in list.Pending)
        {
            await stdout.WriteLineAsync("waiting for approval (not loaded):");
            await PluginSupport.WriteRequestAsync(stdout, request);
            await stdout.WriteLineAsync($"  approve: {PluginSupport.ApproveCommand(request)}");
        }

        return exit;
    }

    // ── info ────────────────────────────────────────────────────────────────

    private static async Task<int> InfoAsync(string target, CliArguments parsed, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        if (Directory.Exists(target))
        {
            return await InfoFolderAsync(Path.GetFullPath(target), parsed.Has("json"), stdout);
        }

        if (target.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) && File.Exists(target))
        {
            return await InfoNupkgAsync(Path.GetFullPath(target), parsed.Has("json"), stdout, stderr);
        }

        await using var host = Open(parsed, NeverTrust.Instance);
        await host.Plugins!.LoadAsync(cancellation);
        var plugin = host.Plugins.Describe().Plugins.FirstOrDefault(p => string.Equals(p.Id, target, StringComparison.OrdinalIgnoreCase));
        if (plugin == null)
        {
            throw new UsageException($"'{target}' is not an existing folder or .nupkg and no plugin with that id is installed or waiting in the plugin folders.");
        }

        if (parsed.Has("json"))
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(plugin, Pretty));
            return ExitCodes.Success;
        }

        await stdout.WriteLineAsync($"{plugin.Id} {plugin.Version}  ({plugin.Origin}{(plugin.Scope != null ? ", " + plugin.Scope : string.Empty)})  {plugin.State}");
        if (plugin.Folder != null)
        {
            await stdout.WriteLineAsync($"  folder:     {plugin.Folder}");
        }

        await stdout.WriteLineAsync($"  sha512:     {plugin.Sha512 ?? "(not recorded)"}");
        if (!string.IsNullOrWhiteSpace(plugin.Description))
        {
            await stdout.WriteLineAsync($"  description: {plugin.Description}");
        }

        if (plugin.Extension is { } extension)
        {
            await stdout.WriteLineAsync($"  extension:  {extension.Type}  (Info: {extension.Declared.Count} declared, {extension.Registered.Count} registered, {extension.Missing.Count + extension.Extra.Count} different)");
        }

        await stdout.WriteLineAsync($"  steps:      {(plugin.Steps.Count == 0 ? "(none)" : string.Join(", ", plugin.Steps.Select(s => s.Tag)))}");
        await stdout.WriteLineAsync($"  tools:      {(plugin.Tools.Count == 0 ? "(none)" : string.Join(", ", plugin.Tools))}");
        await stdout.WriteLineAsync($"  hooks:      {(plugin.Hooks.Count == 0 ? "(none)" : string.Join(", ", plugin.Hooks.Select(h => h.Name)))}");
        await stdout.WriteLineAsync($"  response types: {(plugin.ResponseTypes.Count == 0 ? "(none)" : string.Join(", ", plugin.ResponseTypes))}");
        await stdout.WriteLineAsync($"  templates:  {(plugin.HasTemplates ? "yes" : "no")}");
        await stdout.WriteLineAsync($"  settings:   {(plugin.ConfigurationSchema != null ? "Plugins." + plugin.Id : "(none)")}{(plugin.RootSections.Count > 0 ? "  root sections: " + string.Join(", ", plugin.RootSections) : string.Empty)}");
        if (plugin.Error != null)
        {
            await stdout.WriteLineAsync($"  {plugin.Error.Code}: {plugin.Error.Message}");
        }

        foreach (var warning in plugin.Warnings)
        {
            await stdout.WriteLineAsync($"  warning ({warning.Code}): {warning.Message}");
        }

        return ExitCodes.Success;
    }

    private static async Task<int> InfoFolderAsync(string folder, bool json, TextWriter stdout)
    {
        var inspection = PluginLoader.InspectFolder(folder);
        var stopping = inspection.Problems.Where(p => !CliPluginCodes.Warnings.Contains(p.Code)).ToList();
        if (json)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new
            {
                origin = "folder",
                folder = inspection.Folder,
                manifest = inspection.Manifest,
                sha512 = inspection.Tree?.Sha512,
                contributions = inspection.Contributions,
                problems = inspection.Problems
            }, Pretty));
            return stopping.Count == 0 ? ExitCodes.Success : ExitCodes.ValidationFailed;
        }

        if (inspection.Manifest is { } manifest)
        {
            await stdout.WriteLineAsync($"{manifest.Id} {manifest.Version}  (contract {manifest.Contract}, {manifest.Source})");
            await stdout.WriteLineAsync($"  folder:     {inspection.Folder}");
            await stdout.WriteLineAsync($"  sha512:     {inspection.Tree?.Sha512 ?? "(not hashed)"}");
            await stdout.WriteLineAsync($"  assemblies: {string.Join(", ", manifest.Assemblies.Select(Path.GetFileName))}");
            if (!string.IsNullOrWhiteSpace(manifest.Description))
            {
                await stdout.WriteLineAsync($"  description: {manifest.Description}");
            }
        }

        if (inspection.Contributions is { } contributions)
        {
            if (contributions.Extension is { } extension)
            {
                await stdout.WriteLineAsync($"  extension:  {extension.TypeName}  (runs only after approval)");
            }

            await stdout.WriteLineAsync($"  steps:      {(contributions.Steps.Count == 0 ? "(none)" : string.Join(", ", contributions.Steps.Select(s => s.Tag)))}");
            await stdout.WriteLineAsync($"  hooks:      {(contributions.Hooks.Count == 0 ? "(none)" : string.Join(", ", contributions.Hooks.Select(h => h.Name)))}");
        }

        foreach (var problem in inspection.Problems)
        {
            var stops = !CliPluginCodes.Warnings.Contains(problem.Code);
            await stdout.WriteLineAsync($"{(stops ? "NOT LOADABLE" : "warning")} ({problem.Code}): {problem.Message}");
        }

        return stopping.Count == 0 ? ExitCodes.Success : ExitCodes.ValidationFailed;
    }

    private static async Task<int> InfoNupkgAsync(string file, bool json, TextWriter stdout, TextWriter stderr)
    {
        NupkgInspection package;
        try
        {
            package = LocalNupkgRepository.Inspect(file);
        }
        catch (NupkgException ex)
        {
            await stderr.WriteLineAsync($"error: {ex.Code}: {ex.Message}");
            return ExitCodes.ValidationFailed;
        }

        if (json)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new
            {
                origin = "nuget",
                file = package.Path,
                id = package.Id,
                version = package.Version,
                sha512 = package.Sha512,
                size = package.Size,
                dependencies = package.Dependencies.Select(d => new { id = d.Id, range = d.Range })
            }, Pretty));
            return ExitCodes.Success;
        }

        await stdout.WriteLineAsync($"{package.Id} {package.Version}  (nuget)");
        await stdout.WriteLineAsync($"  file:         {package.Path}");
        await stdout.WriteLineAsync($"  sha512:       {package.Sha512}");
        await stdout.WriteLineAsync($"  size:         {package.Size} bytes");
        await stdout.WriteLineAsync(package.Dependencies.Count == 0
            ? "  dependencies: (none)"
            : $"  dependencies: {string.Join(", ", package.Dependencies.Select(d => $"{d.Id} {d.Range}"))}");
        return ExitCodes.Success;
    }

    // ── verify ──────────────────────────────────────────────────────────────

    private static async Task<int> VerifyAsync(string target, TextWriter stdout, TextWriter stderr)
    {
        if (Directory.Exists(target))
        {
            var folder = Path.GetFullPath(target);
            var inspection = PluginLoader.InspectFolder(folder);
            var stopping = inspection.Problems.Where(p => !CliPluginCodes.Warnings.Contains(p.Code)).ToList();
            foreach (var problem in inspection.Problems)
            {
                await stderr.WriteLineAsync($"{(stopping.Contains(problem) ? "error" : "note")}: {problem.Code}: {problem.Message}");
            }

            if (stopping.Count > 0 || inspection.Manifest == null)
            {
                return ExitCodes.ValidationFailed;
            }

            await stdout.WriteLineAsync($"{folder}: valid ({inspection.Manifest.Id} {inspection.Manifest.Version})");
            return ExitCodes.Success;
        }

        if (target.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) && File.Exists(target))
        {
            try
            {
                var package = LocalNupkgRepository.Inspect(Path.GetFullPath(target));
                await stdout.WriteLineAsync($"{target}: valid ({package.Id} {package.Version})");
                return ExitCodes.Success;
            }
            catch (NupkgException ex)
            {
                await stderr.WriteLineAsync($"error: {ex.Code}: {ex.Message}");
                return ExitCodes.ValidationFailed;
            }
        }

        throw new UsageException($"'{target}' is not an existing plugin folder or .nupkg file.");
    }

    // ── install / trust ─────────────────────────────────────────────────────

    private static async Task<int> InstallAsync(CliArguments parsed, List<string> rest, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        var file = parsed.Get("file");
        var folder = parsed.Get("folder");
        if (file != null && folder != null)
        {
            throw new UsageException("plugin install takes one of <id>, --file or --folder.");
        }

        if (file != null || folder != null)
        {
            if (rest.Count != 0)
            {
                throw new UsageException($"plugin install --{(file != null ? "file" : "folder")} takes no plugin id (it is read from {(file != null ? "the nuspec" : "the folder; --id names a folder without manifest")}).");
            }

            if (file != null)
            {
                RejectMisplaced(parsed, ["file", "trust", "json", "data", "workspace", "nuget-source", "nuget-cache"], "plugin install --file");
                return await InstallFileAsync(file, parsed, stdout, stderr, cancellation);
            }

            RejectMisplaced(parsed, ["folder", "id", "trust", "json", "data", "workspace", "nuget-cache"], "plugin install --folder");
            return await InstallFolderAsync(folder!, parsed, stdout, stderr, cancellation);
        }

        if (rest.Count != 1)
        {
            throw new UsageException("plugin install needs exactly one plugin id (or --file <x.nupkg>, or --folder <dir>).");
        }

        RejectMisplaced(parsed, ["version", "trust", "json", "data", "workspace", "nuget-source", "nuget-cache"], "plugin install <id>");
        return await InstallNugetAsync(rest[0].Trim(), parsed, stdout, stderr, cancellation);
    }

    private static async Task<int> InstallNugetAsync(string id, CliArguments parsed, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        var version = parsed.Get("version")?.Trim();
        var trust = InstallTrust.ForId(id, parsed.Has("trust"));
        await using var host = Open(parsed, trust, withSources: true);
        var service = host.Plugins!;
        if (string.IsNullOrEmpty(version))
        {
            // Nothing declares the version here, and «the latest» would be a floating one, which the loader does not accept: the local repository is
            // the only place where «the version that is there» is a known thing.
            version = service.ListRepository().Packages
                .Where(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
                .Select(p => NuGetVersion.Parse(p.Version)).OrderDescending().FirstOrDefault()?.ToNormalizedString();
            if (version == null)
            {
                throw new UsageException("plugin install needs --version <version | range> (an exact version or a NuGet range; floating versions are not allowed), unless the local repository has the package.");
            }
        }

        if (new NugetRequirement(id, version).Problem() is { } invalid)
        {
            throw new UsageException(invalid);
        }

        // What is installed loads first (never approved by this command): a tag that another installed plugin has is a clash at install.
        await PluginSupport.LoadAsync(service, stderr);
        trust.Armed = true;
        PluginInstallResult result;
        try
        {
            result = await service.InstallAsync(id, version, cancellationToken: cancellation);
        }
        finally
        {
            trust.Armed = false;
        }

        return await FinishInstallAsync(result, $"{id} {version}", parsed.Has("json"), stdout, stderr);
    }

    private static async Task<int> InstallFileAsync(string file, CliArguments parsed, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        NupkgInspection package;
        try
        {
            package = LocalNupkgRepository.Inspect(Path.GetFullPath(file));
        }
        catch (NupkgException ex)
        {
            throw new UsageException($"'{file}' is not a valid .nupkg ({ex.Code}): {ex.Message}");
        }

        // --trust approves this file's bytes only: a request with the same id and other content (a copy the cache or an installed lock already
        // has) is never approved by it.
        var trust = InstallTrust.ForFile(package.Id, package.Sha512, parsed.Has("trust"));
        await using var host = Open(parsed, trust, withSources: true);
        var service = host.Plugins!;
        await PluginSupport.LoadAsync(service, stderr);

        // The file goes into the local repository (the loader reads it from there, like from any source), with or without --trust: copying it loads
        // and records nothing. Id and version are the nuspec's, never the file's name.
        AddNupkgResultDto added;
        try
        {
            added = await service.AddNupkgFileAsync(Path.GetFullPath(file), cancellation);
        }
        catch (NupkgException ex)
        {
            throw new UsageException($"'{file}' was not added to the local repository ({ex.Code}): {ex.Message}");
        }

        if (!parsed.Has("json"))
        {
            await stdout.WriteLineAsync(added.AlreadyPresent
                ? $"{added.Id} {added.Version} is already in the local repository ({service.Repository.Folder})."
                : $"added {added.Id} {added.Version} to the local repository ({service.Repository.Folder}).");
        }

        trust.Armed = true;
        PluginInstallResult result;
        try
        {
            result = await service.InstallAsync(added.Id, added.Version, cancellationToken: cancellation);
        }
        finally
        {
            trust.Armed = false;
        }

        // What would be (or was) installed must be this file, byte for byte (the repository refuses a known conflict; this is the last word).
        string? other = result.Pending is { } pending && pending.Request.Sha512 != added.Sha512 ? pending.Request.Sha512
            : result.Installed && service.FindInstalled(added.Id) is { } recorded && recorded.Sha512 != added.Sha512 ? recorded.Sha512 : null;
        if (other != null)
        {
            await stderr.WriteLineAsync(
                $"error: '{file}' is not what would be installed: {added.Id} {added.Version} resolves to other content ({NugetSummary.Short(other)}, the file is {NugetSummary.Short(added.Sha512)}). " +
                "Give the package another version, or remove the plugin and delete that copy from the NuGet cache first.");
            return ExitCodes.ValidationFailed;
        }

        return await FinishInstallAsync(result, $"{added.Id} {added.Version}", parsed.Has("json"), stdout, stderr);
    }

    private static async Task<int> InstallFolderAsync(string folder, CliArguments parsed, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        if (!Directory.Exists(folder))
        {
            throw new UsageException($"Folder '{folder}' does not exist.");
        }

        var full = Path.GetFullPath(folder);
        var trust = InstallTrust.ForFolder(full, parsed.Has("trust"));
        await using var host = Open(parsed, trust);
        var service = host.Plugins!;
        await PluginSupport.LoadAsync(service, stderr);
        trust.Armed = true;
        PluginInstallResult result;
        try
        {
            result = await service.InstallFolderAsync(full, parsed.Get("id")?.Trim(), cancellationToken: cancellation);
        }
        finally
        {
            trust.Armed = false;
        }

        return await FinishInstallAsync(result, full, parsed.Has("json"), stdout, stderr);
    }

    /// <summary>
    /// <c>plugin trust &lt;id | folder&gt;</c>: approves a folder plugin and records it. The folder is the path given, or the one of the plugin with that id that
    /// the plugin roots hold; the command is the user's approval, and it prints the content it approved (hashes included).
    /// </summary>
    private static async Task<int> TrustAsync(string target, CliArguments parsed, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        string? folder = Directory.Exists(target) ? Path.GetFullPath(target) : null;
        var trust = new InstallTrust(r => folder != null && r.Origin == PluginOrigin.Folder && r.Folder != null
            && string.Equals(Path.TrimEndingDirectorySeparator(r.Folder), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase), allow: true);
        await using var host = Open(parsed, trust);
        var service = host.Plugins!;
        await PluginSupport.LoadAsync(service, stderr);
        if (folder == null)
        {
            var plugin = service.Describe().Plugins.FirstOrDefault(p => p.Origin == "folder" && p.Folder != null && string.Equals(p.Id, target, StringComparison.OrdinalIgnoreCase));
            folder = plugin?.Folder ?? throw new UsageException(
                $"'{target}' is not an existing folder and the plugin folders ({string.Join("; ", service.Roots.Select(r => r.Path))}) hold no folder plugin with that id: see 'plugin list'.");
            if (plugin!.State == PluginStates.Loaded)
            {
                await stdout.WriteLineAsync($"{plugin.Id} {plugin.Version} is already approved and loaded.");
                return ExitCodes.Success;
            }
        }

        trust.Armed = true;
        PluginInstallResult result;
        try
        {
            result = await service.InstallFolderAsync(folder, cancellationToken: cancellation);
        }
        finally
        {
            trust.Armed = false;
        }

        if (result.Installed && !parsed.Has("json"))
        {
            var sha = service.FindInstalled(result.Report.Id)?.Sha512;
            await stdout.WriteLineAsync($"approved {result.Report.Id} {result.Report.Version} ({folder}, sha512 {sha ?? "(unknown)"})");
        }

        return await FinishInstallAsync(result, folder, parsed.Has("json"), stdout, stderr);
    }

    private static async Task<int> FinishInstallAsync(PluginInstallResult result, string label, bool json, TextWriter stdout, TextWriter stderr)
    {
        var report = LoadReportDto.From(result.Report);
        var pending = result.Pending == null ? null : TrustRequestDto.From(result.Pending);
        var approvalRequired = !result.Installed && pending != null;
        if (json)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new PluginInstallOutput(result.Installed, approvalRequired, report, pending), Pretty));
        }

        if (approvalRequired)
        {
            if (!json)
            {
                await stdout.WriteLineAsync("This plugin would be loaded into the process of every command that runs a step of it, with that process's permissions:");
                await PluginSupport.WriteRequestAsync(stdout, pending!);
                await stdout.WriteLineAsync("Nothing was loaded and nothing was recorded.");
            }

            await stderr.WriteLineAsync($"error: approval required for {pending!.Id} {pending.Version}: repeat the command with --trust to approve exactly this content (sha512 {pending.Sha512}).");
            return ExitCodes.ApprovalRequired;
        }

        if (!result.Installed)
        {
            if (result.Report.Problems.FirstOrDefault(p => p.Code == "invalid-package") is { } invalid)
            {
                throw new UsageException(invalid.Message);
            }

            foreach (var problem in report.Problems)
            {
                await stderr.WriteLineAsync($"error: install failed ({problem.Code}): {problem.Message}");
            }

            if (report.Problems.Count == 0)
            {
                await stderr.WriteLineAsync($"error: {label} was not installed.");
            }

            return ExitCodes.ValidationFailed;
        }

        // Warnings go to stderr in both modes; --json keeps stdout for the document.
        foreach (var problem in report.Problems)
        {
            await stderr.WriteLineAsync($"warning: {report.Id} {report.Version} ({problem.Code}): {problem.Message}");
        }

        if (json)
        {
            return ExitCodes.Success;
        }

        await stdout.WriteLineAsync($"installed {report.Id} {report.Version} ({report.Origin})");
        if (report.Registered.Count == 0)
        {
            await stdout.WriteLineAsync("  steps registered: (none)");
        }

        foreach (var step in report.Registered)
        {
            await stdout.WriteLineAsync($"  step '{step.Tag}'  {step.Type}");
        }

        foreach (var skipped in report.Skipped)
        {
            await stdout.WriteLineAsync($"  skipped {skipped.Type} ({skipped.Reason}): {skipped.Message}");
        }

        foreach (var note in report.Notes)
        {
            await stdout.WriteLineAsync($"  note: {note}");
        }

        await stdout.WriteLineAsync("The next command loads it from the recorded hash; a plugin whose content changes is not loaded until it is approved again.");
        return ExitCodes.Success;
    }

    // ── remove ──────────────────────────────────────────────────────────────

    private static async Task<int> RemoveAsync(string id, CliArguments parsed, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        id = id.Trim();
        if (new NugetRequirement(id, "1.0.0").Problem() is { } invalid)
        {
            throw new UsageException(invalid);
        }

        await using var host = Open(parsed, NeverTrust.Instance);
        var result = await host.Plugins!.RemoveAsync(id, cancellation);
        if (parsed.Has("json"))
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(result, Pretty));
        }

        if (!result.Removed)
        {
            await stderr.WriteLineAsync($"error: {result.Message}");
            return ExitCodes.ValidationFailed;
        }

        if (!parsed.Has("json"))
        {
            // Nothing is loaded in this process (a command is one process): «restart» means the next command.
            await stdout.WriteLineAsync($"removed {result.Id}: the next command no longer loads it (a workflow that uses its steps will not validate until it is installed again).");
        }

        return ExitCodes.Success;
    }

    // ── repo ────────────────────────────────────────────────────────────────

    private static async Task<int> RepoAsync(CliArguments parsed, List<string> rest, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        if (rest.Count == 0)
        {
            throw new UsageException("plugin repo needs an action (add, list, remove).");
        }

        var action = rest[0];
        var args = rest.Skip(1).ToList();
        string[] allowed = action switch
        {
            "add" => ["json", "data", "workspace"],
            "list" => ["json", "data", "workspace"],
            "remove" => ["version", "json", "data", "workspace"],
            _ => throw new UsageException($"Unknown plugin repo action '{action}' (add, list, remove).")
        };
        RejectMisplaced(parsed, allowed, $"plugin repo {action}");
        var json = parsed.Has("json");
        await using var host = Open(parsed, NeverTrust.Instance);
        var service = host.Plugins!;

        if (action == "list")
        {
            if (args.Count != 0)
            {
                throw new UsageException("plugin repo list takes no arguments.");
            }

            var repo = service.ListRepository();
            if (json)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(repo, Pretty));
            }
            else
            {
                await stdout.WriteLineAsync($"repository: {repo.Directory}");
                if (repo.Packages.Count == 0)
                {
                    await stdout.WriteLineAsync("no package in the local repository.");
                }

                foreach (var package in repo.Packages)
                {
                    await stdout.WriteLineAsync($"{package.Id} {package.Version}  sha512 {NugetSummary.Short(package.Sha512)}  {package.Size} bytes"
                        + (package.Dependencies.Count == 0 ? string.Empty : $"  needs: {string.Join(", ", package.Dependencies.Select(d => $"{d.Id} {d.Range}{(d.AvailableIn == null ? " (not in the repository)" : string.Empty)}"))}"));
                }

                foreach (var problem in repo.Problems)
                {
                    await stdout.WriteLineAsync($"PROBLEM ({problem.Code}): {problem.Message}");
                }
            }

            return repo.Problems.Count == 0 ? ExitCodes.Success : ExitCodes.ValidationFailed;
        }

        if (action == "remove")
        {
            if (args.Count != 1)
            {
                throw new UsageException("plugin repo remove needs exactly one package id.");
            }

            var version = parsed.Get("version")?.Trim();
            if (string.IsNullOrEmpty(version))
            {
                throw new UsageException("plugin repo remove needs --version <version>.");
            }

            bool removed;
            try
            {
                removed = service.RemoveFromRepository(args[0].Trim(), version);
            }
            catch (ArgumentException ex)
            {
                throw new UsageException(ex.Message.Split('\n')[0].Trim());
            }

            if (json)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(new { id = args[0].Trim(), version, removed }, Pretty));
            }

            if (!removed)
            {
                await stderr.WriteLineAsync($"error: {args[0].Trim()} {version} is not in the local repository.");
                return ExitCodes.ValidationFailed;
            }

            if (!json)
            {
                await stdout.WriteLineAsync($"removed {args[0].Trim()} {version} from the local repository (what is installed from it is not touched).");
            }

            return ExitCodes.Success;
        }

        // add <file | folder>
        if (args.Count != 1)
        {
            throw new UsageException("plugin repo add needs exactly one .nupkg file or folder.");
        }

        var source = Path.GetFullPath(args[0]);
        if (Directory.Exists(source))
        {
            IReadOnlyList<AddNupkgFolderItemDto> items;
            try
            {
                items = await service.AddNupkgFolderAsync(source, cancellation);
            }
            catch (NupkgException ex)
            {
                throw new UsageException($"'{args[0]}' was not imported ({ex.Code}): {ex.Message}");
            }

            if (json)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(items, Pretty));
            }
            else
            {
                if (items.Count == 0)
                {
                    await stdout.WriteLineAsync("no .nupkg file in that folder.");
                }

                foreach (var item in items)
                {
                    await stdout.WriteLineAsync(item.Result is { } r
                        ? $"{(r.AlreadyPresent ? "already there" : "added")}: {r.Id} {r.Version}  ({item.File})"
                        : $"REFUSED: {item.File} ({item.Error!.Code}): {item.Error.Message}");
                }
            }

            return items.Any(i => i.Error != null) ? ExitCodes.ValidationFailed : ExitCodes.Success;
        }

        if (!File.Exists(source))
        {
            throw new UsageException($"'{args[0]}' does not exist.");
        }

        AddNupkgResultDto result;
        try
        {
            result = await service.AddNupkgFileAsync(source, cancellation);
        }
        catch (NupkgException ex)
        {
            throw new UsageException($"'{args[0]}' was not added ({ex.Code}): {ex.Message}");
        }

        if (json)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(result, Pretty));
        }
        else
        {
            await stdout.WriteLineAsync($"{(result.AlreadyPresent ? "already in the local repository" : "added")}: {result.Id} {result.Version}  sha512 {NugetSummary.Short(result.Sha512)}  ({service.Repository.Folder})");
            foreach (var dependency in result.Dependencies.Where(d => d.AvailableIn == null))
            {
                await stdout.WriteLineAsync($"  needs {dependency.Id} {dependency.Range}: not in the local repository (add it too, or have a source that does)");
            }

            await stdout.WriteLineAsync($"Nothing was installed or loaded: '{CliApp.Name} plugin install {result.Id} --version {result.Version}' does it.");
        }

        return ExitCodes.Success;
    }

    /// <summary>The <c>--json</c> document of <c>plugin install</c>: the Core's report and, when approval is needed, its request.</summary>
    private sealed record PluginInstallOutput(
        [property: JsonPropertyName("installed")] bool Installed,
        [property: JsonPropertyName("approvalRequired")] bool ApprovalRequired,
        [property: JsonPropertyName("report")] LoadReportDto Report,
        [property: JsonPropertyName("pending")] TrustRequestDto? Pending);
}
