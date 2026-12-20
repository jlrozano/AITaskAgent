using AITaskAgent.LLM.Steps;

namespace AITaskAgent.Agents;

/// <summary>
/// One entry of an <see cref="AgentCoordinatorStep"/> catalog: an LLM step the principal can launch as a background
/// worker, offered to the principal as its own tool (<see cref="ToolName"/>, argument: the task text).
/// </summary>
/// <remarks>
/// The step receives the task, and later every answer or pending message, as a <c>StepResult&lt;string&gt;</c> input:
/// its prompt must render the input (for a <c>TemplateLlmStep</c>, a prompt such as <c>{{ input }}</c>). It must use
/// the context's conversation (the default of <see cref="BaseLlmStep"/>; not <c>StatelessTemplateLlmStep</c>): each
/// process gets a conversation of its own, kept by the coordinator across the process's activations, and that is
/// what lets an answer to a question continue the turn that asked it.
/// </remarks>
public sealed class AgentCatalogEntry
{
    /// <summary>Creates a catalog entry.</summary>
    /// <param name="name">Agent name, unique in the catalog; also the base of its tool name.</param>
    /// <param name="description">What the agent does, for the principal model (the description of its tool).</param>
    /// <param name="step">The LLM step the worker runs.</param>
    public AgentCatalogEntry(string name, string description, BaseLlmStep step)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(step);
        Name = name;
        Description = description;
        Step = step;
        ToolName = AgentToolNames.ForAgent(name);
    }

    /// <summary>An agent built by the coordinator from a specification (created, or of the library).</summary>
    internal AgentCatalogEntry(AgentSpecification specification, BaseLlmStep step)
        : this(specification.Name, specification.Description, step)
    {
        Specification = specification;
        Origin = specification.Origin;
        UserInvocable = specification.UserInvocable;
        DisableModelInvocation = specification.DisableModelInvocation;
    }

    /// <summary>
    /// Whether the user can launch it with <c>/name task</c> and it appears in the <c>/</c> menu
    /// (<see cref="AgentSpecification.UserInvocable"/>). True by default.
    /// </summary>
    public bool UserInvocable { get; init; } = true;

    /// <summary>
    /// Whether the principal is kept from launching it (<see cref="AgentSpecification.DisableModelInvocation"/>): the
    /// coordinator gives the principal no tool for it, leaves it out of <c>list_agents</c> and refuses it in
    /// <c>run_plan</c>. False by default.
    /// </summary>
    public bool DisableModelInvocation { get; init; }

    /// <summary>Where the agent comes from: <see cref="AgentOrigin.Catalog"/> for an entry the host built.</summary>
    public AgentOrigin Origin { get; } = AgentOrigin.Catalog;

    /// <summary>The specification the coordinator built it from; null for an entry of the host's catalog.</summary>
    public AgentSpecification? Specification { get; }

    /// <summary>Agent name, unique in the catalog.</summary>
    public string Name { get; }

    /// <summary>What the agent does, as the principal model reads it.</summary>
    public string Description { get; }

    /// <summary>The LLM step each worker of this agent runs.</summary>
    public BaseLlmStep Step { get; }

    /// <summary>Name of the principal's tool that launches this agent (<see cref="AgentToolNames.ForAgent"/>).</summary>
    public string ToolName { get; }
}
