using AITaskAgent.Core;
using AITaskAgent.Core.Commands;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Diagnostics;

namespace AITaskAgent.LLM.Skills;

/// <summary>
/// The one tool through which the model reads skills: <c>load_skill(name)</c> returns a skill's instructions and the
/// list of its files, <c>load_skill(name, file)</c> one of those files. A step adds it on its own when it has auto
/// skills (or a skill with files is active in the turn); it only reaches the skills it was built with.
/// </summary>
/// <remarks>
/// Errors (an unknown skill, a skill no model may load, a file outside the skill or too large) are returned as the call's
/// text, so the model can correct itself without the step logging a tool failure.
/// </remarks>
public sealed class LoadSkillTool : LlmTool
{
    /// <summary>The tool's name.</summary>
    public const string ToolName = "load_skill";

    private static readonly BinaryData Schema = BinaryData.FromString("""
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "description": "Name of the skill, as listed under SKILLS." },
            "file": { "type": "string", "description": "Optional. A file of the skill, by the relative path listed when the skill was loaded." }
          },
          "required": ["name"]
        }
        """);

    private readonly Dictionary<string, SkillDefinition> _skills;
    private readonly HashSet<string> _refused;

    /// <summary>A tool that reads <paramref name="skills"/>.</summary>
    public LoadSkillTool(IEnumerable<SkillDefinition> skills) : this(skills, [])
    {
    }

    /// <summary>
    /// A tool that reads <paramref name="skills"/> and refuses <paramref name="refused"/> by name, saying that no model may
    /// load them (<see cref="SkillDefinition.DisableModelInvocation"/>): only the user calls them, with <c>/name</c>.
    /// </summary>
    public LoadSkillTool(IEnumerable<SkillDefinition> skills, IEnumerable<SkillDefinition> refused)
    {
        ArgumentNullException.ThrowIfNull(skills);
        ArgumentNullException.ThrowIfNull(refused);
        _skills = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (SkillDefinition skill in skills)
        {
            _skills[skill.Name] = skill;
        }

        _refused = new HashSet<string>(refused.Select(s => s.Name).Where(n => !_skills.ContainsKey(n)), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The skills it can read, by name.</summary>
    public IReadOnlyCollection<string> SkillNames => _skills.Keys;

    /// <inheritdoc/>
    public override string Name => ToolName;

    /// <inheritdoc/>
    public override string Description =>
        "Loads the full instructions of a skill listed under SKILLS, by name; with 'file', reads one of the skill's files.";

    /// <inheritdoc/>
    public override string? UsageGuidelines =>
        "When a task matches a skill's description, load that skill before starting and follow its instructions.";

    /// <inheritdoc/>
    public override bool IsReadOnly => true;

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => Schema;

    /// <inheritdoc/>
    public override string SummarizeResult(string argumentsJson, string result)
    {
        (string? name, string? file) = ReadArguments(argumentsJson);
        return $"[skill loaded] {name}{(string.IsNullOrWhiteSpace(file) ? "" : " / " + file)} ({result.Length} chars; load it again if you need it)";
    }

    /// <inheritdoc/>
    protected override void EnrichActivityBefore(Activity? activity, string argumentsJson, PipelineContext context)
    {
        if (activity != null)
        {
            (string? name, string? file) = ReadArguments(argumentsJson);
            activity.SetTag(AITaskAgentConstants.TelemetryTags.SkillName, name);
            activity.SetTag("skill.file", file);
        }
    }

    /// <inheritdoc/>
    protected override async Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
    {
        (string? name, string? file) = ReadArguments(argumentsJson);

        if (!string.IsNullOrWhiteSpace(name) && _refused.Contains(name.Trim().TrimStart('/')))
        {
            string refusedName = name.Trim().TrimStart('/');
            return $"Error: the skill '{refusedName}' cannot be loaded by a model ({SkillDefinition.DisableModelInvocationField}: true); only the user can call it, with /{refusedName}.";
        }

        if (string.IsNullOrWhiteSpace(name) || !_skills.TryGetValue(name.Trim().TrimStart('/'), out SkillDefinition? skill))
        {
            string available = string.Join(", ", _skills.Keys.Order(StringComparer.Ordinal));
            return Closest(name) is { } closest
                ? $"Error: there is no skill '{name}'. Did you mean '{closest}'? Available skills: {available}."
                : $"Error: there is no skill '{name}'. Available skills: {available}.";
        }

        if (string.IsNullOrWhiteSpace(file))
        {
            string instructions = SkillPrompt.Render(skill, heading: $"# Skill: {skill.Name}");
            logger.LogInformation("Skill {Skill} loaded by the model ({Chars} chars)", skill.Name, instructions.Length);
            return instructions;
        }

        if (skill.Resources == null)
        {
            return $"Error: the skill '{skill.Name}' has no files.";
        }

        try
        {
            string text = await skill.Resources.ReadAsync(file.Trim(), cancellationToken);
            logger.LogDebug("Skill {Skill}: file {File} read by the model ({Chars} chars)", skill.Name, file.Trim(), text.Length);
            return text;
        }
        catch (SkillResourceException ex)
        {
            return "Error: " + ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file that exists but cannot be read (locked, no permission) is the model's problem to route around, not a
            // failure of the whole tool call.
            logger.LogWarning(ex, "Skill {Skill}: file {File} could not be read", skill.Name, file.Trim());
            return $"Error: the file '{file.Trim()}' of the skill '{skill.Name}' could not be read ({ex.Message}).";
        }
    }

    /// <summary>
    /// The skill a wrong name most likely meant: the longest skill name the text contains or that contains it (a model
    /// that glued words to the name), else the nearest by edit distance within a third of its length; null if none fits
    /// (<see cref="NameSuggestion.Closest"/>).
    /// </summary>
    private string? Closest(string? name) => NameSuggestion.Closest(name, _skills.Keys);

    private static (string? Name, string? File) ReadArguments(string argumentsJson)
    {
        try
        {
            JObject args = string.IsNullOrWhiteSpace(argumentsJson) ? [] : JObject.Parse(argumentsJson);
            return (args.Value<string>("name"), args.Value<string>("file"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidCastException or FormatException or ArgumentException)
        {
            return (null, null);
        }
    }
}
