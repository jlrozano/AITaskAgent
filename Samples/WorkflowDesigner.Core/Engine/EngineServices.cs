using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.CSharp;
using AITaskAgent.LLM.Conversation.Storage;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Models;
using AITaskAgent.Observability;
using AITaskAgent.Script.Configuration;
using AITaskAgent.Script.Hosting;
using AITaskAgent.Support.Template;
using AITaskAgent.YAML.Configuration;
using GeminiLlmService;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenAILLmService;
using System.Text;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Engine;

/// <summary>How the LLM services of an engine collection are registered.</summary>
internal enum LlmServiceMode
{
    /// <summary>None: the collection is only inspected (catalog).</summary>
    None,

    /// <summary>A stand-in per <c>ServiceType</c> that throws if called: the YAML compiles, nothing reaches a provider (validation).</summary>
    Stub,

    /// <summary>The real service of each <c>ServiceType</c> the Core knows (runs).</summary>
    Real
}

/// <summary>What a run (or validation) adds to its engine collection beside the environment.</summary>
/// <param name="Storage">The storages of <c>environment.json</c>.</param>
/// <param name="Tools">Tools the LLM steps may name.</param>
/// <param name="SharedContexts">Contexts kept by the designer when <c>Storage.Context</c> is <c>memory</c>.</param>
/// <param name="SharedConversations">Conversations kept by the designer when <c>Storage.Conversation</c> is <c>memory</c>.</param>
/// <param name="ExecPolicy">The policy of <c>ExecStep</c> (<see cref="DesignerExecPolicy"/>); registered after the host's own services, so it cannot be replaced by them.</param>
/// <param name="Unit">The compiled C# unit of the package (architecture §15): registered for the <c>CSharpStep</c>s with its hooks; the provider of the collection disposes it.</param>
/// <param name="PackageName">The package's name (the source of the unit's hooks, <c>unit:&lt;name&gt;</c>).</param>
/// <param name="Scripts">The JavaScript libraries of the package and what its trusted run may call on the host (architecture §18); null leaves the catalog as it is.</param>
/// <param name="CSharpPolicy">The policy of the unit's code, steps, hooks and validators (<see cref="DesignerCSharpPolicy"/>); registered after the host's own services like <paramref name="ExecPolicy"/>.</param>
internal sealed record EngineExtras(
    StorageSettings? Storage = null,
    EngineToolSet? Tools = null,
    SharedContextStore? SharedContexts = null,
    SharedConversationStore? SharedConversations = null,
    IExecStepPolicy? ExecPolicy = null,
    CSharpUnit? Unit = null,
    string PackageName = "",
    ICSharpExecutionPolicy? CSharpPolicy = null,
    ScriptSupport? Scripts = null);

