using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Tools.Abstractions;

namespace AITaskAgent.Agents;

/// <summary>
/// What the host lets a conversation do with agents beyond the fixed catalog: create them (with the agent creator) and
/// launch them, keep them for the conversation or in a library. Off unless the host sets
/// <see cref="AgentCoordinatorOptions.Creation"/>; everything an agent may get is a list the host writes here.
/// </summary>
/// <remarks>
/// <para>
/// An agent built from a specification gets only what is listed here: one of <see cref="Profiles"/> (or of <see cref="Models"/>), tools of
/// <see cref="Tools"/> and skills of <see cref="Skills"/>, plus the two question tools every plain-text agent gets. It
/// never gets the agent creator, nor any tool of the principal: only the principal (through the creator in its
/// catalog) and the user (with <c>/create-agent</c>) create agents.
/// </para>
/// <para>
/// A specification is checked against these lists every time it is built, not only when it is created: an agent of the
/// library that no longer fits them (a model, a tool or a skill that the host withdrew) is listed as not available,
/// with the reason, and cannot be launched; nothing fails.
/// </para>
/// </remarks>
public sealed record AgentCreationOptions
{
    /// <summary>Default name of the creator agent in the catalog (its launch tool is <c>agent_creator</c>).</summary>
    public const string DefaultCreatorName = "creator";

    /// <summary>
    /// The agent creator: the agent it runs as (its profile, and its instructions when it has them; its tools are the
    /// coordinator's). Null: there is no creator, so neither the principal nor <c>/create-agent</c> can create agents,
    /// but the agents of the library and of the conversation can still be listed and launched.
    /// </summary>
    /// <remarks>
    /// Its system prompt is the agent's (<see cref="LlmAgent.SystemPrompt"/>: who it is, its language, its house rules)
    /// followed by <see cref="CreatorInstructions"/>, or by the built-in instructions (<see cref="AgentCreatorPrompt.Default"/>)
    /// when those are null.
    /// </remarks>
    public LlmAgent? CreatorAgent { get; init; }

    /// <summary>Name of the creator in the catalog; it must not clash with an agent of the host's catalog.</summary>
    public string CreatorName { get; init; } = DefaultCreatorName;

    /// <summary>
    /// The instructions of the creator: how to design an agent, after those of <see cref="CreatorAgent"/>. Null takes the
    /// built-in ones (<see cref="AgentCreatorPrompt.Default"/>).
    /// </summary>
    public string? CreatorInstructions { get; init; }

    /// <summary>
    /// The LLM environment whose providers the created agents use. Null takes the <c>LlmEnvironment</c> of the run's
    /// services (<c>IOptionsMonitor</c> or <c>IOptions</c>).
    /// </summary>
    public LlmEnvironment? Environment { get; init; }

    /// <summary>
    /// The profiles of the environment a new agent may name, the usual way to give it a model (<c>profile</c>). Null:
    /// every profile of the environment.
    /// </summary>
    public IReadOnlyList<string>? Profiles { get; init; }

    /// <summary>
    /// The models an agent may be created with when it fixes a provider and a model instead of naming a profile. Null:
    /// the provider and model of every allowed profile.
    /// </summary>
    public IReadOnlyList<AgentModelChoice>? Models { get; init; }

    /// <summary>The tools an agent may get, by their <see cref="ITool.Name"/>. Empty (the default): none.</summary>
    public IReadOnlyList<ITool> Tools { get; init; } = [];

    /// <summary>The skills an agent may get, by name. Empty (the default): none. The model never writes a skill.</summary>
    public IReadOnlyList<SkillDefinition> Skills { get; init; } = [];

    /// <summary>
    /// Most agents a conversation may create (its own ones, not those of the library). Null: the coordinator's
    /// <see cref="AgentCoordinatorOptions.MaxTotalAgents"/>.
    /// </summary>
    public int? MaxConversationAgents { get; init; }

    /// <summary>The <c>Timeout</c> of each activation of a created agent; null leaves the step's default (the run's step timeout).</summary>
    public TimeSpan? AgentTimeout { get; init; }

    /// <summary>The <c>MaxToolIterations</c> of a created agent and of the creator.</summary>
    public int AgentMaxToolIterations { get; init; } = 8;

    /// <summary>
    /// Where the conversation keeps its agents. Null: the <see cref="IConversationAgentRegistry"/> of the run's services,
    /// else one in memory of this coordinator step.
    /// </summary>
    public IConversationAgentRegistry? ConversationAgents { get; init; }

    /// <summary>The persistent library. Null: <see cref="LibraryDirectory"/>, else the <see cref="IAgentLibrary"/> of the run's services, else none.</summary>
    public IAgentLibrary? Library { get; init; }

    /// <summary>A folder for a <see cref="FileAgentLibrary"/> (one <c>.md</c> agent file per agent), when <see cref="Library"/> is null.</summary>
    public string? LibraryDirectory { get; init; }
}
