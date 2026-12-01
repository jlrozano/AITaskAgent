using AITaskAgent.Configuration;
using AITaskAgent.Core.Models;
using AITaskAgent.FileTools;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using McpIntegration.Configuration;
using McpIntegration.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Engine;

/// <summary>A tool LLM steps can name in <c>tools</c> (<c>GET /api/tools</c>, architecture §10.2).</summary>
/// <param name="Name">Name to use in <c>tools: [...]</c>: the tool's own name for the one that wins it, the qualified name for one another tool shadows.</param>
/// <param name="Description">What the tool does, as the model sees it.</param>
/// <param name="Source"><c>Plugin:&lt;id&gt;</c>, <c>Host</c> (an <c>ITool</c> the host registers), <c>FileTools</c> or <c>Mcp:&lt;server&gt;</c>.</param>
/// <param name="Parameters">JSON Schema of its arguments (null when the tool declares none that parse).</param>
/// <param name="QualifiedName"><c>&lt;Source&gt;:&lt;name&gt;</c> (<c>FileTools:view_file</c>, <c>Plugin:CodebaseAnalysis:view_file</c>): always accepted in <c>tools</c>, never ambiguous.</param>
public sealed record ToolInfoDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("parameters")] JsonNode? Parameters,
    [property: JsonPropertyName("qualifiedName")] string QualifiedName = "");

/// <summary>The tools of the current environment and what kept some from being listed (an MCP server that did not answer...).</summary>
public sealed record ToolListing(IReadOnlyList<ToolInfoDto> Tools, IReadOnlyList<string> Problems);

/// <summary>The tools one engine collection gets: live tools for a run, stand-ins with the same definition for a validation.</summary>
internal sealed class EngineToolSet : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _owned;

    internal EngineToolSet(IReadOnlyList<(ITool Tool, string Source)> tools, IReadOnlyList<string> problems, List<IAsyncDisposable> owned,
        IReadOnlyDictionary<string, string>? ambiguous = null, IReadOnlyList<(ITool Tool, string Source)>? shadowed = null)
    {
        Tools = tools;
        Shadowed = shadowed ?? [];
        Problems = problems;
        _owned = owned;
        Ambiguous = ambiguous ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public static EngineToolSet Empty { get; } = new([], [], []);

    /// <summary>
    /// Tool names a plugin offers and an MCP server of the package offers too (name → who offers it): the plugin's is the one listed and
    /// run, and a step that names one is invalid (<c>tool_ambiguous</c>). A name FileTools also has is not here: the plugin wins it.
    /// </summary>
    public IReadOnlyDictionary<string, string> Ambiguous { get; }

    /// <summary>Tools by name (first source wins), with their source.</summary>
    public IReadOnlyList<(ITool Tool, string Source)> Tools { get; }

    /// <summary>Tools whose bare name another one has (they lost <see cref="Tools"/>): reachable only by their qualified name.</summary>
    public IReadOnlyList<(ITool Tool, string Source)> Shadowed { get; }

    /// <summary><c>&lt;Source&gt;:&lt;name&gt;</c>, the name that reaches one tool whatever else shares its bare name (architecture §25.9).</summary>
    public static string QualifiedName(string source, string name) => $"{source}:{name}";

    /// <summary>Servers that could not be listed, names that clash, folders left out: never secrets.</summary>
    public IReadOnlyList<string> Problems { get; }

    /// <summary>What a step may name: the bare names of the winners plus the qualified name of every tool, shadowed ones included.</summary>
    public IReadOnlyCollection<string> Names => [.. Tools.Select(t => t.Tool.Name), .. Tools.Concat(Shadowed).Select(t => QualifiedName(t.Source, t.Tool.Name))];

    /// <summary>Registers every tool as an <see cref="ITool"/> singleton, plus a per-collection <see cref="ITools"/> with them.</summary>
    public void Register(IServiceCollection services)
    {
        // The plugins' and the host's tools are registered by the collection itself (its own instances, built for its configuration): the
        // copies of the listing only stand for their names. Every tool also gets its qualified name as a ToolAlias (a plugin's own aliases
        // are registered with its instances by PluginWiring; a host tool's alias points at the host's real instance).
        foreach ((ITool tool, _) in Tools.Where(t => t.Source != "Host" && !t.Source.StartsWith("Plugin:", StringComparison.Ordinal)))
        {
            services.AddSingleton(tool);
        }

        foreach ((ITool tool, string source) in Tools.Concat(Shadowed))
        {
            if (source.StartsWith("Plugin:", StringComparison.Ordinal))
            {
                continue;
            }

            string alias = QualifiedName(source, tool.Name);
            if (source == "Host")
            {
                string name = tool.Name;
                services.AddSingleton(sp => new ToolAlias(alias, sp.GetServices<ITool>().FirstOrDefault(t =>
                    string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase) && WorkflowDesigner.Core.Plugins.PluginWiring.PluginIdOf(t.GetType()) == null) ?? tool));
            }
            else
            {
                services.AddSingleton(new ToolAlias(alias, tool));
            }
        }

        // Replaces the framework's AvailableTools.Instance (process-wide) with this collection's own registry.
        services.AddSingleton<ITools>(new AITaskAgent.LLM.Tools.Implementation.AvailableTools(Tools.Select(t => t.Tool)));
    }

    /// <summary>The winners under their bare names, then the shadowed tools under their qualified names (so a picker can offer them).</summary>
    public ToolListing ToListing() => new(
        [.. Tools.Select(t => Describe(t.Tool, t.Source, bare: true)), .. Shadowed.Select(t => Describe(t.Tool, t.Source, bare: false))],
        Problems);

    private static ToolInfoDto Describe(ITool tool, string source, bool bare)
    {
        ToolDefinition definition = tool.GetDefinition();
        JsonNode? parameters;
        try
        {
            parameters = string.IsNullOrWhiteSpace(definition.ParametersJsonSchema) ? null : JsonNode.Parse(definition.ParametersJsonSchema);
        }
        catch (JsonException)
        {
            parameters = null;
        }

        string qualified = QualifiedName(source, definition.Name);
        return new ToolInfoDto(bare ? definition.Name : qualified, definition.Description ?? string.Empty, source, parameters, qualified);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (IAsyncDisposable owned in _owned)
        {
            try
            {
                await owned.DisposeAsync();
            }
            catch (Exception)
            {
                // A server that does not close cleanly must not fail the run that used it.
            }
        }
    }
}

