using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Tools.Abstractions;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// What an LLM step is: a model profile (<see cref="Profile"/>) and what the model is told and given — instructions,
/// user prompt template, tools, skills and inference settings of its own. Every LLM step receives one; a step that is
/// only "call this model" takes <see cref="FromProfile"/>.
/// </summary>
/// <remarks>
/// <para>How a step combines its agent with what it brings itself (one rule for every LLM step of the framework):</para>
/// <list type="bullet">
/// <item><b>System prompt</b>: the agent's <see cref="SystemPrompt"/>, a blank line and the step's own one, agent first;
/// when only one of them has text, that one. Steps that render templates render each part as a template, as they did with
/// the system prompt of a role.</item>
/// <item><b>Tools and skills</b>: the common ones (<see cref="CommonTools"/>, <see cref="CommonSkills"/>), the agent's and
/// the step's, added together; when two have the same name (ignoring case) the more specific one wins: the step's over the
/// agent's, the agent's over a common one.</item>
/// <item><b>Inference</b>: the profile defaults of the configuration, under the profile's settings (or those of the fallback in
/// use), under <see cref="InferenceOverrides"/>. The agent's overrides apply on a fallback too, except the keys the
/// fallback's provider does not declare in its schema (<see cref="LlmProvider.InferenceKeys"/>).</item>
/// <item><b>User prompt</b>: the step's; <see cref="PromptTemplate"/> when the step brings none.</item>
/// </list>
/// </remarks>
public sealed record LlmAgent
{
    /// <summary>Name of the agent; null for an agent that is only a profile, or one built from a configured role.</summary>
    public string? Name { get; init; }

    /// <summary>What the agent does, for whoever chooses among agents (a coordinator, a menu). Null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>The model profile the agent runs on.</summary>
    public required LlmProfile Profile { get; init; }

    /// <summary>The agent's instructions: the first part of the system prompt of the steps that use it. Null: none.</summary>
    public string? SystemPrompt { get; init; }

    /// <summary>Template of the user message, used by a step that brings none of its own. Null: none.</summary>
    public string? PromptTemplate { get; init; }

    /// <summary>The agent's own tools.</summary>
    public IReadOnlyList<ITool> Tools { get; init; } = [];

    /// <summary>The agent's own skills.</summary>
    public IReadOnlyList<SkillDefinition> Skills { get; init; } = [];

    /// <summary>
    /// Tools the agent gets because every agent of its catalog or coordinator gets them (see <see cref="WithCommon"/>);
    /// listed apart from <see cref="Tools"/> so that what is its own can still be told.
    /// </summary>
    public IReadOnlyList<ITool> CommonTools { get; init; } = [];

    /// <summary>Skills every agent of its catalog or coordinator gets, apart from <see cref="Skills"/> (see <see cref="WithCommon"/>).</summary>
    public IReadOnlyList<SkillDefinition> CommonSkills { get; init; } = [];

    /// <summary>
    /// Inference settings of the agent, over those of the profile and of the fallback in use (keys the fallback's
    /// provider does not declare are left out there). Null: none.
    /// </summary>
    public LlmInferenceSettings? InferenceOverrides { get; init; }

