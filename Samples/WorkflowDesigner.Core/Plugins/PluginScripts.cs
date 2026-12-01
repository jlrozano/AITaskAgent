using AITaskAgent.Core.Abstractions;
using AITaskAgent.Script.Hosting;
using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace WorkflowDesigner.Core.Plugins;

/// <summary>A script object of a plugin (<c>host.&lt;name&gt;.&lt;method&gt;</c>), as its card lists it.</summary>
/// <param name="Name">The object's name in scripts.</param>
/// <param name="Type">Its .NET class.</param>
/// <param name="Methods">The methods scripts may call (camelCase), sorted.</param>
/// <param name="Description">What it offers.</param>
public sealed record PluginScriptObjectDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("methods")] IReadOnlyList<string> Methods,
    [property: JsonPropertyName("description")] string? Description = null);

/// <summary>
/// The JavaScript side of the loaded plugins (architecture §18.7): the libraries of each plugin's <c>js/</c> folder (read once per loaded
/// version and kept: the files were covered by the trust hash when the plugin was approved; a file changed afterwards is not read again
/// until the plugin is reloaded) and the script objects its <c>IExtension</c> registered with <c>AddScriptObject</c>.
/// </summary>
internal static class PluginScripts
{
    private static readonly ConcurrentDictionary<string, (IReadOnlyList<ScriptLibrary> Libraries, IReadOnlyList<string> Problems)> Libraries =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The libraries of <paramref name="plugin"/>'s <c>js/</c> folder and the files left out (with the reason).</summary>
    public static (IReadOnlyList<ScriptLibrary> Libraries, IReadOnlyList<string> Problems) LibrariesOf(PluginParts plugin)
        => Libraries.GetOrAdd(
            $"{plugin.Origin}|{plugin.Id}|{plugin.Version}|{plugin.Folder}",
            _ => ScriptLibraryFolder.Load(plugin.Folder, $"plugin '{plugin.Id}'"));

    /// <summary>The script objects <paramref name="plugin"/>'s extension registered (none for a plugin loaded by type discovery).</summary>
    public static IReadOnlyList<RegisteredScriptObject> ObjectsOf(PluginParts plugin)
        => [.. ((IEnumerable<Microsoft.Extensions.DependencyInjection.ServiceDescriptor>?)plugin.Extension?.Services ?? []).Where(d => !d.IsKeyedService).Select(d => d.ImplementationInstance).OfType<RegisteredScriptObject>()];

    /// <summary>The script objects of <paramref name="plugin"/> as its card shows them; one whose methods cannot be exposed is a problem.</summary>
    public static (IReadOnlyList<PluginScriptObjectDto> Objects, IReadOnlyList<string> Problems) Describe(PluginParts plugin)
    {
        List<PluginScriptObjectDto> objects = [];
        List<string> problems = [];
        foreach (RegisteredScriptObject registration in ObjectsOf(plugin))
        {
            try
            {
                objects.Add(new PluginScriptObjectDto(
                    registration.Name,
                    registration.Type.FullName ?? registration.Type.Name,
                    [.. ScriptObjects.Functions([registration]).Select(f => f.MethodName)],
                    registration.Description));
            }
            catch (InvalidOperationException ex)
            {
                problems.Add(ex.Message);
            }
        }

        return (objects, problems);
    }

    /// <summary>Who owns each plugin library of <paramref name="plugins"/>: library name → <c>plugin:&lt;id&gt;</c>.</summary>
    public static IReadOnlyDictionary<string, string> Owners(IEnumerable<PluginParts> plugins)
    {
        Dictionary<string, string> owners = new(StringComparer.Ordinal);
        foreach (PluginParts plugin in plugins)
        {
            foreach (ScriptLibrary library in LibrariesOf(plugin).Libraries)
            {
                owners.TryAdd(library.Name, plugin.HookSource);
            }
        }

        return owners;
    }
}
