using AITaskAgent.Core.Models;

namespace AITaskAgent.Agents;

/// <summary>What <see cref="IConversationAgentRegistry.TryAdd"/> did.</summary>
public enum AgentRegistrationResult
{
    /// <summary>The agent was added.</summary>
    Added,

    /// <summary>The conversation already has an agent with that name; nothing changed.</summary>
    NameTaken,

    /// <summary>The conversation already has the most agents it may have; nothing changed.</summary>
    LimitReached
}

/// <summary>
/// The agents created during each conversation, by conversation key (<see cref="AgentConversation.GetKey"/>): they last
/// the whole conversation, across its flows, rests and resumes, and no other conversation sees them. The saved state
/// of a flow carries them too, so a flow resumed in another process gets them back.
/// </summary>
public interface IConversationAgentRegistry
{
    /// <summary>The agents of the conversation, in creation order.</summary>
    IReadOnlyList<AgentSpecification> GetAgents(string conversationKey);

    /// <summary>The agent called <paramref name="name"/> in the conversation, or null.</summary>
    AgentSpecification? Find(string conversationKey, string name);

    /// <summary>Adds <paramref name="agent"/> unless the name is taken or the conversation already has <paramref name="maxAgents"/>; decided atomically.</summary>
    AgentRegistrationResult TryAdd(string conversationKey, AgentSpecification agent, int maxAgents);

    /// <summary>Removes the agent called <paramref name="name"/>; false when the conversation had none.</summary>
    bool Remove(string conversationKey, string name);

    /// <summary>
    /// Forgets every agent of the conversation; returns how many it had. The host calls it when the conversation is over
    /// for good (deleted, expired), not between its flows: the agents are meant to last the whole conversation, and a
    /// saved flow of the conversation that is resumed later puts its own back.
    /// </summary>
    int RemoveConversation(string conversationKey);
}

/// <summary>
/// <see cref="IConversationAgentRegistry"/> in memory. Registered as a singleton by <c>AddAgentCoordination()</c>; it lives as
/// long as the process (the saved state of a flow brings its agents back after a restart). The conversations it keeps
/// are only forgotten with <see cref="RemoveConversation"/>: a host with many conversations calls it when one is over.
/// </summary>
public sealed class InMemoryConversationAgentRegistry : IConversationAgentRegistry
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, List<AgentSpecification>> _byConversation = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public IReadOnlyList<AgentSpecification> GetAgents(string conversationKey)
    {
        ArgumentNullException.ThrowIfNull(conversationKey);
        lock (_lock)
        {
            return _byConversation.TryGetValue(conversationKey, out List<AgentSpecification>? agents) ? [.. agents] : [];
        }
    }

    /// <inheritdoc/>
    public AgentSpecification? Find(string conversationKey, string name)
    {
        ArgumentNullException.ThrowIfNull(conversationKey);
        lock (_lock)
        {
            return _byConversation.TryGetValue(conversationKey, out List<AgentSpecification>? agents)
                ? agents.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.Ordinal))
                : null;
        }
    }

    /// <inheritdoc/>
    public AgentRegistrationResult TryAdd(string conversationKey, AgentSpecification agent, int maxAgents)
    {
        ArgumentNullException.ThrowIfNull(conversationKey);
        ArgumentNullException.ThrowIfNull(agent);
        lock (_lock)
        {
            if (!_byConversation.TryGetValue(conversationKey, out List<AgentSpecification>? agents))
            {
                agents = [];
                _byConversation[conversationKey] = agents;
            }

            if (agents.Any(a => string.Equals(a.Name, agent.Name, StringComparison.Ordinal)))
            {
                return AgentRegistrationResult.NameTaken;
            }

            if (agents.Count >= maxAgents)
            {
                return AgentRegistrationResult.LimitReached;
            }

            agents.Add(agent);
            return AgentRegistrationResult.Added;
        }
    }

    /// <inheritdoc/>
    public bool Remove(string conversationKey, string name)
    {
        ArgumentNullException.ThrowIfNull(conversationKey);
        lock (_lock)
        {
            return _byConversation.TryGetValue(conversationKey, out List<AgentSpecification>? agents)
                && agents.RemoveAll(a => string.Equals(a.Name, name, StringComparison.Ordinal)) > 0;
        }
    }

    /// <inheritdoc/>
    public int RemoveConversation(string conversationKey)
    {
        ArgumentNullException.ThrowIfNull(conversationKey);
        lock (_lock)
        {
            return _byConversation.Remove(conversationKey, out List<AgentSpecification>? agents) ? agents.Count : 0;
        }
    }
}

/// <summary>
/// The key of the conversation a run belongs to, which the host chooses: the agents created in a conversation are
/// kept under it (<see cref="IConversationAgentRegistry"/>). It travels in the context's metadata, so a stored context
/// keeps it. Without one, the conversation is the flow (the run's <see cref="PipelineContext.CorrelationId"/>).
/// </summary>
public static class AgentConversation
{
    /// <summary>Key of the conversation key in <see cref="PipelineContext.Metadata"/>.</summary>
    public const string MetadataKey = "__agent_conversation_key__";

    /// <summary>Says which conversation the runs on <paramref name="context"/> belong to; set it before the coordinator runs.</summary>
    public static void SetKey(PipelineContext context, string conversationKey)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);
        context.Metadata[MetadataKey] = conversationKey;
    }

    /// <summary>
    /// The conversation key set on <paramref name="context"/> with <see cref="SetKey"/>; false when none was set (the
    /// conversation is then the flow). The coordinator keeps the processes beyond the flow
    /// (<see cref="IAgentResultStore"/>) only for a key that was set.
    /// </summary>
    public static bool TryGetKey(PipelineContext context, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? conversationKey)
    {
        ArgumentNullException.ThrowIfNull(context);
        conversationKey = context.Metadata.TryGetValue(MetadataKey, out object? value) && value?.ToString() is { Length: > 0 } key ? key : null;
        return conversationKey != null;
    }

    /// <summary>The conversation key of <paramref name="context"/>: the one set, else its correlation id.</summary>
    public static string GetKey(PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Metadata.TryGetValue(MetadataKey, out object? value) && value?.ToString() is { Length: > 0 } key
            ? key
            : context.CorrelationId;
    }
}
