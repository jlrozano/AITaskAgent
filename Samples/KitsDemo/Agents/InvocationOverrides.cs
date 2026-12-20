using System.Text.Json;
using System.Text.Json.Nodes;
using AITaskAgent.Agents;
using AITaskAgent.Core.Commands;
using AITaskAgent.LLM.Skills;

namespace KitsDemo.Agents;

/// <summary>
/// What the Configuration tab changed of the built-in items: the example skills, the agents of the catalog and the
/// coordinator's commands. They are kept in one JSON file (<c>App_Data/invocation-overrides.json</c> by default) and laid
/// over what the shipped files say every time a flow, the <c>/</c> menu or the tab reads them; the shipped files are never
/// written. The agents of the library are not here: they are the user's data and their own file holds their flags.
/// </summary>
/// <remarks>
/// The file: <c>{ "skills": { "relato": { "userInvocable": true, "disableModelInvocation": true } }, "agents": { … },
/// "commands": { "cancel": { "userInvocable": false } } }</c>. A field that is absent keeps what the file says. A file that
/// cannot be read is logged and treated as empty (nothing is overridden); it is only written again by a change from the tab.
/// </remarks>
public sealed class InvocationOverrides
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly Lock _gate = new();
    private readonly ILogger? _logger;
    private Dictionary<string, Dictionary<string, Flags>>? _sections;

    /// <param name="path">The JSON file (created on the first change).</param>
    /// <param name="logger">For a file that cannot be read.</param>
    public InvocationOverrides(string path, ILogger<InvocationOverrides>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
        _logger = logger;
    }

    /// <summary>Section of the skills.</summary>
    public const string Skills = "skills";

    /// <summary>Section of the agents of the catalog.</summary>
    public const string Agents = "agents";

    /// <summary>Section of the commands of the coordinator.</summary>
    public const string Commands = "commands";

    /// <summary>The file.</summary>
    public string Path { get; }

    /// <summary>What an override sets; null keeps what the item says.</summary>
    /// <param name="UserInvocable">In the <c>/</c> menu and callable by the user.</param>
    /// <param name="DisableModelInvocation">Kept from the model (skills: not loaded; agents: not launched by the principal).</param>
    public sealed record Flags(bool? UserInvocable, bool? DisableModelInvocation)
    {
        /// <summary>Whether it sets anything.</summary>
        public bool IsEmpty => UserInvocable is null && DisableModelInvocation is null;
    }

    /// <summary>The override of <paramref name="name"/> in <paramref name="section"/>, or null.</summary>
    public Flags? Get(string section, string name)
    {
        lock (_gate)
        {
            return Load().GetValueOrDefault(section)?.GetValueOrDefault(name);
        }
    }

    /// <summary>The names of <paramref name="section"/> that have an override.</summary>
    public IReadOnlySet<string> Names(string section)
    {
        lock (_gate)
        {
            return Load().GetValueOrDefault(section) is { } items ? new HashSet<string>(items.Keys, StringComparer.Ordinal) : new HashSet<string>();
        }
    }

    /// <summary>
    /// Replaces the override of <paramref name="name"/> by <paramref name="flags"/> (an empty one removes it). Written to the
    /// file before it returns.
    /// </summary>
    public async Task SetAsync(string section, string name, Flags flags, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flags);
        string json;
        lock (_gate)
        {
            Dictionary<string, Flags> items = Section(section);
            if (flags.IsEmpty)
            {
                items.Remove(name);
            }
            else
            {
                items[name] = flags;
            }

            json = Serialize();
        }

        await WriteAsync(json, cancellationToken);
    }

    /// <summary>Removes the override of <paramref name="name"/> (restore defaults); false when there was none.</summary>
    public async Task<bool> RemoveAsync(string section, string name, CancellationToken cancellationToken = default)
    {
        string json;
        lock (_gate)
        {
            if (!Section(section).Remove(name))
            {
                return false;
            }

            json = Serialize();
        }

        await WriteAsync(json, cancellationToken);
        return true;
    }

    /// <summary>A skill with its override applied.</summary>
    public SkillDefinition Apply(SkillDefinition skill)
    {
        ArgumentNullException.ThrowIfNull(skill);
        return Get(Skills, skill.Name) is not { } flags
            ? skill
            : skill with
            {
                UserInvocable = flags.UserInvocable ?? skill.UserInvocable,
                DisableModelInvocation = flags.DisableModelInvocation ?? skill.DisableModelInvocation
            };
    }

    /// <summary>An agent of the catalog with its override applied.</summary>
    public AgentSpecification Apply(AgentSpecification agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return Get(Agents, agent.Name) is not { } flags
            ? agent
            : agent with
            {
                UserInvocable = flags.UserInvocable ?? agent.UserInvocable,
                DisableModelInvocation = flags.DisableModelInvocation ?? agent.DisableModelInvocation
            };
    }

    /// <summary>The commands the user turned off (<c>userInvocable: false</c>), for <see cref="AgentCoordinatorOptions.DisabledCommands"/>.</summary>
    public IReadOnlySet<string> DisabledCommands()
    {
        lock (_gate)
        {
            return Load().GetValueOrDefault(Commands) is { } items
                ? new HashSet<string>(items.Where(i => i.Value.UserInvocable == false).Select(i => i.Key), StringComparer.Ordinal)
                : new HashSet<string>();
        }
    }

    private Dictionary<string, Flags> Section(string section)
    {
        Dictionary<string, Dictionary<string, Flags>> sections = Load();
        if (!sections.TryGetValue(section, out Dictionary<string, Flags>? items))
        {
            items = new Dictionary<string, Flags>(StringComparer.Ordinal);
            sections[section] = items;
        }

        return items;
    }

    /// <summary>Under the gate: the file as read the first time (later changes are made in memory and written through).</summary>
    private Dictionary<string, Dictionary<string, Flags>> Load()
    {
        if (_sections != null)
        {
            return _sections;
        }

        _sections = new Dictionary<string, Dictionary<string, Flags>>(StringComparer.Ordinal);
        if (!File.Exists(Path))
        {
            return _sections;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path)) is not JsonObject root)
            {
                throw new JsonException("the file is not a JSON object");
            }

            foreach ((string section, JsonNode? items) in root)
            {
                if (items is not JsonObject map)
                {
                    continue;
                }

                Dictionary<string, Flags> read = new(StringComparer.Ordinal);
                foreach ((string name, JsonNode? value) in map)
                {
                    if (SlashInput.IsValidName(name) && value is JsonObject flags)
                    {
                        Flags item = new(Bool(flags["userInvocable"]), Bool(flags["disableModelInvocation"]));
                        if (!item.IsEmpty)
                        {
                            read[name] = item;
                        }
                    }
                }

                _sections[section] = read;
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger?.LogWarning(e, "The invocation overrides in {Path} cannot be read; nothing is overridden until the Configuration tab writes them again.", Path);
            _sections.Clear();
        }

        return _sections;

        static bool? Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue(out bool flag) ? flag : null;
    }

    private string Serialize()
    {
        JsonObject root = [];
        foreach ((string section, Dictionary<string, Flags> items) in _sections!.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (items.Count == 0)
            {
                continue;
            }

            JsonObject map = [];
            foreach ((string name, Flags flags) in items.OrderBy(i => i.Key, StringComparer.Ordinal))
            {
                JsonObject item = [];
                if (flags.UserInvocable is { } user)
                {
                    item["userInvocable"] = user;
                }

                if (flags.DisableModelInvocation is { } disable)
                {
                    item["disableModelInvocation"] = disable;
                }

                map[name] = item;
            }

            root[section] = map;
        }

        return root.ToJsonString(Indented);
    }

    /// <summary>Written aside and moved into place: a reader never sees half a file.</summary>
    private async Task WriteAsync(string json, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        string temp = Path + ".tmp";
        await File.WriteAllTextAsync(temp, json, cancellationToken);
        File.Move(temp, Path, overwrite: true);
    }
}

