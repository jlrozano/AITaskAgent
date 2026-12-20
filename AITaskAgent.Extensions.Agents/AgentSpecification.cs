using AITaskAgent.Core.Commands;
using AITaskAgent.LLM.Configuration;
using Newtonsoft.Json.Linq;
using System.Globalization;

namespace AITaskAgent.Agents;

/// <summary>Where an agent the principal can launch comes from.</summary>
public enum AgentOrigin
{
    /// <summary>The fixed catalog the host gave the coordinator (<see cref="AgentCoordinatorStep.Agents"/>).</summary>
    Catalog,

    /// <summary>Created during the conversation: it lasts the whole conversation (several flows, rest and resume), not beyond.</summary>
    Conversation,

    /// <summary>Kept in the persistent library (<see cref="IAgentLibrary"/>): every conversation sees it.</summary>
    Library
}

/// <summary>What an agent can be in a coordinator: its principal, a sub-agent the principal launches, or either.</summary>
public enum AgentMode
{
    /// <summary>A sub-agent only: the principal launches it. The default.</summary>
    Subagent,

    /// <summary>A principal only: a coordinator can take it as its principal, never launch it.</summary>
    Primary,

    /// <summary>Either: a principal, or a sub-agent of another principal.</summary>
    All
}

/// <summary>A model an agent can be created with: a provider of the LLM environment and one of its models.</summary>
/// <param name="Provider">The key of the provider in <c>LlmEnvironment.Providers</c>.</param>
/// <param name="Model">The model name, as a profile names it.</param>
public sealed record AgentModelChoice(string Provider, string Model);

