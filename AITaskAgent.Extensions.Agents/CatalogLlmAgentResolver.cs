using System.Diagnostics.CodeAnalysis;
using AITaskAgent.LLM.Configuration;

namespace AITaskAgent.Agents;

/// <summary>
/// An <see cref="ILlmAgentResolver"/> that also answers the agents of an <see cref="AgentCatalog"/>: the resolver
/// <c>AddAgentsFromDirectory</c> registers, so that a name given to a step (a YAML step's <c>profileName</c>, a host's
/// lookup) may be a catalog agent as well as a profile of the LLM environment.
/// </summary>
/// <remarks>
/// An agent is looked up in the catalog first (an agent's name means the agent) and then in the inner resolver; a profile
/// in the inner resolver first and then as the profile of the catalog agent of that name. A catalog agent is built with
/// the catalog's common tools and skills (<see cref="AgentCatalog.ToAgent"/> with <c>withCommon</c>), every time it is
/// asked for, with the resolution of that moment.
/// </remarks>
/// <param name="inner">The resolver of the LLM environment.</param>
/// <param name="catalog">The catalog.</param>
/// <param name="resolution">How the catalog's names resolve (profiles, tools, skills); called on each lookup.</param>
public sealed class CatalogLlmAgentResolver(ILlmAgentResolver inner, AgentCatalog catalog, Func<AgentResolution> resolution) : ILlmAgentResolver
{
    private readonly ILlmAgentResolver _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly AgentCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly Func<AgentResolution> _resolution = resolution ?? throw new ArgumentNullException(nameof(resolution));

    /// <inheritdoc/>
    public IReadOnlyList<string> Names =>
        [.. _catalog.Agents.Select(a => a.Name).Concat(_inner.Names).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <inheritdoc/>
    public string DefaultName => _inner.DefaultName;

    /// <inheritdoc/>
    public bool TryGetAgent(string? name, [NotNullWhen(true)] out LlmAgent? agent)
    {
        if (!string.IsNullOrWhiteSpace(name) && _catalog.Find(name.Trim()) != null)
        {
            try
            {
                agent = _catalog.ToAgent(name.Trim(), _resolution(), withCommon: true);
                return true;
            }
            catch (InvalidOperationException)
            {
                agent = null;
                return false;
            }
        }

        return _inner.TryGetAgent(name, out agent);
    }

    /// <inheritdoc/>
    public bool TryGetProfile(string? name, [NotNullWhen(true)] out LlmProfile? profile)
    {
        if (_inner.TryGetProfile(name, out profile))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(name) && _catalog.Find(name.Trim()) != null && TryGetAgent(name, out LlmAgent? agent))
        {
            profile = agent.Profile;
            return true;
        }

        profile = null;
        return false;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">There is none, or the catalog agent cannot be built (the message says why).</exception>
    public LlmAgent GetAgent(string? name = null) =>
        !string.IsNullOrWhiteSpace(name) && _catalog.Find(name.Trim()) != null
            ? _catalog.ToAgent(name.Trim(), _resolution(), withCommon: true)
            : _inner.GetAgent(name);

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">There is none, or the catalog agent cannot be built (the message says why).</exception>
    public LlmProfile GetProfile(string? name = null) =>
        _inner.TryGetProfile(name, out LlmProfile? profile) ? profile
        : !string.IsNullOrWhiteSpace(name) && _catalog.Find(name.Trim()) != null ? GetAgent(name).Profile
        : _inner.GetProfile(name);
}
