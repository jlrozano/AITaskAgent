using Microsoft.Extensions.Logging;

namespace AITaskAgent.LLM.Skills;

/// <summary>Where skills come from: a folder, code. <see cref="SkillRegistry"/> reads its sources when it is built.</summary>
public interface ISkillSource
{
    /// <summary>
    /// The skills of the source. A skill that cannot be read is left out (and reported by the source), so one bad
    /// <c>SKILL.md</c> does not take the others down.
    /// </summary>
    IEnumerable<SkillDefinition> LoadSkills();
}

/// <summary>
/// Skills in a folder, in the Agent Skills layout: each subfolder with a <c>SKILL.md</c> is a skill
/// (<c>skills/code-review/SKILL.md</c>), and its other files are the skill's resources. A folder that has a
/// <c>SKILL.md</c> itself is read as a single skill. Links to other folders are not followed.
/// </summary>
/// <remarks>
/// A skill that cannot be read (no frontmatter, a bad name, a file larger than
/// <see cref="SkillLoadOptions.MaxSkillFileBytes"/>) is skipped with a warning, kept in <see cref="Problems"/>; a
/// folder that does not exist gives no skills and a warning. A name that differs from its folder's is accepted with a
/// warning (the Agent Skills format asks them to match).
/// </remarks>
public sealed class DirectorySkillSource : ISkillSource
{
    private const string SkillFileName = "SKILL.md";

    private readonly SkillLoadOptions _options;
    private readonly ILogger? _logger;
    private readonly List<string> _problems = [];

    /// <summary>The skills under <paramref name="directory"/>.</summary>
    public DirectorySkillSource(string directory, SkillLoadOptions? options = null, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = Path.GetFullPath(directory);
        _options = options ?? new SkillLoadOptions();
        _logger = logger;
    }

    /// <summary>The folder read (absolute).</summary>
    public string Directory { get; }

    /// <summary>
    /// What went wrong in the last <see cref="LoadSkills"/>, one message per skipped skill or problem, and the warnings of
    /// the skills it loaded (<see cref="SkillDefinition.Warnings"/>).
    /// </summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <inheritdoc/>
    public IEnumerable<SkillDefinition> LoadSkills()
    {
        _problems.Clear();
        List<SkillDefinition> skills = [];

        if (!System.IO.Directory.Exists(Directory))
        {
            Warn($"Skill folder '{Directory}' does not exist; no skills are loaded from it.");
            return skills;
        }

        if (File.Exists(Path.Combine(Directory, SkillFileName)))
        {
            AddSkill(Directory, skills);
            return skills;
        }

        EnumerationOptions enumeration = new()
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };

        foreach (string folder in System.IO.Directory.EnumerateDirectories(Directory, "*", enumeration).Order(StringComparer.Ordinal))
        {
            if (File.Exists(Path.Combine(folder, SkillFileName)))
            {
                AddSkill(folder, skills);
            }
        }

        return skills;
    }

    private void AddSkill(string folder, List<SkillDefinition> skills)
    {
        string path = Path.Combine(folder, SkillFileName);
        try
        {
            FileInfo file = new(path);
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                Warn($"{path}: SKILL.md is a link; skipped.");
                return;
            }

            if (file.Length > _options.MaxSkillFileBytes)
            {
                Warn($"{path}: {file.Length} bytes, more than the {_options.MaxSkillFileBytes} allowed; skipped.");
                return;
            }

            SkillDefinition skill = SkillDefinition.Parse(File.ReadAllText(path), new DirectorySkillResources(folder, _options), path);

            string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
            if (!string.Equals(folderName, skill.Name, StringComparison.Ordinal))
            {
                Warn($"{path}: the skill is named '{skill.Name}' but its folder is '{folderName}'; the Agent Skills format asks them to match.");
            }

            foreach (string warning in skill.Warnings)
            {
                Warn($"{path}: {warning}");
            }

            skills.Add(skill);
        }
        catch (Exception ex) when (ex is SkillFormatException or IOException or UnauthorizedAccessException)
        {
            Warn(ex is SkillFormatException ? $"{ex.Message} Skipped." : $"{path}: {ex.Message} Skipped.");
        }
    }

    private void Warn(string message)
    {
        _problems.Add(message);
        _logger?.LogWarning("{Message}", message);
    }
}

/// <summary>
/// Skills held in code: built as <see cref="SkillDefinition"/>, or from the text of a <c>SKILL.md</c> the host has in
/// memory (an embedded resource, a database row) with its files.
/// </summary>
public sealed class InMemorySkillSource : ISkillSource
{
    private readonly List<SkillDefinition> _skills = [];

    /// <summary>A source with <paramref name="skills"/>.</summary>
    public InMemorySkillSource(params IEnumerable<SkillDefinition> skills)
    {
        ArgumentNullException.ThrowIfNull(skills);
        _skills.AddRange(skills);
    }

    /// <summary>Adds <paramref name="skill"/>.</summary>
    public InMemorySkillSource Add(SkillDefinition skill)
    {
        ArgumentNullException.ThrowIfNull(skill);
        _skills.Add(skill);
        return this;
    }

    /// <summary>Adds the skill written in <paramref name="skillMarkdown"/>, with <paramref name="files"/> as its resources.</summary>
    /// <exception cref="SkillFormatException">The text is not a valid <c>SKILL.md</c>.</exception>
    public InMemorySkillSource Add(string skillMarkdown, IReadOnlyDictionary<string, string>? files = null, string? source = null)
    {
        _skills.Add(SkillDefinition.Parse(skillMarkdown, files is { Count: > 0 } ? new InMemorySkillResources(files) : null, source));
        return this;
    }

    /// <inheritdoc/>
    public IEnumerable<SkillDefinition> LoadSkills() => [.. _skills];
}