/// <summary>
/// The tools of the environment: the file tools (when <c>FileTools.Enabled</c>) and the tools of every MCP server of
/// <c>Mcp</c>. Every server is connected on its own (<see cref="McpToolProvider"/>), so all of them take effect, not
/// only the first one as with <c>McpExtension</c> (TryAdd).
/// </summary>
/// <remarks>
/// Listing an MCP server means starting it (Stdio) or calling it (HTTP), so what <see cref="ListAsync"/> and the
/// validation see is cached for <see cref="ListingTtl"/> per server configuration. A run always connects its own
/// servers and disconnects them when it ends.
/// </remarks>
public sealed class ToolCatalog(ILoggerFactory? loggerFactory = null, WorkflowDesignerOptions? options = null)
{
    /// <summary>How long the definitions listed from an MCP server are reused by listings and validations.</summary>
    public static TimeSpan ListingTtl { get; set; } = TimeSpan.FromSeconds(60);

    private readonly ILoggerFactory _loggers = loggerFactory ?? NullLoggerFactory.Instance;
    private readonly Lock _cacheLock = new();
    private (long Revision, IReadOnlyList<(ITool Tool, string Source)> Tools)? _hostTools;
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<ToolDefinition> Tools, string? Problem)> _cache = new(StringComparer.Ordinal);

    /// <summary>The tools active with the configuration of a package (<c>GET /packages/{id}/tools</c>).</summary>
    /// <exception cref="InvalidDataException">config.json is not a JSON object.</exception>
    public async Task<ToolListing> ListAsync(ConfigStore environment, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(environment);
        JsonObject? env;
        List<string> problems = [];
        try
        {
            env = environment.ReadForEngine();
        }
        catch (ApiKeyDecryptionException ex)
        {
            // Only the MCP servers need their secrets here; the file tools are listed anyway.
            problems.Add(ex.Message);
            env = environment.ReadRaw();
            if (env != null)
            {
                env.Remove(EnvironmentJson.FindKey(env, EnvironmentSections.Mcp) ?? EnvironmentSections.Mcp);
            }
        }

        await using EngineToolSet set = await ForValidationAsync(env, includeMcp: true, cancellationToken);
        ToolListing listing = set.ToListing();
        return listing with { Problems = [.. problems, .. listing.Problems] };
    }

    /// <summary>Stand-ins of every tool (definitions only; executing one fails), for a validation.</summary>
    internal async Task<EngineToolSet> ForValidationAsync(JsonObject? engineEnvironment, bool includeMcp, CancellationToken cancellationToken)
    {
        List<(ITool, string)> tools = [];
        List<string> problems = [];
        AddHostTools(tools);
        AddFileTools(engineEnvironment, tools, problems);

        if (includeMcp)
        {
            (IReadOnlyList<McpServerConfig> servers, IReadOnlyList<string> configProblems) = EngineSettings.Mcp(engineEnvironment);
            problems.AddRange(configProblems);
            foreach (McpServerConfig server in servers)
            {
                (IReadOnlyList<ToolDefinition> definitions, string? problem) = await ListServerAsync(server, cancellationToken);
                if (problem != null)
                {
                    problems.Add(problem);
                }

                tools.AddRange(definitions.Select(d => ((ITool)new ListedTool(d), $"Mcp:{server.Name}")));
            }
        }

        Dictionary<string, string> ambiguous = new(StringComparer.OrdinalIgnoreCase);
        List<(ITool, string)> shadowed = [];
        return new EngineToolSet(Deduplicate(tools, problems, ambiguous, shadowed), problems, [], ambiguous, shadowed);
    }

    /// <summary>Live tools for a run: the file tools and, with <paramref name="includeMcp"/>, every MCP server connected.</summary>
    internal async Task<EngineToolSet> ForRunAsync(JsonObject? engineEnvironment, bool includeMcp, CancellationToken cancellationToken)
    {
        List<(ITool, string)> tools = [];
        List<string> problems = [];
        List<IAsyncDisposable> owned = [];
        AddHostTools(tools);
        AddFileTools(engineEnvironment, tools, problems);

        if (includeMcp)
        {
            (IReadOnlyList<McpServerConfig> servers, IReadOnlyList<string> configProblems) = EngineSettings.Mcp(engineEnvironment);
            problems.AddRange(configProblems);
            foreach (McpServerConfig server in servers)
            {
                McpToolProvider provider = new(server, _loggers.CreateLogger<McpToolProvider>());
                owned.Add(provider);
                try
                {
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(server.TimeoutSeconds));
                    await provider.ConnectAsync(timeout.Token);
                    IReadOnlyList<ITool> listed = await provider.GetToolsAsync(timeout.Token);
                    tools.AddRange(listed.Select(t => (t, $"Mcp:{server.Name}")));
                    Remember(server, [.. listed.Select(t => t.GetDefinition())], null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    problems.Add(ServerProblem(server, ex));
                }
            }
        }

        Dictionary<string, string> ambiguous = new(StringComparer.OrdinalIgnoreCase);
        List<(ITool, string)> shadowed = [];
        return new EngineToolSet(Deduplicate(tools, problems, ambiguous, shadowed), problems, owned, ambiguous, shadowed);
    }

    private void AddFileTools(JsonObject? engineEnvironment, List<(ITool, string)> tools, List<string> problems)
    {
        FileToolsSettings settings = EngineSettings.FileTools(engineEnvironment);
        if (!settings.Enabled)
        {
            return;
        }

        problems.AddRange(settings.Warnings);
        tools.AddRange(FileToolInstances().Select(t => (t, "FileTools")));
    }

    /// <summary>
    /// The tools of the plugins (source <c>Plugin:&lt;id&gt;</c>) and the <see cref="ITool"/> services the host registers (<c>Host</c>), so a step's
    /// <c>tools: [...]</c> can name them and the tool list shows them; listed before FileTools and MCP, so a plugin's tool wins a name clash with
    /// them (as in a run, where the plugin's instance is registered first). The run's own engine collection builds its own copies, so these
    /// instances only stand for the names. Read again when the plugins change.
    /// </summary>
    private void AddHostTools(List<(ITool, string)> tools)
    {
        if (options == null)
        {
            return;
        }

        long revision = WorkflowDesigner.Core.Plugins.PluginService.Of(options)?.Revision ?? 0;
        IReadOnlyList<(ITool Tool, string Source)> listed;
        lock (_cacheLock)
        {
            if (_hostTools is { } cached && cached.Revision == revision)
            {
                listed = cached.Tools;
            }
            else
            {
                using ServiceProvider provider = EngineServices.Create(options, environment: null, LlmServiceMode.None).BuildServiceProvider();
                listed = [.. provider.GetServices<ITool>().Select(t => (t, WorkflowDesigner.Core.Plugins.PluginWiring.PluginIdOf(t.GetType()) is { } id ? "Plugin:" + id : "Host"))];
                _hostTools = (revision, listed);
            }
        }

        tools.AddRange(listed);
    }

    /// <summary>One instance of each file tool (they keep no state of their own: their roots are static).</summary>
    private static IReadOnlyList<ITool> FileToolInstances()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddExtension(new FileToolsExtension());
        using ServiceProvider provider = services.BuildServiceProvider();
        return [.. provider.GetServices<ITool>()];
    }

    private async Task<(IReadOnlyList<ToolDefinition> Tools, string? Problem)> ListServerAsync(McpServerConfig server, CancellationToken cancellationToken)
    {
        string key = CacheKey(server);
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.At < ListingTtl)
            {
                return (hit.Tools, hit.Problem);
            }
        }

        try
        {
            await using McpToolProvider provider = new(server, _loggers.CreateLogger<McpToolProvider>());
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(server.TimeoutSeconds));
            await provider.ConnectAsync(timeout.Token);
            IReadOnlyList<ToolDefinition> definitions = [.. (await provider.GetToolsAsync(timeout.Token)).Select(t => t.GetDefinition())];
            Remember(server, definitions, null);
            return (definitions, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            string problem = ServerProblem(server, ex);
            Remember(server, [], problem);
            return ([], problem);
        }
    }

    private void Remember(McpServerConfig server, IReadOnlyList<ToolDefinition> tools, string? problem)
    {
        lock (_cacheLock)
        {
            _cache[CacheKey(server)] = (DateTimeOffset.UtcNow, tools, problem);
        }
    }

    /// <summary>The server's message only (never its configuration, which holds secrets).</summary>
    private static string ServerProblem(McpServerConfig server, Exception ex)
        => ex is OperationCanceledException
            ? $"MCP server '{server.Name}' did not answer within {server.TimeoutSeconds} s; its tools are not available."
            : $"MCP server '{server.Name}' could not be listed ({ex.GetType().Name}: {ex.Message}); its tools are not available.";

    /// <summary>Hash of the whole configuration: a change of command, URL or secret is a new entry; the secret is never kept as text.</summary>
    private static string CacheKey(McpServerConfig server)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(server))));

    /// <summary>
    /// The first tool of each name (case-insensitive, as the step resolves them); later ones are reported. A plugin's tool comes first and wins
    /// over one of FileTools with the same name, with an informative problem only (a plugin may carry its own copy of FileTools on purpose:
    /// CodebaseAnalysis does). Against an MCP server of the package it also wins, but the name goes to <paramref name="ambiguous"/> so a step
    /// that names it is invalid (<c>tool_ambiguous</c>): the package's own server is not something to override silently. The losers are added to
    /// <paramref name="shadowed"/> and stay reachable by their qualified name (<see cref="EngineToolSet.QualifiedName"/>).
    /// </summary>
    internal static List<(ITool Tool, string Source)> Deduplicate(
        List<(ITool Tool, string Source)> tools, List<string> problems, Dictionary<string, string> ambiguous, List<(ITool Tool, string Source)>? shadowed = null)
    {
        Dictionary<string, string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<(ITool, string)> unique = [];
        foreach ((ITool tool, string source) in tools)
        {
            if (seen.TryGetValue(tool.Name, out string? first))
            {
                shadowed?.Add((tool, source));
                string reach = $"it stays reachable as '{EngineToolSet.QualifiedName(source, tool.Name)}'";
                if (first.StartsWith("Plugin:", StringComparison.Ordinal) && source == "FileTools")
                {
                    problems.Add($"Tool '{tool.Name}' of FileTools has the same name as one of {first}: the plugin's is listed and used (informative, not an error); {reach}.");
                }
                else if (first.StartsWith("Plugin:", StringComparison.Ordinal) && source.StartsWith("Mcp:", StringComparison.Ordinal))
                {
                    ambiguous[tool.Name] = ambiguous.TryGetValue(tool.Name, out string? already) ? $"{already}, {source}" : $"{first} and {source}";
                    problems.Add($"Tool '{tool.Name}' of {source} has the same name as one of {first}: the plugin's is listed and used, and a step that names it is ambiguous (tool_ambiguous); {reach}.");
                }
                else
                {
                    problems.Add($"Tool '{tool.Name}' of {source} has the same name as one of {first}; the one of {first} is used ({reach}).");
                }

                continue;
            }

            seen[tool.Name] = source;
            unique.Add((tool, source));
        }

        return unique;
    }

    /// <summary>A tool known by its definition only: validations compile against it, nothing ever executes it.</summary>
    private sealed class ListedTool(ToolDefinition definition) : ITool
    {
        public string Name => definition.Name;

        public string Description => definition.Description ?? string.Empty;

        public ToolDefinition GetDefinition() => definition;

        public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Validation never executes a tool.");
    }
}

/// <summary>
/// Applies a run's file tool roots to <see cref="FileToolsConfiguration"/>, which is process-wide: the root and the
/// additional folders are replaced as a whole, under a lock. Runs that execute at the same time share the last roots
/// applied (see core-api.md); with the default <c>MaxConcurrentRuns = 1</c> that never happens.
/// </summary>
internal static class FileToolsScope
{
    private static readonly Lock Gate = new();

    public static void Apply(FileToolsSettings settings)
    {
        lock (Gate)
        {
            FileToolsConfiguration.ClearAdditionalAllowedDirectories();
            FileToolsConfiguration.RootDirectory = settings.Root;
            foreach (string folder in settings.Additional)
            {
                FileToolsConfiguration.AddAllowedDirectory(folder);
            }
        }
    }
}
