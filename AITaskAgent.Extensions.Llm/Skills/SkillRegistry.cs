using AITaskAgent.Core.Commands;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.LLM.Skills;

/// <summary>
/// The skills of a host, by name. It is also an <see cref="ISlashEntryProvider"/>: every skill is in the <c>/</c> space,
/// and those the user can call (<see cref="SkillDefinition.UserInvocable"/>) are called with <c>/name</c>.
/// </summary>
public interface ISkillRegistry : ISlashEntryProvider
{
    /// <summary>Adds <paramref name="skill"/>; a skill already registered with the same name is replaced.</summary>
    void Register(SkillDefinition skill);

    /// <summary>Removes the skill called <paramref name="name"/>; false when there was none.</summary>
    bool Remove(string name);

    /// <summary>The skill called <paramref name="name"/>, or null.</summary>
    SkillDefinition? GetSkill(string name);

    /// <summary>Every skill, sorted by name.</summary>
    IReadOnlyList<SkillDefinition> GetAllSkills();

    /// <summary>The skills called <paramref name="names"/> that exist, in the order given.</summary>
    IReadOnlyList<SkillDefinition> GetSkills(params string[] names);
}

/// <summary>
/// Thread-safe <see cref="ISkillRegistry"/>, filled from its sources when it is built (and by <see cref="Register"/>
/// or <see cref="AddSource"/> later). Registered as a singleton by <c>AddSkills</c>.
/// </summary>
public sealed class SkillRegistry : ISkillRegistry
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, SkillDefinition> _skills = new(StringComparer.Ordinal);
    private readonly ILogger? _logger;

    /// <summary>An empty registry.</summary>
    public SkillRegistry()
    {
    }

    /// <summary>A registry with the skills of <paramref name="sources"/>; a later skill replaces an earlier one of the same name, with a warning.</summary>
    public SkillRegistry(IEnumerable<ISkillSource> sources, ILogger<SkillRegistry>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _logger = logger;
        foreach (ISkillSource source in sources)
        {
            AddSource(source);
        }
    }

    /// <summary>Registers every skill of <paramref name="source"/>.</summary>
    public void AddSource(ISkillSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        foreach (SkillDefinition skill in source.LoadSkills())
        {
            Register(skill);
        }
    }

    /// <inheritdoc/>
    public void Register(SkillDefinition skill)
    {
        ArgumentNullException.ThrowIfNull(skill);
        lock (_lock)
        {
            if (_skills.TryGetValue(skill.Name, out SkillDefinition? previous) && !ReferenceEquals(previous, skill))
            {
                _logger?.LogWarning("Skill '{Skill}' ({Source}) replaces the one registered before ({Previous}).",
                    skill.Name, skill.Source ?? "code", previous.Source ?? "code");
            }

            _skills[skill.Name] = skill;
        }
    }

    /// <inheritdoc/>
    public bool Remove(string name)
    {
        lock (_lock)
        {
            return _skills.Remove(name);
        }
    }

    /// <inheritdoc/>
    public SkillDefinition? GetSkill(string name)
    {
        lock (_lock)
        {
            return _skills.GetValueOrDefault(name);
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<SkillDefinition> GetAllSkills()
    {
        lock (_lock)
        {
            return [.. _skills.Values.OrderBy(s => s.Name, StringComparer.Ordinal)];
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<SkillDefinition> GetSkills(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        lock (_lock)
        {
            return [.. names.Select(n => _skills.GetValueOrDefault(n)).OfType<SkillDefinition>()];
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<SlashEntry> GetSlashEntries() =>
        [.. GetAllSkills().Select(s => new SlashEntry(SlashEntryKind.Skill, s.Name, s.Description, Usage(s)) { UserInvocable = s.UserInvocable })];

    /// <summary>The <see cref="SkillDefinition.ArgumentHint"/>, when the skill has one, as <c>/name hint</c>.</summary>
    private static string? Usage(SkillDefinition skill) =>
        skill.ArgumentHint is { Length: > 0 } text ? $"/{skill.Name} {text}" : null;
}
