using YamlPipelineDemo.Logging;
using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using AITaskAgent.Support.Template;
using AITaskAgent.YAML.Configuration;
using AITaskAgent.YAML.Execution;
using AITaskAgent.YAML.Schemas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenAILLmService;

var baseDir = AppContext.BaseDirectory;

// ── Configuration ──────────────────────────────────────────────────────────────
var isDevelopment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") == "Development"
    || Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") == "Development";

var configBuilder = new ConfigurationBuilder()
    .AddJsonFile(Path.Combine(baseDir, "appsettings.json"), optional: false);

//if (isDevelopment)
//{
configBuilder.AddJsonFile(Path.Combine(baseDir, "appsettings.development.json"), optional: true);
//}

configBuilder.AddEnvironmentVariables();
var config = configBuilder.Build();

// ── Services ───────────────────────────────────────────────────────────────────
var services = new ServiceCollection();

// Make IConfiguration available for AddAITaskAgent's Options infrastructure
services.AddSingleton<IConfiguration>(config);

var logsDir = Path.Combine(baseDir, "logs");
services.AddLogging(b => b
    //.AddConsole()
    .AddProvider(new YamlFileLoggerProvider(logsDir, LogLevel.Trace))
    .SetMinimumLevel(LogLevel.Trace));

// OpenAI-compatible LLM service (handles OpenRouter, OpenAI, Azure, etc.)
services.AddSingleton<ILlmService, OpenAILlmService>();

// Register all framework services (Pipeline, LlmProviderResolver, EventChannel, etc.)
services.AddAITaskAgent();

// Template provider: a prompt that names a template (e.g. "classifier") loads prompts/classifier.md
services.AddSingleton<ITemplateProvider>(
    new FileTemplateProvider(Path.Combine(baseDir, "prompts")));

// YAML pipeline engine (SchemaRegistry + YamlPipelineFactory)
services.AddAITaskAgentYaml();

var sp = services.BuildServiceProvider();
sp.GetRequiredService<PipelineContextFactory>(); // Force static constructor to set up PipelineContext defaults
Console.WriteLine("=== YAML Pipeline Engine Demo with LLM Reasoning ===\n");

// ── Event Subscriber for LLM Reasoning ──────────────────────────────────────────
var eventChannel = sp.GetService<IEventChannel>();
var eventSubscription = eventChannel?.CreateSubscription(capacity: 500);

// Task that consumes and displays reasoning events in parallel with pipeline execution
var reasoningTask = Task.CompletedTask;
if (eventSubscription != null)
{
    reasoningTask = Task.Run(async () =>
    {
        await foreach (var evt in eventSubscription.Reader.ReadAllAsync())
        {
            //  if (evt is LlmResponseEvent llmEvent && llmEvent.IsThinking)
            // {
            Console.ForegroundColor = ConsoleColor.Yellow;
            //Console.WriteLine($"\n[💭 LLM Thinking - {llmEvent.StepName}]");
            if (evt is LlmResponseEvent res)
            {
                Console.Write(res.Content);
            }
            else
            {
                Console.WriteLine(JsonConvert.SerializeObject(evt, Formatting.Indented));
            }
            Console.ResetColor();
            //}
        }
    });
}

// ── 1. Load JSON schemas (validated at run time, nothing is compiled) ─────────
Console.WriteLine("1. Cargando schemas JSON...");
var schemas = sp.GetRequiredService<SchemaRegistry>();
await schemas.LoadFromFolderAsync(Path.Combine(baseDir, "schemas"));
Console.WriteLine($"   Schemas cargados: {string.Join(", ", schemas.Names)}");

// ── 2. Build pipeline from YAML (validation + DAG + step wiring) ───────────────
Console.WriteLine("\n2. Construyendo pipeline desde YAML...");
var factory = sp.GetRequiredService<YamlPipelineFactory>();
var pipeline = await factory.CreateFromFolderAsync(Path.Combine(baseDir, "pipelines"));
Console.WriteLine($"   Pipeline '{pipeline.Name}' construido con {pipeline.Steps.Count} step(s)");

// ── 3. Input: plain JSON, validated against the first step's inputSchema (DocumentInput) ──
var input = JObject.Parse("""
    {
      "content": "Invoice from Acme Corporation dated March 1, 2026 for consulting services. Amount: $1500.00. Services rendered in March 2026 for business transformation consulting.",
      "source": "email_attachment"
    }
    """);
Console.WriteLine("\n3. Input creado (JSON, validado contra DocumentInput al ejecutar)");

// ── 4. Execute pipeline ────────────────────────────────────────────────────────
Console.WriteLine("\n4. Ejecutando pipeline (observando razonamiento en tiempo real)...\n");

var result = await pipeline.ExecuteAsync(input);

// ── 5. Wait for events to be processed and clean up ──────────────────────────────
await Task.Delay(500); // Allow queued events to process
if (eventSubscription != null)
{
    await eventSubscription.DisposeAsync();
}

// ── 6. Print result ────────────────────────────────────────────────────────────
Console.WriteLine("\n\n=== Pipeline Results ===");
Console.WriteLine($"HasError: {result.HasError}");

if (result.HasError)
{
    Console.WriteLine($"Error: {result.Error?.Message}");
}
else
{
    // Final result is the JSON of step_3_summarize, already validated against FinalOutput.
    var finalData = result.Value as JToken;
    var summary = finalData?["summary"];
    var documentType = finalData?["document_type"];
    var recommendation = finalData?["recommendation"];

    Console.WriteLine("\n[Step 3 - Final Output]");
    Console.WriteLine($"Document Type: {documentType}");
    Console.WriteLine($"Summary: {summary}");
    Console.WriteLine($"Recommendation: {recommendation}");
}
