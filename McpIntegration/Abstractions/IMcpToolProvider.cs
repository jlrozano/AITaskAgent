using AITaskAgent.LLM.Tools.Abstractions;

namespace McpIntegration.Abstractions;

/// <summary>
/// Provider that connects to MCP servers and exposes tools as ITool.
/// Supports multiple transport types (stdio, HTTP, SSE).
/// </summary>
public interface IMcpToolProvider : IAsyncDisposable
{
    /// <summary>
    /// The name of the server (<c>McpServerConfig.Name</c>).
    /// </summary>
    string ServerName { get; }

    /// <summary>
    /// True from a successful <c>ConnectAsync</c> until <c>DisconnectAsync</c>. It does not notice a server that ends on its own
    /// afterwards (ModelContextProtocol 0.5 exposes no signal for the end of a session): the next request fails instead.
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Connects to the MCP server using the configured transport.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">Thrown when already connected or still connecting.</exception>
    Task ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Disconnects from the MCP server.
    /// </summary>
    Task DisconnectAsync();

    /// <summary>
    /// Gets all tools available from the connected MCP server as ITool implementations.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of tools wrapped as ITool.</returns>
    /// <exception cref="InvalidOperationException">Thrown when not connected.</exception>
    Task<IReadOnlyList<ITool>> GetToolsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Refreshes the tool list from the MCP server.
    /// Useful when the server's tools may have changed.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">Thrown when not connected.</exception>
    Task RefreshToolsAsync(CancellationToken cancellationToken = default);
}
