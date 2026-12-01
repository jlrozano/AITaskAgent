using AITaskAgent.NugetLoader;
using System.Text;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Plugins;

/// <summary>
/// The prompts a loaded plugin brings, for the designer to show and never to change (architecture §25.10). The template contract
/// (<c>ITemplateProvider</c>) cannot enumerate, so this reads the plugin's <c>templates/</c> folder by convention: the <c>*.md</c> files of that
/// folder, by name without extension, with the same name rules and containment as the package's own prompts. It only applies to a plugin that
/// has a template source; a source that keeps its templates elsewhere is simply not listed.
/// </summary>
public static class PluginPrompts
{
    /// <summary>The folder of a plugin that holds its prompts.</summary>
    public const string FolderName = "templates";

    private const string Extension = ".md";

    private static string? Directory(LoadedPlugin plugin)
    {
        if (plugin.TemplateSources.Count == 0 || string.IsNullOrWhiteSpace(plugin.Folder))
        {
            return null;
        }

        string folder = Path.Combine(plugin.Folder, FolderName);
        return System.IO.Directory.Exists(folder) ? folder : null;
    }

    /// <summary>Names of the plugin's prompts, sorted; empty when it has none.</summary>
    public static IReadOnlyList<string> List(LoadedPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        if (Directory(plugin) is not { } folder)
        {
            return [];
        }

        return [.. System.IO.Directory.EnumerateFiles(folder, "*" + Extension)
            .Where(f => new FileInfo(f).LinkTarget == null)
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(WorkspaceStore.IsValidName)
            .Order(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The text of one prompt of the plugin.</summary>
    /// <exception cref="InvalidWorkspaceNameException">The name is not a valid name or resolves outside the folder.</exception>
    /// <exception cref="FileNotFoundException">The plugin has no such prompt.</exception>
    public static string Read(LoadedPlugin plugin, string name)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        WorkspaceStore.ValidateName(name);
        if (Directory(plugin) is not { } folder)
        {
            throw new FileNotFoundException($"Plugin '{plugin.Id}' has no prompts.");
        }

        string path = WorkspaceStore.ResolvePath(folder, name, Extension);
        return File.Exists(path) && new FileInfo(path).LinkTarget == null
            ? File.ReadAllText(path, Encoding.UTF8)
            : throw new FileNotFoundException($"Prompt '{name}' does not exist in plugin '{plugin.Id}'.", path);
    }
}