    /// <summary>An agent that is only <paramref name="profile"/>: no name, instructions, tools or skills of its own.</summary>
    /// <param name="profile">The profile.</param>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public static LlmAgent FromProfile(LlmProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new LlmAgent { Profile = profile };
    }

    /// <summary>
    /// This agent with <paramref name="tools"/> and <paramref name="skills"/> added to its common ones: those every agent
    /// of a catalog or a coordinator gets. A name it already has as common is not added again; its own tools and skills
    /// win over a common one of the same name when a step composes them.
    /// </summary>
    /// <param name="tools">Tools to add, or null.</param>
    /// <param name="skills">Skills to add, or null.</param>
    public LlmAgent WithCommon(IEnumerable<ITool>? tools, IEnumerable<SkillDefinition>? skills) => this with
    {
        CommonTools = AddAbsent(t => t.Name, CommonTools, tools),
        CommonSkills = AddAbsent(s => s.Name, CommonSkills, skills)
    };

    private static IReadOnlyList<T> AddAbsent<T>(Func<T, string> nameOf, IReadOnlyList<T> current, IEnumerable<T>? added)
    {
        List<T> result = [.. current];
        HashSet<string> names = new(current.Select(nameOf), StringComparer.OrdinalIgnoreCase);
        result.AddRange((added ?? []).Where(item => item is not null && names.Add(nameOf(item))));
        return result;
    }

    /// <summary>The tools a step of this agent offers with <paramref name="stepTools"/> of its own (see the rules of <see cref="LlmAgent"/>).</summary>
    /// <param name="stepTools">The step's own tools, or null.</param>
    public IReadOnlyList<ITool> ComposeTools(IEnumerable<ITool>? stepTools) =>
        Compose(t => t.Name, CommonTools, Tools, [.. stepTools ?? []]);

    /// <summary>The skills a step of this agent has with <paramref name="stepSkills"/> of its own (see the rules of <see cref="LlmAgent"/>).</summary>
    /// <param name="stepSkills">The step's own skills, or null.</param>
    public IReadOnlyList<SkillDefinition> ComposeSkills(IEnumerable<SkillDefinition>? stepSkills) =>
        Compose(s => s.Name, CommonSkills, Skills, [.. stepSkills ?? []]);

    /// <summary>
    /// The system prompt of a step of this agent with <paramref name="stepPrompt"/> of its own: the agent's, a blank line
    /// and the step's; when only one has text, that one; null when neither has. Both are taken as they are (a step that
    /// renders templates renders each part before calling this).
    /// </summary>
    /// <param name="agentPrompt">The agent's part (usually <see cref="SystemPrompt"/>, rendered or not).</param>
    /// <param name="stepPrompt">The step's part.</param>
    public static string? ComposeSystemPrompt(string? agentPrompt, string? stepPrompt) =>
        (string.IsNullOrWhiteSpace(agentPrompt), string.IsNullOrWhiteSpace(stepPrompt)) switch
        {
            (true, true) => null,
            (false, true) => agentPrompt,
            (true, false) => stepPrompt,
            _ => agentPrompt!.TrimEnd() + "\n\n" + stepPrompt!.TrimStart()
        };

    /// <summary>
    /// The inference settings a call to <paramref name="provider"/> takes: <paramref name="configured"/> (the profile's,
    /// or the fallback's in use) with <see cref="InferenceOverrides"/> over it, key by key (arrays united). On a provider
    /// that declares its keys (<see cref="LlmProvider.InferenceKeys"/>), an override it does not declare is left out.
    /// Returns <paramref name="configured"/> itself when no override applies.
    /// </summary>
    /// <param name="provider">The provider of the call.</param>
    /// <param name="configured">The settings of the profile or of the fallback in use.</param>
    public LlmInferenceSettings? InferenceFor(LlmProvider provider, LlmInferenceSettings? configured)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (InferenceOverrides is not { } overrides || !overrides.Options.HasValues)
        {
            return configured;
        }

        IReadOnlySet<string>? honoured = provider.InferenceKeys;
        JObject applied = [];
        foreach (JProperty property in overrides.Options.Properties())
        {
            if (honoured == null || honoured.Contains(property.Name))
            {
                applied[property.Name] = property.Value.DeepClone();
            }
        }

        if (!applied.HasValues)
        {
            return configured;
        }

        JObject merged = configured?.Options.DeepClone() as JObject ?? [];

        // Every reader of the options ignores case: an override replaces the key of the same name whatever its spelling.
        foreach (JProperty property in applied.Properties())
        {
            if (merged.Property(property.Name, StringComparison.OrdinalIgnoreCase) is { } same && same.Name != property.Name)
            {
                same.Replace(new JProperty(property.Name, same.Value));
            }
        }

        merged.Merge(applied, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Union });
        return new LlmInferenceSettings { Options = merged };
    }

    /// <summary>
    /// The items of every list, lowest precedence first: one per name (ignoring case), the last list's winning, in the
    /// order each name first appears.
    /// </summary>
    private static IReadOnlyList<T> Compose<T>(Func<T, string> nameOf, params IReadOnlyList<T>[] lists)
    {
        List<T> result = [];
        Dictionary<string, int> index = new(StringComparer.OrdinalIgnoreCase);
        foreach (IReadOnlyList<T> list in lists)
        {
            foreach (T item in list)
            {
                if (item is null)
                {
                    continue;
                }

                string name = nameOf(item);
                if (index.TryGetValue(name, out int at))
                {
                    result[at] = item;
                }
                else
                {
                    index[name] = result.Count;
                    result.Add(item);
                }
            }
        }

        return result;
    }
}
