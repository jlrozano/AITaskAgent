using AITaskAgent.NugetLoader;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Plugins;

namespace WorkflowDesigner.Cli;

/// <summary>
/// Plugins in the CLI (architecture §25.9, §25.11): NuGet plugins and folder plugins, installed with <c>plugin install</c> / <c>plugin trust</c>
/// and loaded by every command that builds an engine. Each command is one process, so «installing» means «recorded in <c>&lt;data&gt;/plugins</c>,
/// loaded by the next command». Trust is explicit: only <c>plugin install --trust</c> and <c>plugin trust</c> approve a plugin
/// (<see cref="InstallTrust"/>); everything else runs with <see cref="NeverTrust"/>, which loads what was approved by hash and reports the rest.
/// </summary>
internal static class PluginSupport
{
    /// <summary>
    /// Creates the plugin service of <paramref name="options"/>. Its folders are <c>&lt;data&gt;/plugins</c> and <c>&lt;data&gt;/nuget-repo</c> and the Core
    /// takes the data folder from the options when it creates the service, so a host whose own data folder is throwaway (<c>validate</c>) gives the
    /// persistent one for that moment only.
    /// </summary>
    public static PluginService Attach(WorkflowDesignerOptions options, ITrustPolicy trust, string? dataDirectory = null)
    {
        var previous = options.DataDirectory;
        if (dataDirectory != null)
        {
            options.DataDirectory = dataDirectory;
        }

        try
        {
            return PluginService.Create(options, trust);
        }
        finally
        {
            options.DataDirectory = previous;
        }
    }

    /// <summary>
    /// For the commands that read the catalog without a host (<c>list-steps</c>, <c>package info</c>): creates the service over
    /// <paramref name="options"/> and loads what is installed, before the catalog is built. Returns the number of problems (reported on <paramref name="stderr"/>).
    /// </summary>
    public static Task<int> AttachAndLoadAsync(WorkflowDesignerOptions options, string? data, TextWriter stderr)
        => LoadAsync(Attach(options, NeverTrust.Instance, CliHost.DataFolder(data)), stderr);

    /// <summary>
    /// Loads the installed plugins (from the cache or their folder, never from a source), looks at the plugin roots for folders that are not
    /// recorded (they wait for trust, nothing of them is loaded) and writes what did not load to <paramref name="stderr"/> as warnings: a plugin whose
    /// content is no longer the approved one, a cache that does not match its lock, a collision, an install file that is corrupt. A folder that was
    /// never approved is not a problem of this command: <c>plugin list</c> shows it.
    /// </summary>
    /// <returns>The number of problems.</returns>
    public static async Task<int> LoadAsync(PluginService service, TextWriter stderr)
    {
        var reports = await service.LoadAsync();
        var count = 0;
        foreach (var problem in service.StoreProblems)
        {
            count++;
            await stderr.WriteLineAsync($"warning: plugins file ({problem.Code}): {problem.Message} [{service.LoaderOptions.InstallDirectory}]");
        }

        foreach (var report in reports)
        {
            var recorded = service.FindInstalled(report.Id) != null;
            foreach (var problem in report.Problems.Where(p => !CliPluginCodes.Warnings.Contains(p.Code)))
            {
                if (problem.Code == "not-approved" && !recorded)
                {
                    continue;
                }

                count++;
                var hint = problem.Code == "not-approved" ? $" Approve it with: {ApproveCommand(report)}" : string.Empty;
                await stderr.WriteLineAsync($"warning: plugin not loaded ({problem.Code}): {problem.Message} [{report.Id} {report.Version}]{hint}");
            }
        }

        return count;
    }

    /// <summary>The command that approves what <paramref name="report"/> says is waiting.</summary>
    public static string ApproveCommand(LoadReport report)
        => report.Origin == PluginOrigin.Folder && report.Folder != null
            ? $"{CliApp.Name} plugin trust \"{report.Folder}\""
            : $"{CliApp.Name} plugin install {report.Id} --version {report.Version} --trust";

