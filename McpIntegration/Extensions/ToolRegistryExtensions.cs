using AITaskAgent.LLM.Tools.Abstractions;
using McpIntegration.Abstractions;

namespace McpIntegration.Extensions;

/// <summary>
/// Extension methods for registering MCP tools in an <see cref="ITools"/> registry.
/// </summary>
public static class ToolRegistryExtensions
{
    /// <summary>
    /// Registers all tools from an MCP provider into the tool registry.
    /// </summary>
    /// <param name="registry">The tool registry.</param>
    /// <param name="provider">The MCP tool provider (must be connected).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Number of tools registered.</returns>
    /// <exception cref="InvalidOperationException">The provider is not connected.</exception>
    public static async Task<int> RegisterMcpToolsAsync(
        this ITools registry,
        IMcpToolProvider provider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(provider);

        if (!provider.IsConnected)
        {
            throw new InvalidOperationException(
                $"MCP provider '{provider.ServerName}' is not connected. Call ConnectAsync first.");
        }

        var tools = await provider.GetToolsAsync(cancellationToken);
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }

        return tools.Count;
    }

    /// <summary>
    /// Registers all tools from multiple MCP providers into the tool registry.
    /// </summary>
    /// <param name="registry">The tool registry.</param>
    /// <param name="providers">The MCP tool providers (must be connected).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Total number of tools registered.</returns>
    /// <exception cref="InvalidOperationException">A provider is not connected; the tools of the providers before it stay registered.</exception>
    public static async Task<int> RegisterMcpToolsAsync(
        this ITools registry,
        IEnumerable<IMcpToolProvider> providers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(providers);

        var totalRegistered = 0;
        foreach (var provider in providers)
        {
            totalRegistered += await registry.RegisterMcpToolsAsync(provider, cancellationToken);
        }

        return totalRegistered;
    }
}
