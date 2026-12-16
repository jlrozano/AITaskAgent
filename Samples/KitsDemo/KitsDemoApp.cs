using AITaskAgent.ClaudeCode;
using AITaskAgent.Configuration;
using AITaskAgent.CopilotCli;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.AspNetCore;
using AITaskAgent.Ollama;
using Microsoft.Extensions.Configuration;
using OpenAILLmService;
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

        IServiceCollection services = builder.Services;
        services.AddAITaskAgent();

        // The providers of the framework. The list of service types the screen offers comes from these registrations (Describe()).
        services.AddClaudeCodeLlmService();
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

        // Chat tools: get_current_time and web_fetch always; web_search only with a search engine configured (KitsDemo:Search, see README).
        services.AddSingleton(sp => new ToolCatalog(SearchProviderFactory.Create(sp.GetRequiredService<IConfiguration>())));

        configureServices?.Invoke(services);

        WebApplication app = builder.Build();
        app.Services.UseAITaskAgent();

        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapLlmConfigEndpoints();
        app.MapChatEndpoints();
        return app;
    }

    private const string DefaultLlmJson = """
        {
          "AITaskAgent": {
            "LlmProviders": {
              "Providers": { "claude": { "ServiceType": "claude-code" } },
              "Roles": { "default": { "Provider": "claude", "Model": "haiku" } },
              "DefaultRole": "default"
            }
          }
        }
        """;

    /// <summary>Writes through to the file store, then reloads the configuration so a role change is visible at once (no file-watcher delay).</summary>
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
