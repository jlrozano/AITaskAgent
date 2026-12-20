using AITaskAgent.Configuration;
using McpIntegration.Abstractions;
using McpIntegration.Configuration;
using McpIntegration.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace McpIntegration.Extensions;

/// <summary>
/// Extension methods for registering MCP services.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds an MCP Tool Provider with the specified configuration.
    /// </summary>
    public static IServiceCollection AddMcpToolProvider(
        this IServiceCollection services,
        string serverName,
        Action<McpServerConfigBuilder> configure)
    {
        var builder = new McpServerConfigBuilder(serverName);
        configure(builder);
        return services.AddExtension(new McpExtension(builder.Build()));
    }

    /// <summary>The registrations of <see cref="McpExtension"/>.</summary>
    /// <remarks>
    /// Every server is a keyed service under its name (<c>GetRequiredKeyedService&lt;IMcpToolProvider&gt;(name)</c>; all of them with
    /// <c>KeyedService.AnyKey</c>). The unkeyed <see cref="IMcpToolProvider"/> stays the first server registered, as before.
    /// </remarks>
    internal static void RegisterProvider(IServiceCollection services, McpServerConfig config)
    {
        services.TryAddTransient<IMcpToolProvider>(sp =>
            new McpToolProvider(config, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<McpToolProvider>>()));
        services.AddKeyedTransient<IMcpToolProvider>(config.Name, (sp, _) =>
            new McpToolProvider(config, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<McpToolProvider>>()));
    }

    /// <summary>
    /// Builder for McpServerConfig.
    /// </summary>
    public class McpServerConfigBuilder(string name)
    {
        private readonly string _name = name;
        private McpTransportType _transportType = McpTransportType.StreamableHttp;
        private string? _url;
        private string? _command;
        private readonly List<string> _arguments = [];
        private string? _workingDirectory;
        private readonly Dictionary<string, string> _environmentVariables = [];
        private readonly Dictionary<string, string> _headers = [];
        private int _timeoutSeconds = 30;

        /// <summary>Sets the server URL used by the HTTP transports (StreamableHttp, Sse).</summary>
        /// <param name="url">Address of the MCP endpoint.</param>
        /// <returns>This builder.</returns>
        public McpServerConfigBuilder WithUrl(string url)
        {
            _url = url;
            return this;
        }

        /// <summary>Sets the transport. Default: <see cref="McpTransportType.StreamableHttp"/>.</summary>
        /// <param name="type">Transport used to reach the server.</param>
        /// <returns>This builder.</returns>
        public McpServerConfigBuilder WithTransportType(McpTransportType type)
        {
            _transportType = type;
            return this;
        }

        /// <summary>
        /// Switches to the stdio transport and sets the command that starts the server. Replaces the arguments of an earlier call.
        /// </summary>
        /// <param name="command">Executable to launch (for example <c>npx</c> or <c>node</c>).</param>
        /// <param name="arguments">Command-line arguments passed to <paramref name="command"/>.</param>
        /// <returns>This builder.</returns>
        public McpServerConfigBuilder WithStdioTransport(string command, params string[] arguments)
        {
            _transportType = McpTransportType.Stdio;
            _command = command;
            _arguments.Clear();
            _arguments.AddRange(arguments);
            return this;
        }

        /// <summary>Sets the working directory of the stdio server process.</summary>
        /// <param name="path">Directory the command runs in.</param>
        /// <returns>This builder.</returns>
        public McpServerConfigBuilder WithWorkingDirectory(string path)
        {
            _workingDirectory = path;
            return this;
        }

        /// <summary>Adds an environment variable for the stdio server process; the same key again replaces the value.</summary>
        /// <param name="key">Variable name.</param>
        /// <param name="value">Variable value.</param>
        /// <returns>This builder.</returns>
        public McpServerConfigBuilder WithEnvironmentVariable(string key, string value)
        {
            _environmentVariables[key] = value;
            return this;
        }

        /// <summary>
        /// Adds an HTTP header to the configuration (e.g. for Authentication).
        /// </summary>
        public McpServerConfigBuilder WithHeader(string key, string value)
        {
            _headers[key] = value;
            return this;
        }

        /// <summary>
        /// Sets <see cref="McpServerConfig.TimeoutSeconds"/>, the limit of each tool call (and, on HTTP, of every request). Default: 30.
        /// </summary>
        /// <param name="seconds">Limit in seconds; zero or negative disables the per-call limit on stdio only.</param>
        /// <returns>This builder.</returns>
        public McpServerConfigBuilder WithTimeout(int seconds)
        {
            _timeoutSeconds = seconds;
            return this;
        }

        /// <summary>
        /// Creates the <see cref="McpServerConfig"/> with the values set so far. It does not validate them: see
        /// <see cref="McpServerConfig.Validate"/>.
        /// </summary>
        /// <returns>The server configuration.</returns>
        public McpServerConfig Build()
        {
            return new McpServerConfig
            {
                Name = _name,
                TransportType = _transportType,
                Url = _url,
                Command = _command,
                Arguments = _arguments,
                WorkingDirectory = _workingDirectory,
                EnvironmentVariables = _environmentVariables,
                Headers = _headers,
                TimeoutSeconds = _timeoutSeconds
            };
        }
    }
}