    /// <summary>The command that approves the request <paramref name="request"/> shows.</summary>
    public static string ApproveCommand(TrustRequestDto request)
        => request.Origin == "folder" && request.Folder != null
            ? $"{CliApp.Name} plugin trust \"{request.Folder}\""
            : $"{CliApp.Name} plugin install {request.Id} --version {request.Version} --trust";

    /// <summary>The request a user is asked to approve, as text: the exact content that would be loaded.</summary>
    public static async Task WriteRequestAsync(TextWriter writer, TrustRequestDto request)
    {
        await writer.WriteLineAsync($"{request.Id} {request.Version}  ({request.Kind}, {request.Origin})");
        if (request.Folder != null)
        {
            await writer.WriteLineAsync($"  folder:       {request.Folder}");
        }

        await writer.WriteLineAsync($"  sha512:       {request.Sha512}");
        await writer.WriteLineAsync($"  closure:      {request.Closure}");
        if (request.Dependencies.Count == 0)
        {
            await writer.WriteLineAsync("  dependencies: (none)");
        }
        else
        {
            await writer.WriteLineAsync("  dependencies:");
            foreach (var dependency in request.Dependencies)
            {
                await writer.WriteLineAsync($"    {dependency.Id} {dependency.Version}  sha512 {dependency.Sha512}");
            }
        }

        await writer.WriteLineAsync($"  assemblies:   {(request.Assemblies.Count == 0 ? "(none)" : string.Join(", ", request.Assemblies))}");
        if (request.NativeLibraries is { Count: > 0 } natives)
        {
            await writer.WriteLineAsync($"  native libs:  {string.Join(", ", natives)}");
        }

        if (request.Contributions is { } contributions)
        {
            await writer.WriteLineAsync($"  steps:        {(contributions.Steps.Count == 0 ? "(none)" : string.Join(", ", contributions.Steps.Select(s => s.Tag)))}");
            if (contributions.Extension is { } extension)
            {
                await writer.WriteLineAsync($"  extension:    {extension.TypeName}  (runs only after approval)");
            }
        }
    }
}

/// <summary>Problem codes of the loader that do not stop a plugin (a copy of the Core's internal list).</summary>
internal static class CliPluginCodes
{
    public static readonly IReadOnlySet<string> Warnings = new HashSet<string>(
        ["info-mismatch", "info-failed", "ignored-extension", "legacy-manifest", "legacy-duplicate", "invalid-hook", "invalid-response-type", "invalid-contribution", "type-load-failed"], StringComparer.Ordinal);
}

/// <summary>
/// The trust of <c>plugin install</c> and <c>plugin trust</c>: with <c>allow</c> it approves the one request that <paramref name="matches"/>, and only
/// while the install is running (<see cref="Armed"/>); the reload of the plugins already installed, which happens first, never gets approved by
/// it. Without <c>allow</c> it approves nothing. <see cref="AlwaysTrust"/> would approve a changed plugin that is merely installed.
/// </summary>
internal sealed class InstallTrust(Func<TrustRequest, bool> matches, bool allow) : ITrustPolicy
{
    /// <summary>The request of the NuGet plugin <paramref name="id"/>.</summary>
    public static InstallTrust ForId(string id, bool allow)
        => new(r => r.Origin == PluginOrigin.Nuget && string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase), allow);

    /// <summary>The request of the NuGet plugin <paramref name="id"/> whose package is exactly <paramref name="sha512"/> (<c>plugin install --file</c>).</summary>
    public static InstallTrust ForFile(string id, string sha512, bool allow)
        => new(r => r.Origin == PluginOrigin.Nuget && string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase) && string.Equals(r.Sha512, sha512, StringComparison.Ordinal), allow);

    /// <summary>The request of the folder plugin at <paramref name="folder"/>.</summary>
    public static InstallTrust ForFolder(string folder, bool allow)
        => new(r => r.Origin == PluginOrigin.Folder && r.Folder != null
                    && string.Equals(Path.TrimEndingDirectorySeparator(r.Folder), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), StringComparison.OrdinalIgnoreCase), allow);

    /// <summary>True while the install in progress runs.</summary>
    public bool Armed { get; set; }

    public ValueTask<bool> ApproveAsync(TrustRequest request, CancellationToken cancellationToken)
        => ValueTask.FromResult(allow && Armed && matches(request));
}