/// <summary>
/// The skill registry of the demo: the skills of the <c>skills</c> folder with the overrides of the Configuration tab laid
/// over them on every read, so a change reaches the <c>/</c> menu and the next flow without a restart.
/// </summary>
public sealed class OverriddenSkillRegistry(ISkillRegistry inner, InvocationOverrides overrides) : ISkillRegistry
{
    /// <summary>The skills as their files say, without the overrides.</summary>
    public ISkillRegistry Inner => inner;

    /// <inheritdoc/>
    public void Register(SkillDefinition skill) => inner.Register(skill);

    /// <inheritdoc/>
    public bool Remove(string name) => inner.Remove(name);

    /// <inheritdoc/>
    public SkillDefinition? GetSkill(string name) => inner.GetSkill(name) is { } skill ? overrides.Apply(skill) : null;

    /// <inheritdoc/>
    public IReadOnlyList<SkillDefinition> GetAllSkills() => [.. inner.GetAllSkills().Select(overrides.Apply)];

    /// <inheritdoc/>
    public IReadOnlyList<SkillDefinition> GetSkills(params string[] names) => [.. inner.GetSkills(names).Select(overrides.Apply)];

    /// <inheritdoc/>
    public IReadOnlyList<SlashEntry> GetSlashEntries() =>
        [.. GetAllSkills().Select(s => new SlashEntry(SlashEntryKind.Skill, s.Name, s.Description, s.ArgumentHint is { Length: > 0 } hint ? $"/{s.Name} {hint}" : null) { UserInvocable = s.UserInvocable })];
}
