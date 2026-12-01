using System.Collections.Concurrent;

namespace WorkflowDesigner.Core.Plugins;

/// <summary>
/// The secret settings of the plugins loaded in this process (architecture §25.9): for each plugin id, the key paths below
/// <c>Plugins.&lt;id&gt;</c> of <c>config.json</c> that its configuration schema marks <c>"x-secret": true</c> (<see cref="PluginWiring.SecretPaths"/>).
/// <see cref="Workspace.ConfigStore"/>, the package export and the trust hash treat those values as secrets (encrypted on disk, masked in the
/// API, left out of an export and of the hash). Process-wide, as the plugins' load contexts are; a plugin that is not loaded has no entry,
/// so its values are left as they are, except a value already encrypted (<c>enc:</c>), which is always a secret.
/// </summary>
internal static class PluginSecretFields
{
    private static readonly ConcurrentDictionary<string, IReadOnlyList<string[]>> Fields = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Records the secret paths of plugin <paramref name="id"/> (an empty list forgets it).</summary>
    public static void Set(string id, IReadOnlyList<string[]> paths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (paths.Count == 0)
        {
            Fields.TryRemove(id, out _);
        }
        else
        {
            Fields[id] = paths;
        }
    }

    /// <summary>The secret paths of plugin <paramref name="id"/> (empty when it is not loaded or has none).</summary>
    public static IReadOnlyList<string[]> Of(string id) => Fields.TryGetValue(id, out IReadOnlyList<string[]>? paths) ? paths : [];

    /// <summary>For tests: forgets plugin <paramref name="id"/>.</summary>
    public static void Forget(string id) => Fields.TryRemove(id, out _);
}