/// <summary>
/// The definition of an agent: what it does, its instructions, the model it runs on and its tools and skills, by name.
/// It is what an agent file says (<see cref="ToMarkdown"/>, <see cref="ParseMarkdown"/>), what the agent creator defines
/// and what the library and the saved state of a flow keep; it carries no key, no endpoint and no code. The step is built
/// from it every time it is needed.
/// </summary>
/// <remarks>
/// <para>
/// Its model is a profile of the LLM environment (<see cref="Profile"/>) or a provider and a model of it
/// (<see cref="Provider"/> and <see cref="Model"/>), never both; with neither, whoever builds it gives a profile (a
/// catalog's default one). The two are separate fields because a model name may contain <c>/</c>.
/// </para>
/// <para>
/// The agent file is Markdown with a YAML frontmatter, the form agents take in Claude Code (<c>.claude/agents</c>) and
/// Copilot (<c>.agent.md</c>): <c>name</c>, <c>description</c>, <c>mode</c> (<c>primary</c>, <c>subagent</c> or
/// <c>all</c>), <c>profile</c> or <c>provider</c> and <c>model</c>, <c>inference</c> (a map, partial), <c>tools</c>,
/// <c>skills</c>, <c>prompt</c> (the template of the user message), <c>user-invocable</c> and
/// <c>disable-model-invocation</c> (<c>true|false</c>, named as the fields of a Claude Code skill) and, for the library,
/// <c>created-at</c>; the body is the system prompt.
/// </para>
/// <para>
/// <b>Mode and the two flags.</b> <see cref="Mode"/> says what the agent can be in a coordinator (its principal, a
/// sub-agent, or either); the flags say who may launch it once it is a sub-agent: <see cref="UserInvocable"/> the user
/// (<c>/name task</c>, and its entry in the <c>/</c> menu), <see cref="DisableModelInvocation"/> not the principal (no
/// <c>agent_&lt;name&gt;</c> tool, and <c>launch_agent</c> and <c>run_plan</c> refuse it). A <c>primary</c> agent is never
/// launched, so the flags do not apply to it.
/// </para>
/// </remarks>
/// <param name="Name">Name of the agent: lowercase letters, digits and single hyphens (<see cref="SlashInput.IsValidName"/>).</param>
/// <param name="Description">What the agent does, as the principal reads it.</param>
/// <param name="SystemPrompt">Its instructions (the agent's system prompt, see <see cref="LlmAgent.SystemPrompt"/>).</param>
/// <param name="Provider">The key of its provider in the LLM environment, with <see cref="Model"/>; null when it names a <see cref="Profile"/> or none.</param>
/// <param name="Model">Its model on <see cref="Provider"/>; null with it.</param>
/// <param name="Tools">Names of its tools.</param>
/// <param name="Skills">Names of its skills.</param>
/// <param name="Origin">Where it comes from.</param>
/// <param name="CreatedAt">When it was created (<see cref="DateTimeOffset.MinValue"/> when unknown).</param>
public sealed record AgentSpecification(
    string Name,
    string Description,
    string SystemPrompt,
    string? Provider,
    string? Model,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> Skills,
    AgentOrigin Origin,
    DateTimeOffset CreatedAt)
{
    /// <summary>
    /// Format version of <see cref="ToJson"/>: 2 adds <c>profile</c>, <c>mode</c>, <c>inference</c> and <c>prompt</c>; 3 adds
    /// <c>userInvocable</c> and <c>disableModelInvocation</c>.
    /// </summary>
    public const int FormatVersion = 3;

    /// <summary>Name of the agent file's field that sets <see cref="UserInvocable"/>.</summary>
    public const string UserInvocableField = "user-invocable";

    /// <summary>Name of the agent file's field that sets <see cref="DisableModelInvocation"/>.</summary>
    public const string DisableModelInvocationField = "disable-model-invocation";

    /// <summary>Name of the profile of the LLM environment it runs on; null when it names a provider and a model, or none.</summary>
    public string? Profile { get; init; }

    /// <summary>What it can be in a coordinator. <see cref="AgentMode.Subagent"/> by default.</summary>
    public AgentMode Mode { get; init; } = AgentMode.Subagent;

    /// <summary>Its inference settings over those of its profile (<see cref="LlmAgent.InferenceOverrides"/>); null: none.</summary>
    public LlmInferenceSettings? Inference { get; init; }

    /// <summary>Template of its user message (<see cref="LlmAgent.PromptTemplate"/>); null: none.</summary>
    public string? PromptTemplate { get; init; }

    /// <summary>
    /// Whether the user can launch it with <c>/name task</c> and it appears in the <c>/</c> menu (<c>user-invocable</c>).
    /// True by default.
    /// </summary>
    public bool UserInvocable { get; init; } = true;

    /// <summary>
    /// Whether the principal is kept from launching it (<c>disable-model-invocation</c>): no <c>agent_&lt;name&gt;</c> tool,
    /// left out of <c>list_agents</c>, refused by <c>launch_agent</c> and <c>run_plan</c>. False by default.
    /// </summary>
    public bool DisableModelInvocation { get; init; }

    /// <summary>Whether it names its model as a provider and a model (instead of a profile).</summary>
    public bool HasExplicitModel => !string.IsNullOrWhiteSpace(Provider) && !string.IsNullOrWhiteSpace(Model);

    /// <summary>The same agent with another origin (an agent of the conversation saved to the library).</summary>
    public AgentSpecification WithOrigin(AgentOrigin origin) => this with { Origin = origin };

    /// <summary>
    /// Why the fields that name its model do not fit together, or null: a profile and a provider or model at once, or a
    /// provider without a model (or the other way round).
    /// </summary>
    public string? ModelProblem() =>
        (!string.IsNullOrWhiteSpace(Profile), !string.IsNullOrWhiteSpace(Provider), !string.IsNullOrWhiteSpace(Model)) switch
        {
            (true, false, false) or (false, true, true) or (false, false, false) => null,
            (true, _, _) => "it names a profile and a provider or a model: use 'profile', or 'provider' and 'model', not both",
            _ => "'provider' and 'model' go together: give both, or a 'profile' instead"
        };

    /// <summary>The specification as plain JSON: what the saved state of a flow keeps (version <see cref="FormatVersion"/>).</summary>
    public JObject ToJson()
    {
        JObject json = new()
        {
            ["version"] = FormatVersion,
            ["name"] = Name,
            ["description"] = Description,
            ["systemPrompt"] = SystemPrompt,
            ["provider"] = Provider,
            ["model"] = Model,
            ["profile"] = Profile,
            ["mode"] = ModeText(Mode),
            ["tools"] = new JArray(Tools.Select(t => (JToken)t)),
            ["skills"] = new JArray(Skills.Select(s => (JToken)s)),
            ["origin"] = Origin.ToString(),
            ["createdAt"] = CreatedAt.ToString("O", CultureInfo.InvariantCulture)
        };
        if (Inference is { } inference && inference.Options.HasValues)
        {
            json["inference"] = inference.Options.DeepClone();
        }

        if (PromptTemplate != null)
        {
            json["prompt"] = PromptTemplate;
        }

        json["userInvocable"] = UserInvocable;
        json["disableModelInvocation"] = DisableModelInvocation;
        return json;
    }

    /// <summary>Equal when every field is: the lists of tools and skills by their content, in order, and the inference by its JSON.</summary>
    public bool Equals(AgentSpecification? other) =>
        other is not null
        && Name == other.Name && Description == other.Description && SystemPrompt == other.SystemPrompt
        && Provider == other.Provider && Model == other.Model && Profile == other.Profile && Mode == other.Mode
        && PromptTemplate == other.PromptTemplate
        && UserInvocable == other.UserInvocable && DisableModelInvocation == other.DisableModelInvocation
        && JToken.DeepEquals(Inference?.Options, other.Inference?.Options)
        && Tools.SequenceEqual(other.Tools, StringComparer.Ordinal) && Skills.SequenceEqual(other.Skills, StringComparer.Ordinal)
        && Origin == other.Origin && CreatedAt == other.CreatedAt;

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(Name);
        hash.Add(Description);
        hash.Add(SystemPrompt);
        hash.Add(Provider);
        hash.Add(Model);
        hash.Add(Profile);
        hash.Add(Mode);
        hash.Add(PromptTemplate);
        hash.Add(UserInvocable);
        hash.Add(DisableModelInvocation);
        foreach (string tool in Tools)
        {
            hash.Add(tool);
        }

        foreach (string skill in Skills)
        {
            hash.Add(skill);
        }

        hash.Add(Origin);
        hash.Add(CreatedAt);
        return hash.ToHashCode();
    }

    /// <summary>
    /// Reads what <see cref="ToJson"/> wrote, in version 1 (provider and model required), 2 or 3 (the flags; absent, their
    /// defaults). False, with the reason,
    /// when the version is not one this code reads, a field is missing or of another type, or the name is not valid: the
    /// caller skips it with a warning. Never throws for the content of <paramref name="json"/>.
    /// </summary>
    public static bool TryFromJson(JObject json, out AgentSpecification? specification, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(json);
        specification = null;
        long formatVersion = 1;
        if (json["version"] is { } version)
        {
            if (version.Type != JTokenType.Integer || (long)version is < 1 or > FormatVersion)
            {
                problem = $"format version '{version}' is not one this version reads (1 to {FormatVersion})";
                return false;
            }

            formatVersion = (long)version;
        }

        string? name = Text(json, "name");
        string? description = Text(json, "description");
        string? prompt = Text(json, "systemPrompt");
        string? provider = Text(json, "provider");
        string? model = Text(json, "model");
        string? profile = Text(json, "profile");
        if (!SlashInput.IsValidName(name))
        {
            problem = $"'{name}' is not a valid agent name";
            return false;
        }

        if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(prompt))
        {
            problem = "description and systemPrompt are required, as text";
            return false;
        }

        if (formatVersion == 1 && (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model)))
        {
            problem = "description, systemPrompt, provider and model are required, as text";
            return false;
        }

        if (!TryNames(json, "tools", out List<string>? tools) || !TryNames(json, "skills", out List<string>? skills))
        {
            problem = "tools and skills must be lists of names";
            return false;
        }

        if (!TryMode(Text(json, "mode"), out AgentMode mode))
        {
            problem = $"mode '{Text(json, "mode")}' is not primary, subagent or all";
            return false;
        }

        if (json["inference"] is { Type: not JTokenType.Null } inference and not JObject)
        {
            problem = "inference must be an object";
            return false;
        }

        if (!TryFlag(json, "userInvocable", true, out bool userInvocable) || !TryFlag(json, "disableModelInvocation", false, out bool disableModelInvocation))
        {
            problem = "userInvocable and disableModelInvocation must be booleans";
            return false;
        }

        AgentOrigin origin = Enum.TryParse(Text(json, "origin"), out AgentOrigin parsed) ? parsed : AgentOrigin.Library;
        DateTimeOffset createdAt = json["createdAt"] switch
        {
            JValue { Value: DateTimeOffset moment } => moment,
            JValue { Value: DateTime date } => new DateTimeOffset(date.ToUniversalTime(), TimeSpan.Zero),
            JValue { Value: string text } when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset read) => read,
            _ => DateTimeOffset.MinValue
        };

        specification = new AgentSpecification(name, description, prompt, Blank(provider), Blank(model), tools, skills, origin, createdAt)
        {
            Profile = Blank(profile),
            Mode = mode,
            Inference = json["inference"] is JObject options && options.HasValues ? new LlmInferenceSettings { Options = (JObject)options.DeepClone() } : null,
            PromptTemplate = Text(json, "prompt"),
            UserInvocable = userInvocable,
            DisableModelInvocation = disableModelInvocation
        };
        problem = specification.ModelProblem();
        if (problem != null)
        {
            specification = null;
            return false;
        }

        return true;

        static string? Text(JObject json, string field) => json[field] is JValue { Type: JTokenType.String } value ? (string?)value : null;

        static bool TryFlag(JObject json, string field, bool fallback, out bool value)
        {
            switch (json[field])
            {
                case null or { Type: JTokenType.Null }:
                    value = fallback;
                    return true;
                case JValue { Type: JTokenType.Boolean } flag:
                    value = (bool)flag;
                    return true;
                default:
                    value = fallback;
                    return false;
            }
        }

        static bool TryNames(JObject json, string field, out List<string> names)
        {
            names = [];
            switch (json[field])
            {
                case null or { Type: JTokenType.Null }:
                    return true;
                case JArray array when array.All(t => t.Type == JTokenType.String):
                    names = [.. array.Select(t => (string)t!)];
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>The text of a mode in an agent file and in JSON: <c>primary</c>, <c>subagent</c> or <c>all</c>.</summary>
    public static string ModeText(AgentMode mode) => mode switch
    {
        AgentMode.Primary => "primary",
        AgentMode.All => "all",
        _ => "subagent"
    };

    /// <summary>Reads a mode (ignoring case); null or blank is <see cref="AgentMode.Subagent"/>.</summary>
    public static bool TryMode(string? text, out AgentMode mode)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case null or "" or "subagent":
                mode = AgentMode.Subagent;
                return true;
            case "primary":
                mode = AgentMode.Primary;
                return true;
            case "all":
                mode = AgentMode.All;
                return true;
            default:
                mode = AgentMode.Subagent;
                return false;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // THE AGENT FILE (.md)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// The agent as an agent file: a YAML frontmatter (text values double-quoted, lists and <c>inference</c> in flow
    /// form) and the system prompt as the body. <see cref="ParseMarkdown"/> reads it back to an equal specification
    /// (with the origin the reader gives). The flags are written only when they are not their defaults
    /// (<c>user-invocable: false</c>, <c>disable-model-invocation: true</c>).
    /// </summary>
    public string ToMarkdown()
    {
        System.Text.StringBuilder sb = new();
        sb.Append("---\n");
        sb.Append("name: ").Append(LLM.Support.MarkdownFrontmatter.Quote(Name)).Append('\n');
        sb.Append("description: ").Append(LLM.Support.MarkdownFrontmatter.Quote(Description)).Append('\n');
        sb.Append("mode: ").Append(ModeText(Mode)).Append('\n');
        if (!string.IsNullOrWhiteSpace(Profile))
        {
            sb.Append("profile: ").Append(LLM.Support.MarkdownFrontmatter.Quote(Profile)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(Provider))
        {
            sb.Append("provider: ").Append(LLM.Support.MarkdownFrontmatter.Quote(Provider)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(Model))
        {
            sb.Append("model: ").Append(LLM.Support.MarkdownFrontmatter.Quote(Model)).Append('\n');
        }

        if (Inference is { } inference && inference.Options.HasValues)
        {
            sb.Append("inference: ").Append(inference.Options.ToString(Newtonsoft.Json.Formatting.None)).Append('\n');
        }

        sb.Append("tools: [").Append(string.Join(", ", Tools.Select(LLM.Support.MarkdownFrontmatter.Quote))).Append("]\n");
        sb.Append("skills: [").Append(string.Join(", ", Skills.Select(LLM.Support.MarkdownFrontmatter.Quote))).Append("]\n");
        if (!UserInvocable)
        {
            sb.Append(UserInvocableField).Append(": false\n");
        }

        if (DisableModelInvocation)
        {
            sb.Append(DisableModelInvocationField).Append(": true\n");
        }

        if (PromptTemplate != null)
        {
            sb.Append("prompt: ").Append(LLM.Support.MarkdownFrontmatter.Quote(PromptTemplate)).Append('\n');
        }

        if (CreatedAt != DateTimeOffset.MinValue)
        {
            sb.Append("created-at: ").Append(LLM.Support.MarkdownFrontmatter.Quote(CreatedAt.ToString("O", CultureInfo.InvariantCulture))).Append('\n');
        }

        sb.Append("---\n\n");
        sb.Append(SystemPrompt.ReplaceLineEndings("\n").Trim('\n'));
        sb.Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Reads an agent file (see <see cref="AgentSpecification"/>). <c>name</c>, <c>description</c> and a body are
    /// required; <c>mode</c> defaults to <c>subagent</c>; <c>profile</c> or <c>provider</c> and <c>model</c> (or none of
    /// them); <c>inference</c> is a map whose values that read as numbers or booleans become numbers and booleans;
    /// <c>tools</c> and <c>skills</c> are lists of names (or one name); <c>prompt</c> is the template of the user message;
    /// <c>user-invocable</c> (true by default) and <c>disable-model-invocation</c> (false by default) are <c>true</c> or
    /// <c>false</c>. A field it does not know is left out.
    /// </summary>
    /// <param name="markdown">The text of the file.</param>
    /// <param name="origin">The origin the specification gets.</param>
    /// <param name="source">Where the text comes from (a path), for the messages.</param>
    /// <param name="readPrompt">
    /// Reads a <c>prompt</c> that is one line ending in <c>.md</c> as the name of a file (relative to the agent file);
    /// null keeps it as text.
    /// </param>
    /// <exception cref="AgentFormatException">The file does not follow the format; the message says why.</exception>
    public static AgentSpecification ParseMarkdown(string markdown, AgentOrigin origin = AgentOrigin.Catalog, string? source = null, Func<string, string>? readPrompt = null)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        (string frontmatter, string body) = LLM.Support.MarkdownFrontmatter.Split(markdown, "An agent file", message => new AgentFormatException(message, source));
        JObject fields = LLM.Support.MarkdownFrontmatter.ReadFields(
            frontmatter, LLM.Support.MarkdownFrontmatter.DefaultMaxCharacters, LLM.Support.MarkdownFrontmatter.DefaultMaxDepth,
            (message, inner) => new AgentFormatException(message, source, inner));

        string? name = FieldText(fields, "name", source);
        if (!SlashInput.IsValidName(name))
        {
            throw new AgentFormatException($"'{name}' is not a valid agent name: use lowercase letters, digits and single hyphens, at most {SlashInput.MaxNameLength} characters.", source);
        }

        string? description = FieldText(fields, "description", source);
        if (string.IsNullOrWhiteSpace(description))
        {
            throw new AgentFormatException($"Agent '{name}' has no description; whoever launches it chooses by it.", source);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new AgentFormatException($"Agent '{name}' has no instructions: the body of the file is its system prompt.", source);
        }

        string? modeText = FieldText(fields, "mode", source);
        if (!TryMode(modeText, out AgentMode mode))
        {
            throw new AgentFormatException($"'mode: {modeText}' is not valid: use primary, subagent or all.", source);
        }

        string? prompt = FieldText(fields, "prompt", source);
        if (prompt != null && readPrompt != null && !prompt.Contains('\n', StringComparison.Ordinal)
            && prompt.Trim().EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                prompt = readPrompt(prompt.Trim());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new AgentFormatException($"The prompt file '{prompt.Trim()}' of agent '{name}' cannot be read: {ex.Message}", source, ex);
            }
        }

        string? createdText = FieldText(fields, "created-at", source);
        DateTimeOffset createdAt = createdText != null && DateTimeOffset.TryParse(createdText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset read)
            ? read
            : DateTimeOffset.MinValue;

        AgentSpecification specification = new(
            name, description.Trim(), body, Blank(FieldText(fields, "provider", source)), Blank(FieldText(fields, "model", source)),
            FieldNames(fields, "tools", source), FieldNames(fields, "skills", source), origin, createdAt)
        {
            Profile = Blank(FieldText(fields, "profile", source)),
            Mode = mode,
            Inference = FieldInference(fields, source),
            PromptTemplate = prompt,
            UserInvocable = FieldFlag(fields, UserInvocableField, source) ?? true,
            DisableModelInvocation = FieldFlag(fields, DisableModelInvocationField, source) ?? false
        };

        if (specification.ModelProblem() is { } problem)
        {
            throw new AgentFormatException($"Agent '{name}': {problem}.", source);
        }

        return specification;
    }

    /// <summary>
    /// <see cref="ParseMarkdown"/> that does not throw: false, with the reason, when the file does not follow the format.
    /// </summary>
    public static bool TryParseMarkdown(string markdown, AgentOrigin origin, string? source, out AgentSpecification? specification, out string? problem)
    {
        try
        {
            specification = ParseMarkdown(markdown, origin, source);
            problem = null;
            return true;
        }
        catch (AgentFormatException ex)
        {
            specification = null;
            problem = ex.Message;
            return false;
        }
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string? FieldText(JObject fields, string key, string? source) => fields[key] switch
    {
        null => null,
        JValue { Type: JTokenType.Null } => null,
        JValue { Type: JTokenType.String } value => (string?)value,
        _ => throw new AgentFormatException($"The field '{key}' must be text, not a map or a list.", source)
    };

    private static bool? FieldFlag(JObject fields, string key, string? source) => FieldText(fields, key, source)?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "true" => true,
        "false" => false,
        var other => throw new AgentFormatException($"'{key}: {other}' is not valid: use true or false.", source)
    };

    private static List<string> FieldNames(JObject fields, string key, string? source) => fields[key] switch
    {
        null or JValue { Type: JTokenType.Null } => [],
        JValue { Type: JTokenType.String } one => string.IsNullOrWhiteSpace((string?)one) ? [] : [((string)one!).Trim()],
        JArray list when list.All(t => t.Type == JTokenType.String) =>
            [.. list.Select(t => ((string)t!).Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal)],
        _ => throw new AgentFormatException($"The field '{key}' must be a list of names.", source)
    };

    private static LlmInferenceSettings? FieldInference(JObject fields, string? source)
    {
        switch (fields["inference"])
        {
            case null or JValue { Type: JTokenType.Null }:
                return null;
            case JObject map:
                JObject options = (JObject)Typed(map);
                return options.HasValues ? new LlmInferenceSettings { Options = options } : null;
            default:
                throw new AgentFormatException("The field 'inference' must be a map of settings (temperature: 0.2, ...).", source);
        }
    }

    /// <summary>The frontmatter reads every scalar as text: those that read as a boolean or a number become one.</summary>
    private static JToken Typed(JToken token) => token switch
    {
        JObject map => new JObject(map.Properties().Select(p => new JProperty(p.Name, Typed(p.Value)))),
        JArray list => new JArray(list.Select(Typed)),
        JValue { Type: JTokenType.String } value when (string?)value is { } text => text.Trim() switch
        {
            "true" or "True" or "TRUE" => true,
            "false" or "False" or "FALSE" => false,
            var t when long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out long whole) => whole,
            var t when double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double real) => real,
            _ => value.DeepClone()
        },
        _ => token.DeepClone()
    };
}

/// <summary>An agent file that does not follow the format (<see cref="AgentSpecification.ParseMarkdown"/>).</summary>
public sealed class AgentFormatException : FormatException
{
    /// <summary>The error, with where it comes from when known.</summary>
    public AgentFormatException(string message, string? source = null, Exception? inner = null)
        : base(source == null ? message : $"{source}: {message}", inner)
    {
        AgentSource = source;
    }

    /// <summary>Where the agent file comes from (a path), or null.</summary>
    public string? AgentSource { get; }
}
