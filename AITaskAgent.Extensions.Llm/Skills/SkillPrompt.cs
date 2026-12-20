using System.Text;

namespace AITaskAgent.LLM.Skills;

/// <summary>The text skills put in a prompt: the index of auto skills, an active skill, a loaded skill.</summary>
public static class SkillPrompt
{
    /// <summary>Default size of the index of auto skills, in characters.</summary>
    public const int DefaultIndexMaxCharacters = 4000;

    /// <summary>Longest description shown in the index; a longer one is cut.</summary>
    public const int IndexDescriptionMaxCharacters = 300;

    /// <summary>
    /// The index of <paramref name="skills"/> for the system prompt: name and description of each, sorted by name, within
    /// <paramref name="maxCharacters"/>, heading and the line that counts the skills left out included (the skills that
    /// do not fit are counted, not listed). Empty when there are none, or the size is too small for the heading and that
    /// line.
    /// </summary>
    public static string BuildIndex(IEnumerable<SkillDefinition> skills, int maxCharacters = DefaultIndexMaxCharacters)
    {
        ArgumentNullException.ThrowIfNull(skills);
        List<SkillDefinition> sorted = [.. skills.DistinctBy(s => s.Name).OrderBy(s => s.Name, StringComparer.Ordinal)];
        if (sorted.Count == 0 || maxCharacters <= 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new();
        sb.AppendLine("## SKILLS");
        sb.AppendLine($"Skills hold instructions for specific tasks. When the task at hand matches a skill's description, call `{LoadSkillTool.ToolName}` with its name before you start, and follow what it returns.");

        // Room kept for the line that counts what is left out, at its longest (every skill left out).
        int trailerRoom = Omitted(sorted.Count).Length + Environment.NewLine.Length;
        if (sb.Length + trailerRoom > maxCharacters)
        {
            return string.Empty;
        }

        int listed = 0;
        foreach (SkillDefinition skill in sorted)
        {
            string line = $"- **{skill.Name}**: {Bound(Collapse(skill.Description), IndexDescriptionMaxCharacters)}";
            bool last = listed == sorted.Count - 1;
            if (sb.Length + line.Length + Environment.NewLine.Length + (last ? 0 : trailerRoom) > maxCharacters)
            {
                break;
            }

            sb.AppendLine(line);
            listed++;
        }

        if (listed < sorted.Count)
        {
            sb.AppendLine(Omitted(sorted.Count - listed));
        }

        return sb.ToString();
    }

    private static string Omitted(int count) => $"({count} more skill(s) not listed for lack of space.)";

    /// <summary>
    /// The section of a skill active in the turn: its instructions, and its files when it has any and
    /// <paramref name="canLoadFiles"/> (the step offers <c>load_skill</c> for it).
    /// </summary>
    public static string BuildActive(SkillDefinition skill, bool canLoadFiles)
    {
        ArgumentNullException.ThrowIfNull(skill);
        StringBuilder sb = new();
        sb.AppendLine($"## ACTIVE SKILL: {skill.Name}");
        sb.AppendLine("This skill was activated for this turn. Follow its instructions.");
        sb.AppendLine();
        sb.Append(Render(skill, heading: null, listFiles: canLoadFiles));
        return sb.ToString();
    }

    /// <summary>A skill as <c>load_skill</c> returns it: the heading, the instructions and the list of its files.</summary>
    public static string Render(SkillDefinition skill, string? heading, bool listFiles = true)
    {
        ArgumentNullException.ThrowIfNull(skill);
        StringBuilder sb = new();
        if (heading != null)
        {
            sb.AppendLine(heading);
            sb.AppendLine();
        }

        sb.AppendLine(skill.Instructions.TrimEnd());

        IReadOnlyList<string> files = listFiles ? skill.Resources?.List() ?? [] : [];
        if (files.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Files of this skill (read one with `{LoadSkillTool.ToolName}` name=\"{skill.Name}\" file=\"<path>\"):");
            foreach (string file in files)
            {
                sb.AppendLine($"- {file}");
            }
        }

        return sb.ToString();
    }

    private static string Collapse(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Bound(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
