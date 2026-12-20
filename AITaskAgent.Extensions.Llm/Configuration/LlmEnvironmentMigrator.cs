using System.Text.Json.Nodes;

namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// Rewrites an LLM environment written with the former keys (<c>Roles</c>, <c>DefaultRole</c>, <c>RoleDefaults</c>) with
/// the current ones (<c>Profiles</c>, <c>DefaultProfile</c>, <c>ProfileDefaults</c>). The startup still reads the former
/// keys until 1.0, with a warning; the configuration API (<c>MapLlmConfigEndpoints</c>) migrates what it saves.
/// </summary>
/// <remarks>
/// <para>
/// It works on the environment object itself (the <c>AITaskAgent:LlmProviders</c> section, the whole of an
/// <c>llm.json</c>), matching keys ignoring case as the configuration binder does. A renamed key keeps its place among its
/// siblings. When a key is present under both names the current one is kept and the former is removed: it is what the
/// startup does (the former one is ignored), so the behaviour does not change.
/// </para>
/// <para>
/// A profile has no system prompt and no skills: those belong to an agent. A <c>Roles</c> entry that has them was an
/// agent without a name; once renamed to <c>Profiles</c> the startup ignores them (with a warning). They are kept in the
/// entry, not deleted, and listed in <see cref="LlmEnvironmentMigrationResult.Notes"/>, so that nothing is lost: move them
/// to an agent definition (<c>agents/&lt;name&gt;.md</c>: the body is the system prompt, <c>skills:</c> the skills).
/// </para>
/// </remarks>
public static class LlmEnvironmentMigrator
{
    /// <summary>The key of the profiles.</summary>
    public const string ProfilesKey = "Profiles";

    /// <summary>The former key of the profiles, read until 1.0.</summary>
    public const string RolesKey = "Roles";

    /// <summary>The key of the default profile's name.</summary>
    public const string DefaultProfileKey = "DefaultProfile";

    /// <summary>The former key of the default profile's name, read until 1.0.</summary>
    public const string DefaultRoleKey = "DefaultRole";

    /// <summary>The key of the defaults of every profile.</summary>
    public const string ProfileDefaultsKey = "ProfileDefaults";

    /// <summary>The former key of the defaults of every profile, read until 1.0.</summary>
    public const string RoleDefaultsKey = "RoleDefaults";

    private static readonly (string Former, string Current)[] Renames =
    [
        (RolesKey, ProfilesKey),
        (DefaultRoleKey, DefaultProfileKey),
        (RoleDefaultsKey, ProfileDefaultsKey)
    ];

    /// <summary>Whether <paramref name="environment"/> uses any former key (it is what <see cref="Migrate"/> would rename).</summary>
    /// <param name="environment">The environment object; null is not legacy.</param>
    public static bool IsLegacy(JsonObject? environment) =>
        environment != null && Renames.Any(r => Find(environment, r.Former) != null);

    /// <summary>
    /// Renames the former keys of <paramref name="environment"/> in place (see the remarks of <see cref="LlmEnvironmentMigrator"/>).
    /// </summary>
    /// <param name="environment">The environment object.</param>
    /// <returns>Whether anything changed, and what a person should look at.</returns>
    public static LlmEnvironmentMigrationResult Migrate(JsonObject environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        List<string> notes = [];
        bool changed = false;
        foreach ((string former, string current) in Renames)
        {
            if (Find(environment, former) is not { } formerName)
            {
                continue;
            }

            changed = true;
            if (Find(environment, current) is { } currentName)
            {
                environment.Remove(formerName);
                notes.Add($"'{formerName}' was removed: '{currentName}' is also present and is the one the startup uses.");
            }
            else
            {
                Rename(environment, formerName, current);
            }
        }

        if (Find(environment, ProfilesKey) is { } profilesName && environment[profilesName] is JsonObject profiles)
        {
            foreach ((string name, JsonNode? node) in profiles)
            {
                if (node is not JsonObject entry)
                {
                    continue;
                }

                foreach (string field in new[] { "SystemPrompt", "Skills" })
                {
                    if (Find(entry, field) is { } fieldName && entry[fieldName] is not null)
                    {
                        notes.Add($"{ProfilesKey}:{name}:{fieldName} is kept but ignored: a profile has no {field.ToLowerInvariant()}. " +
                                  $"Move it to an agent definition (agents/<name>.md) that uses profile '{name}'.");
                    }
                }
            }
        }

        return new LlmEnvironmentMigrationResult(changed, notes);
    }

    /// <summary>The actual name of the key <paramref name="key"/> in <paramref name="obj"/> (ignoring case), or null.</summary>
    private static string? Find(JsonObject obj, string key)
    {
        foreach ((string name, _) in obj)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>Renames a key keeping its place among its siblings.</summary>
    private static void Rename(JsonObject obj, string from, string to)
    {
        List<KeyValuePair<string, JsonNode?>> entries = [.. obj];
        obj.Clear();
        foreach ((string name, JsonNode? value) in entries)
        {
            obj[name == from ? to : name] = value;
        }
    }
}

/// <summary>What <see cref="LlmEnvironmentMigrator.Migrate"/> did.</summary>
/// <param name="Changed">Whether a key was renamed or removed.</param>
/// <param name="Notes">What a person should look at: a former key dropped in favour of the current one, a system prompt or skills left in a profile.</param>
public sealed record LlmEnvironmentMigrationResult(bool Changed, IReadOnlyList<string> Notes);
