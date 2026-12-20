using AITaskAgent.LLM.Support;
using AITaskAgent.Core.Commands;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.LLM.Skills;

/// <summary>
/// How a skill reaches the model, in the terms of the first format (<c>invocation: explicit|auto</c>). Kept for
/// compatibility: <see cref="SkillDefinition.DisableModelInvocation"/> and <see cref="SkillDefinition.UserInvocable"/> say it
/// now, with the names Claude Code gives them.
/// </summary>
public enum SkillInvocation
{
    /// <summary>
    /// Only when someone activates it (the user with <c>/name</c>, through <see cref="SkillActivation"/>), or a host grants
    /// it to a model expressly: until then it costs nothing, the model does not even see its name.
    /// </summary>
    Explicit,

    /// <summary>
    /// Listed by name and description in the system prompt of the steps that have it; the model loads its instructions
    /// with the <c>load_skill</c> tool when a task matches. The default.
    /// </summary>
    Auto
}

/// <summary>
/// A skill: instructions for a kind of task, written for the model, that enter its context only when needed. It follows
/// the Agent Skills format: a folder with a <c>SKILL.md</c> whose YAML frontmatter has <c>name</c> and
/// <c>description</c>, the instructions as the body, and optional files next to it (references, templates, scripts).
/// This framework also reads <c>user-invocable</c> and <c>disable-model-invocation</c> (<c>true|false</c>, the fields of
/// Claude Code, so its files work as they are), <c>argument-hint</c>, and the field of the first format,
/// <c>invocation: explicit|auto</c>, as an alias with a warning; any other field is kept in <see cref="Metadata"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Who can call it.</b> Two independent flags. <see cref="UserInvocable"/> (true by default): the skill is in the
/// <c>/</c> menu and the user can call <c>/name</c>. <see cref="DisableModelInvocation"/>: whether a model may use it on
/// its own (three values, see the property; false by default). As in Claude Code, a skill without the field is listed
/// to the model and loaded by it on its own; <c>disable-model-invocation: true</c> keeps every model from it, and the
/// first format's <c>invocation: explicit</c> keeps it out of the listings while a host may still grant it to a model.
/// </para>
/// <para>
/// Skills are written by people and loaded from sources (<see cref="ISkillSource"/>); the model reads them, it never
/// writes them. A skill with files keeps them behind <see cref="Resources"/>, which only reads inside the skill's folder.
/// Built in code with an object initializer: <see cref="Name"/> and <see cref="Description"/> are required and checked
/// when they are set (<see cref="SkillFormatException"/>).
/// </para>
/// </remarks>
public sealed record SkillDefinition
{
    /// <summary>Name of the frontmatter field of the first format that sets <see cref="Invocation"/> (an alias, with a warning).</summary>
    public const string InvocationField = "invocation";

    /// <summary>Name of the frontmatter field that sets <see cref="UserInvocable"/> (as in Claude Code).</summary>
    public const string UserInvocableField = "user-invocable";

    /// <summary>Name of the frontmatter field that sets <see cref="DisableModelInvocation"/> (as in Claude Code).</summary>
    public const string DisableModelInvocationField = "disable-model-invocation";

    /// <summary>Name of the frontmatter field that sets <see cref="ArgumentHint"/>.</summary>
    public const string ArgumentHintField = "argument-hint";

    /// <summary>Longest frontmatter <see cref="Parse"/> reads, in characters; a longer one is a format error.</summary>
    public const int MaxFrontmatterCharacters = 16 * 1024;

    /// <summary>Deepest nesting of maps and lists <see cref="Parse"/> accepts in the frontmatter (the top map is 1).</summary>
    public const int MaxFrontmatterDepth = 64;

    private static readonly IReadOnlyDictionary<string, JToken> NoMetadata = new Dictionary<string, JToken>();

    private readonly string _name = string.Empty;
    private readonly string _description = string.Empty;
    private readonly string _instructions = string.Empty;
    private readonly IReadOnlyDictionary<string, JToken> _metadata = NoMetadata;

    /// <summary>Name, unique in a registry; what <c>/name</c> and <c>load_skill</c> use.</summary>
    /// <exception cref="SkillFormatException">Not lowercase letters, digits and single hyphens (see <see cref="SlashInput.IsValidName"/>).</exception>
    public required string Name
    {
        get => _name;
        init => _name = SlashInput.IsValidName(value)
            ? value
            : throw new SkillFormatException(InvalidNameMessage(value));
    }

    /// <summary>What the skill is for and when to use it: the model and the <c>/</c> menu choose by it. Trimmed.</summary>
    /// <exception cref="SkillFormatException">Empty.</exception>
    public required string Description
    {
        get => _description;
        init => _description = string.IsNullOrWhiteSpace(value)
            ? throw new SkillFormatException("A skill needs a description; the model and the / menu choose by it.")
            : value.Trim();
    }

    /// <summary>The body of <c>SKILL.md</c>: what the model reads when the skill is loaded or activated.</summary>
    public string Instructions
    {
        get => _instructions;
        init => _instructions = value ?? string.Empty;
    }

