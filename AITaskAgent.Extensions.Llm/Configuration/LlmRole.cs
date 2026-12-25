using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Tools.Abstractions;

namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// A role: the provider and model a step calls, with its inference settings, fallbacks, system prompt, tools and skills.
/// Replaced by <see cref="LlmProfile"/> (provider, model, inference, fallbacks) and <see cref="LlmAgent"/> (a profile
/// with instructions, tools and skills); kept as a facade that converts to them (<see cref="ToAgent"/>, and implicitly
/// wherever an <see cref="LlmAgent"/> is expected).
/// </summary>
[Obsolete("LlmRole is split into LlmProfile (provider, model, inference, fallbacks) and LlmAgent (a profile with instructions, tools and skills). " +
          "Build an LlmAgent, or resolve one with ILlmAgentResolver / LlmEnvironment.GetAgent. It is removed in 1.0.", DiagnosticId = "AITASK001")]
public class LlmRole
{
    /// <summary>
    /// Provider the role calls.
    /// </summary>
    public required LlmProvider Provider { get; init; }
    /// <summary>
    /// Model the role calls on its provider.
    /// </summary>
    public required string Model { get; init; } = string.Empty;
    /// <summary>
    /// System prompt of the role. Null when it has none.
    /// </summary>
    public string? SystemPrompt { get; init; }
    /// <summary>
    /// Inference settings of the role. They override the provider's.
    /// </summary>
    public LlmInferenceSettings? Inference { get; init; } = null;
    /// <summary>
    /// Fallbacks tried in order when a call fails with a provider error.
    /// </summary>
    public IList<LlmFallback>? Fallbacks { get; init; } = null;
    /// <summary>
    /// Tools offered to the model by the steps of this role (they are the agent's tools of <see cref="ToAgent"/>).
    /// </summary>
    public IList<ITool>? Tools { get; init; } = null;

    /// <summary>
    /// Skills of the role (they are the agent's skills of <see cref="ToAgent"/>). The configuration no longer builds
    /// roles: the names of a legacy <c>Roles:&lt;name&gt;:Skills</c> are looked up in the <see cref="ISkillRegistry"/>
    /// and become the skills of the <see cref="LlmAgent"/> of that name.
    /// </summary>
    public IList<SkillDefinition>? Skills { get; init; } = null;

    /// <summary>The profile of the role: its provider, model, inference settings and fallbacks.</summary>
    /// <param name="name">Name of the profile (the role's name in the configuration), or null.</param>
    public LlmProfile ToProfile(string? name = null) => new()
    {
        Name = name,
        Provider = Provider,
        Model = Model,
        Inference = Inference,
        Fallbacks = [.. Fallbacks ?? []]
    };

    /// <summary>
    /// The role as an agent without a name: its profile (<see cref="ToProfile"/>), its system prompt, its tools and its skills.
    /// </summary>
    /// <param name="profileName">Name of its profile (the role's name in the configuration), or null.</param>
    public LlmAgent ToAgent(string? profileName = null) => new()
    {
        Profile = ToProfile(profileName),
        SystemPrompt = SystemPrompt,
        Tools = [.. Tools ?? []],
        Skills = [.. Skills ?? []]
    };

    /// <summary>The role as an agent (<see cref="ToAgent"/>), so that code that passes a role to a step keeps compiling.</summary>
    /// <param name="role">The role; null gives null.</param>
    public static implicit operator LlmAgent(LlmRole role) => role?.ToAgent()!;
}