/// <summary>
/// Builds the service collection of the engine the designer drives: <c>AddAITaskAgent</c> (core + LLM),
/// <c>AddScriptExtension</c>, <c>AddCSharpExtension</c>, <c>AddAITaskAgentYaml</c>, the workspace's environment as configuration, the
/// loaded plugins' contributions and steps, and <see cref="WorkflowDesignerOptions.ConfigureEngineServices"/> last.
/// </summary>
internal static class EngineServices
{
    /// <summary>The <c>ILlmService.Name</c>s the Core can register, with the type that implements each.</summary>
    internal static readonly IReadOnlyDictionary<string, Type> KnownLlmServices = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase)
    {
        ["openai"] = typeof(OpenAILlmService),
        ["openrouter"] = typeof(OpenRouterLlmService),
        ["azure-openai"] = typeof(AzureOpenAILlmService),
        ["gemini"] = typeof(GeminiLlmService.GeminiLlmService),
        // Claude Code as a program (the user's own login, no API key): the provider's BaseUrl is the path of claude.exe, or just "claude" to find it in PATH.
        [AITaskAgent.ClaudeCode.ClaudeCodeLlmService.ServiceName] = typeof(AITaskAgent.ClaudeCode.ClaudeCodeLlmService),
    };

    public static ServiceCollection Create(
        WorkflowDesignerOptions options,
        JsonObject? environment,
        LlmServiceMode llm,
        IEventChannel? eventChannel = null,
        string? promptsFolder = null,
        Action<ILoggingBuilder>? logging = null,
        EngineExtras? extras = null)
    {
        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(BuildConfiguration(environment, extras?.Storage));
        services.AddLogging(builder => logging?.Invoke(builder));

        // Memory storages shared by every run of the designer (one provider per run would lose them with the run).
        // Registered before AddAITaskAgent, whose TryAdd keeps them; file storages come from AITaskAgent:Storage.
        if (extras?.SharedContexts is { } contexts)
        {
            services.AddSingleton<IPipelineContextStorage>(sp => new SharedMemoryContextStorage(
                contexts, () => sp.GetRequiredService<PipelineContextFactory>().NewContext()));
        }

        if (extras?.SharedConversations is { } conversations)
        {
            services.AddSingleton<IConversationStorage>(conversations);
        }

        if (eventChannel != null)
        {
            // Registered before AddAITaskAgent, whose TryAdd keeps it: the run's own channel is the "global" one of
            // its provider, so the pipeline never disposes it under the subscriber.
            services.AddSingleton(eventChannel);
        }

        if (promptsFolder != null)
        {
            services.AddSingleton<ITemplateProvider>(new FileTemplateProvider(promptsFolder, enableCache: false));
        }

        if (llm != LlmServiceMode.None)
        {
            foreach (string serviceType in ServiceTypes(environment))
            {
                if (llm == LlmServiceMode.Stub)
                {
                    services.AddSingleton<ILlmService>(new StubLlmService(serviceType));
                }
                else if (Match(serviceType) is { } type && !services.Any(d => d.ServiceType == type))
                {
                    services.AddSingleton(type);
                    services.AddSingleton(sp => (ILlmService)sp.GetRequiredService(type));
                }
            }
        }

        services.AddAITaskAgent();
        services.AddScriptExtension();
        services.AddCSharpExtension();
        services.AddAITaskAgentYaml();

        // The loaded plugins (architecture §25.9): composed configuration, hooks, templates after the package's prompts/, tools and response
        // types, before the host's own registrations (so it can still override) and before the designer's tool set (so a step resolves the
        // plugin's own tool instance, built for this collection's configuration).
        options.Plugins?.ApplyContributions(services);

        // After AddAITaskAgent: its ITools (the process-wide AvailableTools.Instance) is replaced by this collection's.
        extras?.Tools?.Register(services);

        options.ConfigureEngineServices?.Invoke(services);

        // The plugins' steps: after the host's registrations, so a type of the host keeps its tag (the loader already reported that
        // collision when the plugin was installed).
        options.Plugins?.AddSteps(services);

        // After the host's services: the unit's hooks go on top of whatever registry the host left.
        if (extras?.Unit is { } unit)
        {
            services.AddCSharpUnit(unit, extras.PackageName);
        }

        // The package's libraries and, for a trusted run, the host functions it may call (default deny: without Host nothing is granted).
        if (extras?.Scripts is { } scripts)
        {
            foreach (ScriptLibrary library in scripts.Libraries)
            {
                services.AddScriptLibrary(library);
            }

            services.RemoveAll<ScriptHostOptions>();
            if (scripts.Host != null)
            {
                services.AddSingleton(scripts.Host);
            }
        }

        // Last on purpose: a host's ConfigureEngineServices cannot swap the trust check for a permissive policy.
        if (extras?.ExecPolicy is { } execPolicy)
        {
            services.RemoveAll<IExecStepPolicy>();
            services.AddSingleton(execPolicy);
        }

        if (extras?.CSharpPolicy is { } csharpPolicy)
        {
            services.RemoveAll<ICSharpExecutionPolicy>();
            services.AddSingleton(csharpPolicy);
        }

        return services;
    }

    /// <summary>
    /// <c>ServiceType</c> of every provider (the provider's name when it has none), as the framework resolves them.
    /// </summary>
    internal static IEnumerable<string> ServiceTypes(JsonObject? environment)
    {
        if (EnvironmentJson.GetObject(environment, "Providers") is not { } providers)
        {
            return [];
        }

        return providers
            .Select(p => EnvironmentJson.GetString(p.Value as JsonObject, "ServiceType") is { Length: > 0 } type ? type : p.Key)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The known service the framework would pick for <paramref name="serviceType"/>: same name, else a name containing it.</summary>
    private static Type? Match(string serviceType)
        => KnownLlmServices.TryGetValue(serviceType, out Type? exact)
            ? exact
            : KnownLlmServices.FirstOrDefault(kv => kv.Key.Contains(serviceType, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>The name in <see cref="KnownLlmServices"/> that <paramref name="serviceType"/> resolves to (same rule as a run); null when none.</summary>
    internal static string? CanonicalServiceType(string serviceType)
        => string.IsNullOrWhiteSpace(serviceType)
            ? null
            : KnownLlmServices.Keys.FirstOrDefault(k => k.Equals(serviceType.Trim(), StringComparison.OrdinalIgnoreCase))
              ?? KnownLlmServices.Keys.FirstOrDefault(k => k.Contains(serviceType.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The environment as the <c>AITaskAgent:LlmProviders</c> section (the framework expands <c>${VAR}</c> from it),
    /// without the designer's own sections; the file storages as <c>AITaskAgent:Storage</c> (absolute folders).
    /// </summary>
    private static IConfiguration BuildConfiguration(JsonObject? environment, StorageSettings? storage)
    {
        ConfigurationBuilder builder = new();
        JsonObject aitask = new();
        if (environment != null)
        {
            aitask["LlmProviders"] = EngineSettings.LlmSection(environment);
        }

        // The limits reach the framework as its own options; the per-type ones are applied to the compiled steps (TimeoutSettings.Apply).
        TimeoutSettings timeouts = TimeoutSettings.From(environment);
        aitask["Timeouts"] = new JsonObject
        {
            ["DefaultPipelineTimeout"] = timeouts.Workflow.ToString("c", System.Globalization.CultureInfo.InvariantCulture),
            ["DefaultStepTimeout"] = timeouts.Step.ToString("c", System.Globalization.CultureInfo.InvariantCulture)
        };
        if (timeouts.Tool is { } tool)
        {
            // Absent, the framework keeps its own default for tool calls: no limit.
            aitask["Timeouts"]!["DefaultToolTimeout"] = tool.ToString("c", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (storage != null)
        {
            JsonObject section = new();
            if (!storage.ContextInMemory)
            {
                section["Context"] = new JsonObject { ["Type"] = storage.ContextType, ["Directory"] = storage.ContextDirectory };
            }

            if (!storage.ConversationInMemory)
            {
                section["Conversation"] = new JsonObject { ["Type"] = storage.ConversationType, ["Directory"] = storage.ConversationDirectory };
            }

            aitask["Storage"] = section;
        }

        // The configuration of the plugins (architecture §25.9): { "Plugins": { "<id>": {...} } } of config.json is what the plugin reads from
        // IConfiguration as AITaskAgent:Plugins:<id>; its defaults and root sections are composed over it (PluginWiring.Compose).
        JsonObject? migrated = environment;
        if (environment != null && EnvironmentJson.FindKey(environment, EnvironmentSections.LegacyExtensions) != null)
        {
            migrated = (JsonObject)environment.DeepClone();
            Plugins.PluginConfigMigration.Migrate(migrated);
        }

        if (EnvironmentJson.GetObject(migrated, EnvironmentSections.Plugins) is { Count: > 0 } pluginSections)
        {
            aitask["Plugins"] = pluginSections.DeepClone();
        }

        if (aitask.Count > 0)
        {
            JsonObject root = new() { ["AITaskAgent"] = aitask };
            builder.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(root.ToJsonString())));
        }

        return builder.Build();
    }

    /// <summary>
    /// Stand-in for a provider's service during validation: it has the right name, describes itself as the service it stands for
    /// (so the framework holds the provider to the same schema as a run: a <c>claude-code</c> provider needs no BaseUrl) and refuses every call.
    /// </summary>
    private sealed class StubLlmService(string name) : ILlmService
    {
        public string Name { get; } = name;

        public AITaskAgent.LLM.Configuration.LlmProviderDescription Describe() => LlmServiceDescriptions.Describe(Name);

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Validation never calls an LLM.");

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Validation never calls an LLM.");

        public int EstimateTokenCount(string text) => text.Length / 4;

        public int GetMaxContextTokens(string? model = null) => 8192;
    }
}
