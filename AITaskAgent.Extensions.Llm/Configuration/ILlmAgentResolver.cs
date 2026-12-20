namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// Looks up the model profiles and the agents of the LLM configuration by name: the one place where a host, a step or a
/// sample turns a configured name into what a step runs on. <see cref="LlmEnvironment"/> implements it, and
/// <c>AddAITaskAgent</c> registers it (always the current configuration, <c>IOptionsMonitor</c>).
/// </summary>
/// <remarks>
/// A null or blank name is the environment's default (<see cref="LlmEnvironment.DefaultProfile"/>). The names of the
/// environment are those of <c>AITaskAgent:LlmProviders:Profiles</c> (each a profile, and, asked for an agent, an agent on
/// it without instructions) and, while the legacy <c>Roles</c> key is read, those of <c>Roles</c> (each a profile and an
/// agent without a name with the entry's system prompt and skills). A host that registers an agent catalog
/// (<c>AddAgentsFromDirectory</c>) gets a resolver that also answers the catalog's agents.
/// </remarks>
public interface ILlmAgentResolver
{
    /// <summary>The names that resolve, in the configuration's order.</summary>
    IReadOnlyList<string> Names { get; }

    /// <summary>The name a null or blank name stands for.</summary>
    string DefaultName { get; }

    /// <summary>The profile <paramref name="name"/> (the default one when null or blank); false when there is none.</summary>
    /// <param name="name">Name of the profile, or null for the default.</param>
    /// <param name="profile">The profile, when found.</param>
    bool TryGetProfile(string? name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out LlmProfile? profile);

    /// <summary>The agent <paramref name="name"/> (the default one when null or blank); false when there is none.</summary>
    /// <param name="name">Name of the agent, or null for the default.</param>
    /// <param name="agent">The agent, when found.</param>
    bool TryGetAgent(string? name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out LlmAgent? agent);

    /// <summary>The profile <paramref name="name"/> (the default one when null or blank).</summary>
    /// <param name="name">Name of the profile, or null for the default.</param>
    /// <exception cref="InvalidOperationException">There is none; the message lists the names there are.</exception>
    LlmProfile GetProfile(string? name = null);

    /// <summary>The agent <paramref name="name"/> (the default one when null or blank).</summary>
    /// <param name="name">Name of the agent, or null for the default.</param>
    /// <exception cref="InvalidOperationException">There is none; the message lists the names there are.</exception>
    LlmAgent GetAgent(string? name = null);
}
