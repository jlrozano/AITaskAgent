using AITaskAgent.Core.Commands;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;

namespace AITaskAgent.Agents;

/// <summary>
/// The rules of <see cref="AgentCreationOptions"/> for one flow: what a new agent may have (models, tools, skills), the
/// check of a specification against it and the step built from a specification that passes. Built once per session,
/// outside its lock (reading the LLM environment may bind configuration).
/// </summary>
internal sealed partial class AgentFactory
{
    /// <summary>Longest description of an agent.</summary>
    public const int MaxDescriptionLength = 1000;

    /// <summary>Longest system prompt of an agent.</summary>
    public const int MaxSystemPromptLength = 20000;

    private readonly AgentCreationOptions _options;
    private readonly Dictionary<(string Provider, string Model), (AgentModelChoice Choice, LlmProvider? Provider)> _models = [];
    private readonly Dictionary<string, LlmProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SkillDefinition> _skills = new(StringComparer.Ordinal);
    private readonly IReadOnlySet<string> _reserved;
    private readonly IReadOnlyList<ITool> _sharedTools;
    private readonly IReadOnlyList<SkillDefinition> _sharedSkills;

    public AgentFactory(
        AgentCreationOptions options, IServiceProvider services, ILogger logger, IReadOnlySet<string>? reservedNames = null,
        IReadOnlyList<ITool>? sharedTools = null, IReadOnlyList<SkillDefinition>? sharedSkills = null)
    {
        _options = options;
        _reserved = reservedNames ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _sharedTools = sharedTools ?? [];
        _sharedSkills = sharedSkills ?? [];
        LlmEnvironment? environment = options.Environment;
        if (environment == null)
        {
            try
            {
                environment = services.GetService<IOptionsMonitor<LlmEnvironment>>()?.CurrentValue
                    ?? services.GetService<IOptions<LlmEnvironment>>()?.Value;
            }
            catch (Exception ex) when (ex is InvalidOperationException or OptionsValidationException)
            {
                logger.LogWarning(ex, "Agent creation: the LLM environment could not be read; no model is available for new agents.");
            }
        }

        // The profiles a new agent may name (the default way): those of the options, else every profile of the environment.
        if (environment != null)
        {
            foreach (string name in options.Profiles ?? environment.Names)
            {
                if (environment.TryGetProfile(name, out LlmProfile? profile))
                {
                    _profiles.TryAdd(name, profile with { Name = profile.Name ?? name });
                }
            }
        }

        if (options.Models != null)
        {
            foreach (AgentModelChoice choice in options.Models)
            {
                _models.TryAdd(Key(choice.Provider, choice.Model), (choice, environment?.Providers.GetValueOrDefault(choice.Provider)));
            }
        }
        else if (environment != null)
        {
            // The models the host already configured, one per profile, named by the key of their provider.
            foreach (LlmProfile profile in _profiles.Values)
            {
                string? provider = environment.Providers.FirstOrDefault(p => ReferenceEquals(p.Value, profile.Provider)).Key ?? profile.Provider?.Name;
                if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(profile.Model))
                {
                    _models.TryAdd(Key(provider, profile.Model), (new AgentModelChoice(provider, profile.Model), profile.Provider));
                }
            }
        }

        foreach (ITool tool in options.Tools)
        {
            _tools.TryAdd(tool.Name, tool);
        }

