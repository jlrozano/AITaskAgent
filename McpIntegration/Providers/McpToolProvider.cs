using AITaskAgent.LLM.Tools.Abstractions;
using McpIntegration.Abstractions;
using McpIntegration.Configuration;
using McpIntegration.Tools;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace McpIntegration.Providers;

/// <summary>
/// Provides ITool implementations from an MCP server.
/// Supports stdio, HTTP, and SSE transport modes.
/// </summary>
public sealed class McpToolProvider : IMcpToolProvider
{
    private readonly McpServerConfig _config;
    private readonly ILogger<McpToolProvider> _logger;
    private readonly Lock _lock = new();

    private readonly Func<IClientTransport> _transportFactory;

    private McpClient? _client;
    private IClientTransport? _transport;
    private bool _connecting;
    private IReadOnlyList<ITool>? _cachedTools;

    /// <summary>
    /// Creates a new MCP tool provider with the specified configuration.
    /// </summary>
    /// <param name="config">Server configuration.</param>
    /// <param name="logger">Logger instance.</param>
    /// <exception cref="InvalidOperationException">The configuration is not valid (<see cref="McpServerConfig.Validate"/>).</exception>
    public McpToolProvider(McpServerConfig config, ILogger<McpToolProvider> logger)
        : this(config, logger, null)
    {
    }

    /// <summary>Tests pass the transport (a fake server); otherwise it is built from the configuration.</summary>
    internal McpToolProvider(McpServerConfig config, ILogger<McpToolProvider> logger, Func<IClientTransport>? transportFactory)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(logger);