    /// <summary>
    /// Whether the user can call it with <c>/name</c> and it appears in the <c>/</c> menu (<c>user-invocable</c>). True by
    /// default. False leaves it to the models that have it: <c>/name</c> of it is refused with that reason.
    /// </summary>
    public bool UserInvocable { get; init; } = true;

    /// <summary>
    /// Whether a model may use it on its own (<c>disable-model-invocation</c>):
    /// <list type="bullet">
    /// <item><description><c>true</c>: never. It is not listed in any system prompt, <c>load_skill</c> refuses it, and the
    /// agent coordinator does not give it to its agents; only the user brings it in, with <c>/name</c>.</description></item>
    /// <item><description><c>false</c> (the default, also when the file leaves the field out, as in Claude Code): listed
    /// by name and description in the system prompt of the steps that have it, and loaded with <c>load_skill</c> (the
    /// first format's <c>auto</c>).</description></item>
    /// <item><description><c>null</c>, the first format's <c>invocation: explicit</c>: a step that has it does not list it,
    /// as with <c>true</c>, but a host that grants it to a model expressly (the agent coordinator, to an agent whose file
    /// names it) offers it there as with <c>false</c>.</description></item>
    /// </list>
    /// </summary>
    public bool? DisableModelInvocation { get; init; } = false;

    /// <summary>
    /// The same in the terms of the first format: <see cref="SkillInvocation.Auto"/> when
    /// <see cref="DisableModelInvocation"/> is false (the default), else <see cref="SkillInvocation.Explicit"/>. Setting it
    /// sets <see cref="DisableModelInvocation"/>: auto to false, explicit to null.
    /// </summary>
    public SkillInvocation Invocation
    {
        get => DisableModelInvocation == false ? SkillInvocation.Auto : SkillInvocation.Explicit;
        init => DisableModelInvocation = value == SkillInvocation.Auto ? false : null;
    }

    /// <summary>Whether a step that has it lists it to its model (<see cref="DisableModelInvocation"/> is false).</summary>
    public bool ListedToModel => DisableModelInvocation == false;

    /// <summary>
    /// What <see cref="Parse"/> found in the frontmatter that its author should fix, such as the field of the first
    /// format; the skill sources log them. Empty for a skill built in code.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>What the arguments of <c>/name</c> are (<c>&lt;file or folder&gt;</c>), shown in the <c>/</c> menu; null for none.</summary>
    public string? ArgumentHint { get; init; }

    /// <summary>The skill's files, or null when it has none.</summary>
    public ISkillResources? Resources { get; init; }

    /// <summary>
    /// Frontmatter fields other than name, description, user-invocable, disable-model-invocation, invocation and
    /// argument-hint, as JSON: scalars as strings
    /// (<c>null</c> or <c>~</c> as a JSON null), maps as objects, lists as arrays.
    /// </summary>
    public IReadOnlyDictionary<string, JToken> Metadata
    {
        get => _metadata;
        init => _metadata = value ?? NoMetadata;
    }

    /// <summary>Where it was loaded from (a path), for messages; null for a skill built in code.</summary>
    public string? Source { get; init; }

    /// <summary>
    /// Reads the text of a <c>SKILL.md</c>: YAML frontmatter between two <c>---</c> lines, then the instructions.
    /// </summary>
    /// <remarks>
    /// The frontmatter is read with a bounded, non-recursive reader: at most <see cref="MaxFrontmatterCharacters"/>
    /// characters and <see cref="MaxFrontmatterDepth"/> levels of nesting, one YAML document, no anchors or aliases, no
    /// key twice in a map. <c>name</c>, <c>description</c>, <c>invocation</c> and <c>argument-hint</c> must be text;
    /// <c>user-invocable</c> and <c>disable-model-invocation</c>, <c>true</c> or <c>false</c>. The first format's
    /// <c>invocation</c> is read as an alias with a warning (<see cref="Warnings"/>): <c>auto</c> is
    /// <c>disable-model-invocation: false</c> (the default), <c>explicit</c> sets it to null (not listed, grantable), and
    /// it combines with <c>user-invocable</c>; when <c>disable-model-invocation</c> is there too, it wins and
    /// <c>invocation</c> is ignored, with a warning. Without either, the skill is listed to the model
    /// (<see cref="DisableModelInvocation"/> false), as in Claude Code.
    /// </remarks>
    /// <param name="skillMarkdown">The file's text.</param>
    /// <param name="resources">The skill's files, or null.</param>
    /// <param name="source">Where the text comes from, for messages.</param>
    /// <exception cref="SkillFormatException">No frontmatter, invalid or oversized YAML, a missing or invalid name or
    /// description, a required field that is not text, a duplicated key, an <c>invocation</c> other than explicit or auto,
    /// or a <c>user-invocable</c> or <c>disable-model-invocation</c> other than true or false.</exception>
    public static SkillDefinition Parse(string skillMarkdown, ISkillResources? resources = null, string? source = null)
    {
        ArgumentNullException.ThrowIfNull(skillMarkdown);

        (string frontmatter, string body) = Split(skillMarkdown, source);
        JObject fields = ReadFrontmatter(frontmatter, source);

        string? name = Text(fields, "name", source);
        string? description = Text(fields, "description", source);
        string? invocationText = Text(fields, InvocationField, source);
        string? argumentHint = Text(fields, ArgumentHintField, source);

        if (name is null || !SlashInput.IsValidName(name))
        {
            throw new SkillFormatException(InvalidNameMessage(name ?? string.Empty), source);
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            throw new SkillFormatException($"Skill '{name}' has no description; the model and the / menu choose by it.", source);
        }

        SkillInvocation? legacy = invocationText?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "explicit" => SkillInvocation.Explicit,
            "auto" => SkillInvocation.Auto,
            _ => throw new SkillFormatException($"'{InvocationField}: {invocationText}' is not valid: use explicit or auto.", source)
        };