        // A skill no model may load (disable-model-invocation: true) cannot be granted to an agent: it is not offered.
        foreach (SkillDefinition skill in options.Skills.Where(s => s.DisableModelInvocation != true))
        {
            _skills.TryAdd(skill.Name, skill);
        }
    }

    public int MaxConversationAgents(AgentCoordinatorOptions coordinator) => _options.MaxConversationAgents ?? coordinator.MaxTotalAgents;

    /// <summary>
    /// What a new agent may have, for the creator's <see cref="AgentToolNames.ListModels"/>: the profiles (the usual
    /// choice) and the models (provider and model, to fix one); with shared tools or skills
    /// (<see cref="AgentCoordinatorOptions.SharedTools"/>), also those, apart: every agent gets them, so they are not granted.
    /// </summary>
    public JObject Describe()
    {
        JObject allowed = new()
        {
            ["profiles"] = new JArray(_profiles.Values.Where(p => p.Provider?.Service != null).Select(p => new JObject
            {
                ["profile"] = p.Name,
                ["provider"] = p.Provider.Name,
                ["model"] = p.Model
            })),
            ["models"] = new JArray(_models.Values.Where(m => m.Provider?.Service != null).Select(m => new JObject { ["provider"] = m.Choice.Provider, ["model"] = m.Choice.Model })),
            ["tools"] = new JArray(_tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => new JObject { ["name"] = t.Name, ["description"] = t.Description })),
            ["skills"] = new JArray(_skills.Values.OrderBy(s => s.Name, StringComparer.Ordinal).Select(s => new JObject { ["name"] = s.Name, ["description"] = s.Description }))
        };
        if (_sharedTools.Count + _sharedSkills.Count > 0)
        {
            allowed["sharedTools"] = new JArray(_sharedTools.Select(t => new JObject { ["name"] = t.Name, ["description"] = t.Description }));
            allowed["sharedSkills"] = new JArray(_sharedSkills.Select(s => new JObject { ["name"] = s.Name, ["description"] = s.Description }));
            allowed["sharedNote"] = "Every agent already has sharedTools and sharedSkills: do not grant them. Grant only what is specific to the new agent.";
        }

        return allowed;
    }

    /// <summary>Null when <paramref name="spec"/> fits what the host allows now; otherwise why not, for the model or the user.</summary>
    public string? Validate(AgentSpecification spec)
    {
        if (!SlashInput.IsValidName(spec.Name))
        {
            return $"'{spec.Name}' is not a valid agent name: use lowercase letters, digits and single hyphens, at most {SlashInput.MaxNameLength} characters";
        }

        if (_reserved.Contains(spec.Name))
        {
            return $"'{spec.Name}' is the name of a step of this coordinator (the coordinator, its principal or an agent of its catalog); choose another name";
        }

        if (string.IsNullOrWhiteSpace(spec.Description) || spec.Description.Length > MaxDescriptionLength)
        {
            return $"the description is required and takes at most {MaxDescriptionLength} characters";
        }

        if (string.IsNullOrWhiteSpace(spec.SystemPrompt) || spec.SystemPrompt.Length > MaxSystemPromptLength)
        {
            return $"the system prompt is required and takes at most {MaxSystemPromptLength} characters";
        }

        if (spec.ModelProblem() is { } modelProblem)
        {
            return modelProblem;
        }

        if (!string.IsNullOrWhiteSpace(spec.Profile))
        {
            if (!_profiles.TryGetValue(spec.Profile, out LlmProfile? profile))
            {
                return $"the profile '{spec.Profile}' is not one of the profiles allowed for agents";
            }

            if (profile.Provider?.Service == null)
            {
                return $"the provider of profile '{spec.Profile}' is not configured";
            }
        }
        else if (!spec.HasExplicitModel)
        {
            return "it names no model: give a 'profile' of list_models, or a 'provider' and a 'model' of it";
        }
        else if (!_models.TryGetValue(Key(spec.Provider!, spec.Model!), out (AgentModelChoice Choice, LlmProvider? Provider) model))
        {
            return $"the model '{spec.Model}' of provider '{spec.Provider}' is not one of the models allowed for agents";
        }
        else if (model.Provider?.Service == null)
        {
            return $"the provider '{spec.Provider}' is not configured";
        }

        if (spec.Tools.FirstOrDefault(t => !_tools.ContainsKey(t)) is { } tool)
        {
            return $"the tool '{tool}' is not one of the tools allowed for agents";
        }

        if (spec.Tools.FirstOrDefault(AgentToolNames.IsReservedForAgents) is { } reserved)
        {
            return $"the tool '{reserved}' is added by the coordinator and cannot be granted";
        }

        return spec.Skills.FirstOrDefault(s => !_skills.ContainsKey(s)) is { } skill
            ? $"the skill '{skill}' is not one of the skills allowed for agents"
            : null;
    }

    /// <summary>
    /// The agent of a specification that passed <see cref="Validate"/>: a <see cref="VerbatimInputLlmStep"/> on an
    /// <see cref="LlmAgent"/> with its profile (or its provider and model), instructions, user prompt template, inference
    /// overrides, tools and skills, with the coordinator's tools for agents and the shared tools and skills.
    /// </summary>
    /// <remarks>
    /// Its skills are given to it as auto (<see cref="SkillDefinition.DisableModelInvocation"/> false): indexed in its
    /// system prompt and loaded with <c>load_skill</c>. A skill with the flag null (the first format's
    /// <c>invocation: explicit</c>) waits for someone to activate it, and nobody activates a skill for a created agent (the user's <c>/name</c> goes to the principal), so one granted as it
    /// is would never reach it. A skill no model may load is never among those it can be granted.
    /// </remarks>
    public AgentCatalogEntry Build(AgentSpecification spec)
    {
        LlmProfile profile = !string.IsNullOrWhiteSpace(spec.Profile)
            ? _profiles[spec.Profile]
            : new LlmProfile { Provider = _models[Key(spec.Provider!, spec.Model!)].Provider!, Model = spec.Model! };
        LlmAgent agent = new()
        {
            Name = spec.Name,
            Description = spec.Description,
            Profile = profile,
            SystemPrompt = spec.SystemPrompt,
            PromptTemplate = spec.PromptTemplate,
            InferenceOverrides = spec.Inference,
            Tools = [.. spec.Tools.Distinct(StringComparer.Ordinal).Select(t => _tools[t])],
            Skills = [.. spec.Skills.Distinct(StringComparer.Ordinal).Select(s => AsGranted(_skills[s]))]
        };
        VerbatimInputLlmStep step = new(spec.Name, agent)
        {
            MaxToolIterations = _options.AgentMaxToolIterations
        };
        if (_options.AgentTimeout is { } timeout)
        {
            step.Timeout = timeout;
        }

        AgentCoordinatorStep.InstallAgentTools(step, _sharedTools, _sharedSkills);
        return new AgentCatalogEntry(spec, step);
    }

    /// <summary>
    /// <paramref name="spec"/> with the tool names a provider qualified (<c>mcp__server__tool</c>, as Claude Code names
    /// the tools of an MCP server) written as the plain tool, in the system prompt and in the tool list, when that tool
    /// is one a new agent can know: a tool of <see cref="Describe"/>, the coordinator's ask tools or <c>load_skill</c>.
    /// The creator copies the names as its own session shows them, and a created agent may run on another provider,
    /// where the prefixed name does not exist.
    /// </summary>
    public AgentSpecification NormalizeToolNames(AgentSpecification spec)
    {
        string prompt = PlainToolNames(spec.SystemPrompt, IsKnownTool);
        List<string> tools = [.. spec.Tools.Select(t => QualifiedToolName().Match(t) is { Success: true } m && m.Length == t.Length ? PlainToolNames(t, IsKnownTool) : t)
            .Distinct(StringComparer.Ordinal)];
        return prompt == spec.SystemPrompt && tools.SequenceEqual(spec.Tools, StringComparer.Ordinal)
            ? spec
            : spec with { SystemPrompt = prompt, Tools = tools };
    }

    private bool IsKnownTool(string name) =>
        _tools.ContainsKey(name) || AgentToolNames.IsReservedForAgents(name) || name == LoadSkillTool.ToolName
        || _sharedTools.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// <paramref name="text"/> with each <c>mcp__server__tool</c> written as the plain <c>tool</c> when
    /// <paramref name="isKnown"/> says that tool exists; any other qualified name stays as it is.
    /// </summary>
    internal static string PlainToolNames(string text, Func<string, bool> isKnown) =>
        string.IsNullOrEmpty(text) || !text.Contains("mcp__", StringComparison.Ordinal)
            ? text
            : QualifiedToolName().Replace(text, m => isKnown(m.Groups["tool"].Value) ? m.Groups["tool"].Value : m.Value);

    /// <summary>
    /// <paramref name="text"/> (a task, a message or an answer the principal sends an agent) with the tool names a
    /// provider qualified written as the plain tools of <paramref name="agent"/>: its own tools, the coordinator's ask
    /// tools and <c>load_skill</c>. The principal copies the names as its own session shows them (Claude Code qualifies
    /// the tools of an MCP server), and the agent may run on another provider, where the prefixed name does not exist.
    /// </summary>
    internal static string PlainToolNames(string text, BaseLlmStep agent) =>
        PlainToolNames(text, name => AgentToolNames.IsReservedForAgents(name)
            || name == LoadSkillTool.ToolName
            || agent.EffectiveTools.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)));

    /// <summary><c>mcp__&lt;server&gt;__&lt;tool&gt;</c> as a whole identifier.</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9_\-])mcp__[A-Za-z0-9\-]+(?:_[A-Za-z0-9\-]+)*__(?<tool>[A-Za-z0-9_\-]+)", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedToolName();

    private static (string, string) Key(string provider, string model) => (provider.ToLowerInvariant(), model);

    /// <summary>A granted skill as the agent gets it: the same skill, offered as auto (see <see cref="Build"/>).</summary>
    private static SkillDefinition AsGranted(SkillDefinition skill) => skill.ListedToModel
        ? skill
        : skill with { DisableModelInvocation = false };
}

/// <summary>The built-in instructions of the agent creator (<see cref="AgentCreationOptions.CreatorInstructions"/>).</summary>
public static class AgentCreatorPrompt
{
    /// <summary>
    /// How the creator designs an agent: the built-in template <see cref="AgentPromptNames.Creator"/>
    /// (<c>Prompts/creator.md</c>). A coordinator with <see cref="AgentCoordinatorOptions.PromptsDirectory"/> takes
    /// the one of that directory instead.
    /// </summary>
    public static string Default => AgentPromptProvider.Embedded.Get(AgentPromptNames.Creator);
}
