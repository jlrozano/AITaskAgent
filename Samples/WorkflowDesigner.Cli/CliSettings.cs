using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Cli;

/// <summary>
/// The user's settings file the CLI reads for the NuGet sources and cache folder (architecture §20.2), the same file the web backend edits:
/// <c>WORKFLOW_DESIGNER_SETTINGS</c> or <c>%LOCALAPPDATA%\WorkflowDesigner\settings.json</c>. The CLI never writes it. Tests point
/// <see cref="PathOverride"/> at a file of their own so a developer's real settings never leak into a test.
/// </summary>
internal static class CliSettings
{
    /// <summary>Name of the environment variable.</summary>
    public const string EnvironmentVariable = "WORKFLOW_DESIGNER_SETTINGS";

    /// <summary>Settings file of the current call (tests); wins over the environment.</summary>
    internal static readonly AsyncLocal<string?> PathOverride = new();

    /// <summary>The settings; empty when the file is missing or unreadable.</summary>
    public static UserSettings Load()
    {
        var path = PathOverride.Value ?? Environment.GetEnvironmentVariable(EnvironmentVariable);
        var settings = new UserSettingsStore(string.IsNullOrWhiteSpace(path) ? UserSettingsStore.DefaultPath() : path).Load();
        // The CLI reads the settings before it resolves or loads anything: the user's shared assemblies apply from here.
        AITaskAgent.NugetLoader.SharedAssemblySet.Configure(settings.SharedAssemblies);
        return settings;
    }
}
