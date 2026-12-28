using AITaskAgent.Agents;
using AITaskAgent.ClaudeCode;
using AITaskAgent.Configuration;
using AITaskAgent.CopilotCli;
using AITaskAgent.FileTools;
using AITaskAgent.FileTools.Tools;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.AspNetCore;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.Ollama;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using OpenAILLmService;
using KitsDemo.Agents;
using KitsDemo.Tools;
using GeminiService = GeminiLlmService.GeminiLlmService;

namespace KitsDemo;

/// <summary>Builds the host: the framework, its providers, the llm-config endpoints (kit 1) and the chat endpoint (kit 2).</summary>
public static class KitsDemoApp
{
    /// <summary>Fixed address of the sample.</summary>
    public const string Url = "http://127.0.0.1:5197";

    /// <param name="args">Command line.</param>
    /// <param name="configureBuilder">Hook for tests (e.g. <c>UseTestServer</c>).</param>
    /// <param name="configureServices">Hook for tests (e.g. a fake <see cref="ILlmService"/>).</param>
    /// <param name="dataDir">Folder of <c>llm.json</c> and <c>templates/</c>. Default: configuration <c>KitsDemo:DataDir</c>, else the content root.</param>
    public static WebApplication Build(
        string[] args,
        Action<WebApplicationBuilder>? configureBuilder = null,
        Action<IServiceCollection>? configureServices = null,
        string? dataDir = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        configureBuilder?.Invoke(builder);

        string dir = Path.GetFullPath(dataDir ?? builder.Configuration["KitsDemo:DataDir"] ?? builder.Environment.ContentRootPath);
        string llmFile = Path.Combine(dir, "llm.json");
        string templatesDir = Path.Combine(dir, "templates");
        Directory.CreateDirectory(dir);
        if (!File.Exists(llmFile))
        {
            File.WriteAllText(llmFile, DefaultLlmJson);
        }

        // The framework binds AITaskAgent:LlmProviders from IConfiguration: llm.json is one more source, reloaded when it changes.
        builder.Configuration.AddJsonFile(llmFile, optional: false, reloadOnChange: true);

        // The framework's sliding window drops the oldest messages once the history passes its budget, and with them the
        // files a turn has read. Off here unless the configuration says otherwise: past the model's context the provider
        // answers with an error, which is better than an answer built on part of what was read.
        const string window = "AITaskAgent:Conversation:UseSlidingWindow";
        if (builder.Configuration[window] is null)
        {
            builder.Configuration.AddInMemoryCollection([new(window, "false")]);
        }

        IServiceCollection services = builder.Services;
        services.AddAITaskAgent();

        // Opt-in: with OTEL_EXPORTER_OTLP_ENDPOINT set, traces, metrics and logs go to that OTLP endpoint (see DemoTelemetry).
        if (DemoTelemetry.IsRequested(builder.Configuration))
        {
            DemoTelemetry.Add(services);
        }

        // The providers of the framework. The list of service types the screen offers comes from these registrations (Describe()).
        services.AddClaudeCodeLlmService();
        // In ToolMode InProcess, Claude Code saves a tool result over about 50 000 characters to a file the model cannot open
        // here, so whole files would not reach it: the demo asks for the most Claude Code allows, unless the provider or the
        // profile sets InProcessMaxResultSizeChars or KitsDemo:ClaudeCode:MaxResultSizeChars says otherwise (0: leave it).
        // AddClaudeCodeLlmService puts its ILlmService at the head of the collection; the wrapper takes that place.
        int maxResultChars = builder.Configuration.GetValue<int?>("KitsDemo:ClaudeCode:MaxResultSizeChars") ?? ClaudeCodeSettings.MaxResultSizeCharsCeiling;
        services[0] = ServiceDescriptor.Singleton<ILlmService>(sp => new ClaudeCodeDemoDefaults(sp.GetRequiredService<ClaudeCodeLlmService>(), maxResultChars));
        services.AddCopilotCliLlmService();
        services.AddSingleton<ILlmService, OpenAILlmService>();
        services.AddSingleton<ILlmService, OpenAIResponsesLlmService>();
        services.AddSingleton<ILlmService, AzureOpenAILlmService>();
        services.AddSingleton<ILlmService, AzureOpenAIResponsesLlmService>();
        services.AddSingleton<ILlmService, OpenRouterLlmService>();
        services.AddSingleton<ILlmService, OllamaLlmService>();
        services.AddSingleton<ILlmService, GeminiService>();

        // Kit 1 (server side): the store is llm.json; saving also reloads the configuration, so the next chat turn sees it.
        services.AddSingleton<ILlmEnvironmentStore>(sp => new ReloadingStore(new JsonFileLlmEnvironmentStore(llmFile), (IConfigurationRoot)sp.GetRequiredService<IConfiguration>()));
        services.AddLlmConfigEndpoints(o => o.TemplatesFolder = templatesDir);
        services.AddSingleton<ChatSessions>();

        // Files the models create for the user to download (create_download, /api/files): an in-memory index by session,
        // the files under KitsDemo:Downloads:Directory (relative to the data folder; %TEMP%/KitsDemo/downloads by default),
        // purged once nobody downloaded them for RetentionMinutes.
        services.AddOptions<DownloadOptions>()
            .Bind(builder.Configuration.GetSection(DownloadOptions.Section))
            .PostConfigure(o => o.Directory = DownloadOptions.ResolveDirectory(o.Directory, dir));
        services.AddSingleton(sp => new DownloadStore(sp.GetRequiredService<IOptions<DownloadOptions>>(), sp.GetService<TimeProvider>()));
        services.AddHostedService(sp => new DownloadPurgeService(sp.GetRequiredService<DownloadStore>(), sp.GetService<ILogger<DownloadPurgeService>>(), sp.GetService<TimeProvider>()));

        // The framework's file tools (view_file, write_to_file, grep_search…), confined to one folder of its own
        // (KitsDemo:FileTools:Directory relative to the data folder; App_Data/workspace by default). Never the data folder
        // itself: llm.json and its API keys live there. The root is process-wide (FileToolsConfiguration is static).
        string workspace = Path.GetFullPath(Path.Combine(dir, builder.Configuration["KitsDemo:FileTools:Directory"] is { Length: > 0 } configured ? configured : Path.Combine("App_Data", "workspace")));
        Directory.CreateDirectory(workspace);
        services.AddFileTools(workspace);

        // view_file reads whole files here (reading legacy code in 800-line pieces wastes the model's calls): 0, the default,
        // means no limit of lines per call or of characters per line. Process-wide too.
        FileToolsConfiguration.MaxViewLines = Math.Max(0, builder.Configuration.GetValue<int?>("KitsDemo:FileTools:MaxViewLines") ?? 0);
        FileToolsConfiguration.MaxViewLineChars = Math.Max(0, builder.Configuration.GetValue<int?>("KitsDemo:FileTools:MaxLineChars") ?? 0);
        // grep_search, likewise: its matching lines and the ones around them are not cut.
        FileToolsConfiguration.MaxSearchLineChars = Math.Max(0, builder.Configuration.GetValue<int?>("KitsDemo:FileTools:MaxSearchLineChars") ?? 0);

        // Chat tools: get_current_time, web_fetch, create_download and the file tools always; web_search only with a search engine configured
        // (KitsDemo:Search, see README). web_fetch returns at most KitsDemo:WebFetch:MaxChars characters of a page (12000).
        services.AddSingleton(sp =>
        {
            IConfiguration configuration = sp.GetRequiredService<IConfiguration>();
            WebFetcher fetcher = new(maxChars: configuration.GetValue<int?>("KitsDemo:WebFetch:MaxChars"));
            return new ToolCatalog(SearchProviderFactory.Create(configuration), fetcher, sp.GetRequiredService<DownloadStore>(), sp.GetServices<ITool>().OfType<BaseFileTool>());
        });

        // Agents tab: the coordinator package (its registry of running flows and the agents each conversation creates), the
        // skills (the examples shipped with the demo and the user's own), the library of agents created with /create-agent (a
        // folder of run-time data, KitsDemo:Agents:Creation:LibraryDirectory relative to the data folder), the demo catalog
        // and the sessions that run the flows in the background.
        services.AddAgentCoordination();

        // The Configuration tab's overrides of the built-in skills, catalog agents and commands (App_Data/invocation-overrides.json,
        // KitsDemo:InvocationOverridesFile relative to the data folder), laid over the skills on every read, and its overrides of
        // the instructions of the shipped agents (App_Data/agent-overrides, KitsDemo:Agents:AgentOverridesDirectory).
        string overridesFile = Path.GetFullPath(Path.Combine(dir, builder.Configuration["KitsDemo:InvocationOverridesFile"] ?? Path.Combine("App_Data", "invocation-overrides.json")));
        services.AddSingleton(sp => new InvocationOverrides(overridesFile, sp.GetService<ILogger<InvocationOverrides>>()));
        string agentOverridesDir = Path.GetFullPath(Path.Combine(dir, builder.Configuration["KitsDemo:Agents:AgentOverridesDirectory"] ?? Path.Combine("App_Data", "agent-overrides")));
        services.AddSingleton(sp => new AgentOverrides(agentOverridesDir, sp.GetService<ILogger<AgentOverrides>>()));

        // The skills: those shipped in the output folder (KitsDemo:Agents:SkillsDirectory, "skills", read only) and the user's
        // (KitsDemo:Agents:UserSkillsDirectory relative to the data folder, App_Data/skills), which win on a name. The store
        // reloads them when a SKILL.md changes, so the next flow sees an edit; registered before AddSkills, whose registry is
        // only added when there is none.
        string shippedSkills = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, builder.Configuration["KitsDemo:Agents:SkillsDirectory"] ?? "skills"));
        string userSkills = Path.GetFullPath(Path.Combine(dir, builder.Configuration["KitsDemo:Agents:UserSkillsDirectory"] ?? Path.Combine("App_Data", "skills")));
        services.AddSingleton(sp => new DemoSkillStore(shippedSkills, userSkills, sp.GetService<ILogger<DemoSkillStore>>()));
        services.AddSingleton<ISkillRegistry>(sp => new OverriddenSkillRegistry(sp.GetRequiredService<DemoSkillStore>(), sp.GetRequiredService<InvocationOverrides>()));
        services.AddSkills();
        services.AddAgentLibrary(Path.GetFullPath(Path.Combine(dir, builder.Configuration["KitsDemo:Agents:Creation:LibraryDirectory"] ?? Path.Combine("App_Data", "agent-library"))));

        // The processes of each conversation (the session id is its key), kept beyond each flow so that a later flow reads,
        // hands on (inputs) or presents an earlier result: one JSON per process under App_Data/agent-results, purged once
        // the conversation has been idle as long as a session may be (KitsDemo:Agents:SessionIdleMinutes, 1440 by default).
        int resultIdleMinutes = builder.Configuration.GetValue<int?>("KitsDemo:Agents:SessionIdleMinutes") is { } idleMinutes and > 0 ? idleMinutes : 1440;
        services.AddAgentResultStore(
            Path.GetFullPath(Path.Combine(dir, builder.Configuration["KitsDemo:Agents:ResultsDirectory"] ?? Path.Combine("App_Data", "agent-results"))),
            o => o.ResultRetention = TimeSpan.FromMinutes(resultIdleMinutes));
        services.AddSingleton<IAgentFlowFactory, AgentsDemoCatalog>();
        services.AddSingleton<AgentFlowSessions>();

        configureServices?.Invoke(services);

        WebApplication app = builder.Build();
        app.Services.UseAITaskAgent();

        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapLlmConfigEndpoints();
        app.MapChatEndpoints();
        app.MapAgentFlowEndpoints();
        app.MapInvocationEndpoints();
        app.MapFileEndpoints();
        return app;
    }

    private const string DefaultLlmJson = """
        {
          "AITaskAgent": {
            "LlmProviders": {
              "Providers": { "claude": { "ServiceType": "claude-code" } },
              "Profiles": { "default": { "Provider": "claude", "Model": "haiku" } },
              "DefaultProfile": "default"
            }
          }
        }
        """;

    /// <summary>Writes through to the file store, then reloads the configuration so a profile change is visible at once (no file-watcher delay).</summary>
    private sealed class ReloadingStore(ILlmEnvironmentStore inner, IConfigurationRoot configuration) : ILlmEnvironmentStore
    {
        public Task<System.Text.Json.Nodes.JsonObject?> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);

        public async Task WriteAsync(System.Text.Json.Nodes.JsonObject section, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(section, cancellationToken);
            configuration.Reload();
        }
    }
}
