using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Nuget;

/// <summary>
/// Where the NuGet sources of the designer come from, the same for the web backend and the CLI (architecture §16.4): the ones the host is
/// given explicitly (<c>WorkflowDesigner:NuGetSources</c>, <c>--nuget-source</c>), then the environment variable
/// <c>WORKFLOW_DESIGNER_NUGET_SOURCES</c> (separated by <c>;</c>), then the enabled sources of the user's settings file (<c>nuget.sources</c>, or the older plain <c>nugetSources</c>). Never the package.
/// </summary>
public static class NugetSourceConfig
{
    /// <summary>Name of the environment variable.</summary>
    public const string EnvironmentVariable = "WORKFLOW_DESIGNER_NUGET_SOURCES";

    /// <summary>
    /// The sources in order of preference, without repeats and without blanks. UNC and device paths (<c>\\server\share</c>, <c>\\?\…</c>,
    /// <c>\\.\…</c>) are left out, wherever they come from (the settings page refuses them with <see cref="NugetUserConfig.Validate"/>; a value of
    /// appsettings, of the environment variable or of a settings file edited by hand would reach the network unchecked): each one is passed
    /// to <paramref name="refused"/>, or written as a warning to the standard error when it is null.
    /// </summary>
    /// <param name="explicitSources">Sources the host was given.</param>
    /// <param name="settings">The user's settings (may be null).</param>
    /// <param name="environment">Value of <see cref="EnvironmentVariable"/>; <c>null</c> reads the process environment.</param>
    /// <param name="refused">Told about every source left out; null = a warning on the standard error.</param>
    public static List<string> Resolve(IEnumerable<string>? explicitSources, UserSettings? settings, string? environment = null, Action<string>? refused = null)
    {
        environment ??= Environment.GetEnvironmentVariable(EnvironmentVariable);
        IEnumerable<string> all = [
            .. explicitSources ?? [],
            .. (environment ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            .. settings?.AllNuGetSources().Where(e => e.Enabled).Select(e => e.Source) ?? []];
        List<string> sources = [];
        foreach (string source in all.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (AITaskAgent.NugetLoader.PluginFolder.IsNetworkPath(source))
            {
                (refused ?? (s => Console.Error.WriteLine($"warning: NuGet source '{s}' is a network or device path: it is not used.")))(source);
                continue;
            }

            sources.Add(source);
        }

        return sources;
    }
}