        config.Validate();
        _config = config;
        _logger = logger;
        _transportFactory = transportFactory ?? CreateTransport;
    }

    /// <inheritdoc/>
    public string ServerName => _config.Name;

    /// <inheritdoc/>
    public bool IsConnected => _client is not null;

    /// <inheritdoc/>
    /// <remarks>
    /// One connection at a time: a second call while the first is still connecting, or once connected, throws (it would otherwise open a
    /// second session and leak one of them). A transport whose connection fails is released.
    /// </remarks>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_client is not null || _connecting)
            {
                throw new InvalidOperationException(
                    _connecting ? $"Already connecting to MCP server: {_config.Name}" : $"Already connected to MCP server: {_config.Name}");
            }

            _connecting = true;
        }

        _logger.LogInformation(
            "Connecting to MCP server {ServerName} using {TransportType} transport",
            _config.Name, _config.TransportType);

        IClientTransport? transport = null;
        try
        {
            transport = _transportFactory();
            var client = await McpClient.CreateAsync(
                transport,
                cancellationToken: cancellationToken);

            lock (_lock)
            {
                _client = client;
                _transport = transport;
                _connecting = false;
            }

            _logger.LogInformation(
                "Successfully connected to MCP server: {ServerName}",
                _config.Name);

            // Register for process exit to ensure cleanup
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _connecting = false;
            }

            await DisposeTransportAsync(transport);
            _logger.LogError(ex,
                "Failed to connect to MCP server {ServerName}: {Error}",
                _config.Name, ex.Message);
            throw;
        }
    }

    /// <summary>Releases what the transport owns (the HTTP transports own their HttpClient); the session the client created is the client's.</summary>
    private async Task DisposeTransportAsync(IClientTransport? transport)
    {
        try
        {
            if (transport is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else if (transport is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Releasing the transport of MCP server {ServerName} failed", _config.Name);
        }
    }

    /// <inheritdoc/>
    public async Task DisconnectAsync()
    {
        McpClient? client;
        IClientTransport? transport;
        lock (_lock)
        {
            client = _client;
            transport = _transport;
            _client = null;
            _transport = null;
            _cachedTools = null;
        }

        if (client is not null)
        {
            // Unregister first
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;

            await client.DisposeAsync();
            await DisposeTransportAsync(transport);
            _logger.LogInformation("Disconnected from MCP server: {ServerName}", _config.Name);
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        // I-19: Capture _client under lock before using it (same pattern as DisconnectAsync)
        McpClient? client;
        lock (_lock)
        {
            client = _client;
        }

        if (client != null)
        {
            try
            {
                // Force synchronous disposal during process exit
                client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
                // Ignore errors during shutdown
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ITool>> GetToolsAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_client is null)
            {
                throw new InvalidOperationException(
                    $"Not connected to MCP server: {_config.Name}. Call ConnectAsync first.");
            }

            if (_cachedTools is not null)
            {
                return _cachedTools;
            }
        }

        await RefreshToolsAsync(cancellationToken);

        lock (_lock)
        {
            return _cachedTools ?? [];
        }
    }

    /// <inheritdoc/>
    public async Task RefreshToolsAsync(CancellationToken cancellationToken = default)
    {
        McpClient client;
        lock (_lock)
        {
            if (_client is null)
            {
                throw new InvalidOperationException(
                    $"Not connected to MCP server: {_config.Name}. Call ConnectAsync first.");
            }
            client = _client;
        }

        _logger.LogDebug("Fetching tools from MCP server: {ServerName}", _config.Name);

        // The overload without request parameters follows NextCursor: every page of tools/list, not only the first.
        var mcpTools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        // Each call is bounded by the server's TimeoutSeconds on every transport (stdio included); on HTTP/SSE the
        // same value is also the HttpClient.Timeout, which the wrapper reports as the same tool error.
        var callTimeout = TimeSpan.FromSeconds(_config.TimeoutSeconds);
        var wrappedTools = mcpTools.Select(t => new McpToolWrapper(t.ProtocolTool, client, _config.Name) { CallTimeout = callTimeout })
            .Cast<ITool>()
            .ToList();

        lock (_lock)
        {
            _cachedTools = wrappedTools;
        }

        _logger.LogInformation(
            "Found {ToolCount} tools from MCP server {ServerName}: {ToolNames}",
            wrappedTools.Count,
            _config.Name,
            string.Join(", ", wrappedTools.Select(t => t.Name)));
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
    }

    /// <summary>
    /// Creates the appropriate transport based on configuration.
    /// </summary>
    private IClientTransport CreateTransport()
    {
        return _config.TransportType switch
        {
            McpTransportType.Stdio => CreateStdioTransport(),
            McpTransportType.StreamableHttp or McpTransportType.Sse => CreateHttpTransport(),
            _ => throw new NotSupportedException(
                $"Transport type {_config.TransportType} is not supported.")
        };
    }

    /// <summary>
    /// Creates a stdio transport for local MCP server execution.
    /// </summary>
    private StdioClientTransport CreateStdioTransport()
    {
        var options = new StdioClientTransportOptions
        {
            Command = _config.Command!,
            Arguments = _config.Arguments?.ToArray() ?? []
        };

        if (!string.IsNullOrEmpty(_config.WorkingDirectory))
        {
            options.WorkingDirectory = _config.WorkingDirectory;
        }

        if (_config.EnvironmentVariables is { Count: > 0 })
        {
            // Fix: Cast explicitly to IDictionary<string, string?>
            var envVars = new Dictionary<string, string?>();
            foreach (var kvp in _config.EnvironmentVariables)
            {
                envVars[kvp.Key] = kvp.Value;
            }
            options.EnvironmentVariables = envVars;
        }

        return new StdioClientTransport(options);
    }

    /// <summary>
    /// Creates an HTTP transport for remote servers (<see cref="McpTransportType.StreamableHttp"/> or <see cref="McpTransportType.Sse"/>).
    /// </summary>
    private HttpClientTransport CreateHttpTransport()
        => new(HttpOptions(_config), CreateConfiguredHttpClient(), loggerFactory: null, ownsHttpClient: true);

    /// <summary>
    /// The options of the HTTP transport: <see cref="McpTransportType.Sse"/> speaks only the legacy SSE transport;
    /// <see cref="McpTransportType.StreamableHttp"/> tries Streamable HTTP and falls back to SSE (the SDK's auto-detection, as before).
    /// </summary>
    internal static HttpClientTransportOptions HttpOptions(McpServerConfig config) => new()
    {
        Endpoint = new Uri(config.Url!),
        TransportMode = config.TransportType == McpTransportType.Sse ? HttpTransportMode.Sse : HttpTransportMode.AutoDetect
    };

    private HttpClient CreateConfiguredHttpClient()
    {
        var client = new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(_config.TimeoutSeconds);

        if (_config.Headers is not null)
        {
            foreach (var kvp in _config.Headers)
            {
                client.DefaultRequestHeaders.Add(kvp.Key, kvp.Value);
            }
        }

        return client;
    }
}