        bool? userInvocable = Flag(fields, UserInvocableField, source);
        bool? disableModelInvocation = Flag(fields, DisableModelInvocationField, source);
        List<string> warnings = [];
        bool explicitOnly = false;
        if (legacy is { } old)
        {
            string written = old == SkillInvocation.Auto ? "auto" : "explicit";
            if (disableModelInvocation != null)
            {
                warnings.Add($"'{InvocationField}: {written}' is ignored: '{DisableModelInvocationField}' is set too, and it wins. Remove '{InvocationField}'.");
            }
            else
            {
                explicitOnly = old == SkillInvocation.Explicit;
                disableModelInvocation = false;
                warnings.Add(old == SkillInvocation.Auto
                    ? $"'{InvocationField}: auto' is the first format: write '{DisableModelInvocationField}: false' instead."
                    : $"'{InvocationField}: explicit' is the first format: it keeps the skill out of the model's listings but lets a host grant it to an agent. Write '{DisableModelInvocationField}: true' if no model should ever load the skill (not even an agent it is granted to); remove it to list the skill to the model.");
            }
        }

        Dictionary<string, JToken> metadata = fields.Properties()
            .Where(p => p.Name is not ("name" or "description" or InvocationField or ArgumentHintField or UserInvocableField or DisableModelInvocationField))
            .ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);

        return new SkillDefinition
        {
            Name = name,
            Description = description,
            Instructions = body,
            UserInvocable = userInvocable ?? true,
            DisableModelInvocation = explicitOnly ? null : disableModelInvocation ?? false,
            Warnings = warnings,
            ArgumentHint = string.IsNullOrWhiteSpace(argumentHint) ? null : argumentHint.Trim(),
            Resources = resources,
            Metadata = metadata,
            Source = source
        };
    }

    private static string InvalidNameMessage(string name) =>
        $"'{name}' is not a valid skill name: use lowercase letters, digits and single hyphens, " +
        $"at most {SlashInput.MaxNameLength} characters, not starting or ending with a hyphen.";

    /// <summary>Frontmatter and body; the body without the blank lines that separate it from the frontmatter.</summary>
    private static (string Frontmatter, string Body) Split(string text, string? source) =>
        MarkdownFrontmatter.Split(text, "SKILL.md", message => new SkillFormatException(message, source));

    /// <summary>The frontmatter as a JSON object (<see cref="MarkdownFrontmatter.ReadFields"/>), with the limits of a skill.</summary>
    private static JObject ReadFrontmatter(string frontmatter, string? source) =>
        MarkdownFrontmatter.ReadFields(frontmatter, MaxFrontmatterCharacters, MaxFrontmatterDepth, (message, inner) => new SkillFormatException(message, source, inner));

    /// <summary>A field that must be <c>true</c> or <c>false</c> (any case): its value, null when absent or null.</summary>
    private static bool? Flag(JObject fields, string key, string? source) => Text(fields, key, source)?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "true" => true,
        "false" => false,
        var other => throw new SkillFormatException($"'{key}: {other}' is not valid: use true or false.", source)
    };

    /// <summary>A field that must be text: its value, null when absent or null, an error for a map or a list.</summary>
    private static string? Text(JObject fields, string key, string? source) => fields[key] switch
    {
        null => null,
        JValue { Type: JTokenType.Null } => null,
        JValue { Type: JTokenType.String } value => (string?)value,
        _ => throw new SkillFormatException($"The field '{key}' must be text, not a map or a list.", source)
    };
}

/// <summary>A skill that cannot be read: a <c>SKILL.md</c> without valid frontmatter, a bad name, a missing description.</summary>
public sealed class SkillFormatException : FormatException
{
    /// <summary>The error, with where it comes from when known.</summary>
    public SkillFormatException(string message, string? source = null, Exception? inner = null)
        : base(source == null ? message : $"{source}: {message}", inner)
    {
        SkillSource = source;
    }

    /// <summary>Where the skill comes from (a path), or null.</summary>
    public string? SkillSource { get; }
}
