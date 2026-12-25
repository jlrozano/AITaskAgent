namespace McpIntegration.Configuration;

/// <summary>
/// Defines the transport type for MCP server connections.
/// </summary>
public enum McpTransportType
{
    /// <summary>
    /// Standard input/output transport. Most common for local MCP servers.
    /// Requires Command; Arguments are optional.
    /// </summary>
    Stdio,

    /// <summary>
    /// HTTP-based Streamable transport (recommended for remote servers).
    /// Uses the server URL; falls back to SSE when the server does not speak Streamable HTTP (the SDK's auto-detection).
    /// </summary>
    StreamableHttp,

    /// <summary>
    /// Server-Sent Events transport (legacy, deprecated in MCP standard).
    /// Uses the server URL with SSE endpoint.
    /// </summary>
    Sse
}
