# YAML Pipeline Demo - Document Processing Pipeline with LLM Reasoning

A 3-step pipeline that demonstrates the YAML engine with OpenRouter integration and **real-time observation of LLM reasoning**. The pipeline classifies documents, extracts information depending on the type, and generates a summary with recommendations.

## Features

- **LLM output observation**: prints the content of every `LlmResponseEvent` (reasoning included, when the model streams it) while the pipeline runs
- **3-step pipeline**: Classification → Extraction → Summary
- **JSON Schemas at run time**: `SchemaRegistry` loads `schemas/*.json` and each step validates its output against its `outputSchema` (NJsonSchema), without generating C# types
- **Real-time events**: a subscription on `IEventChannel`

## Structure

- **Step 1 - Classify**: Detects the document type (INVOICE, REPORT, CONTRACT, OTHER)
- **Step 2 - Extract**: Extracts key fields according to the detected type
- **Step 3 - Summarize**: Generates an executive summary with insights and recommendations

## Requirements

- .NET 10 SDK (`net10.0`)
- OpenRouter API key

## Setup

### 1. Configure the OpenRouter API Key

The `appsettings.json` is already preconfigured with OpenRouter (provider `OpenRouter`, `ServiceType: openai`) and the `default` profile with the model `openai/gpt-oss-120b:free`.

You only need your OpenRouter API key (it is expanded from `${OPENROUTER_API_KEY}`):

```bash
# Windows (cmd)
set OPENROUTER_API_KEY=sk-or-v1-...

# Linux/macOS
export OPENROUTER_API_KEY=sk-or-v1-...
```

To use another model, change `Profiles:default:Model` (or override it in `appsettings.development.json`).

### 2. (Alternative) Use OpenAI Directly

If you prefer to use OpenAI instead of OpenRouter, create `appsettings.development.json` (it is in `.gitignore`); it is loaded whenever it exists, after `appsettings.json`:

```json
{
  "AITaskAgent": {
    "LlmProviders": {
      "Providers": {
        "OpenAI": {
          "ServiceType": "openai",
          "BaseUrl": "https://api.openai.com/v1",
          "ApiKey": "${OPENAI_API_KEY}",
          "Inference": { "JsonSupport": true }
        }
      },
      "Profiles": {
        "default": {
          "Provider": "OpenAI",
          "Model": "gpt-4o"
        }
      },
      "DefaultProfile": "default"
    }
  }
}
```

And set:
```bash
export OPENAI_API_KEY=sk-...
```

### 3. Run

```bash
dotnet run --project Samples/YamlPipelineDemo   # from the repository root
```

`Program.cs` loads `appsettings.development.json` (optional) without checking `DOTNET_ENVIRONMENT`, and then the environment variables.

## Expected Output

`Program.cs` prints four progress lines (in Spanish), then everything the event subscription receives in yellow: the
`Content` of each `LlmResponseEvent` as it streams, and every other event serialized as indented JSON. The
`IsThinking` filter and a `[LLM Thinking - <step>]` header are commented out in `Program.cs`, so reasoning and answer
text are printed alike. At the end it prints the fields of the final step's JSON:

```text
=== YAML Pipeline Engine Demo with LLM Reasoning ===

1. Cargando schemas JSON...
   Schemas cargados: ClassificationOutput, DocumentInput, ExtractionOutput, FacturaInput, FinalOutput, ResumenOutput

2. Construyendo pipeline desde YAML...
   Pipeline 'DocumentProcessingPipeline' construido con 3 step(s)

3. Input creado (JSON, validado contra DocumentInput al ejecutar)

4. Ejecutando pipeline (observando razonamiento en tiempo real)...

(streamed model output and event JSON, in yellow)

=== Pipeline Results ===
HasError: False

[Step 3 - Final Output]
Document Type: INVOICE
Summary: ...
Recommendation: ...
```

The progress lines mean: loading the JSON schemas, building the pipeline from YAML, input created (validated against
`DocumentInput` when the run starts), and running the pipeline. The model's text varies from run to run. Logs go to
`logs/` next to the executable (`YamlFileLoggerProvider`), not to the console.

## Key Files

- `pipelines/main.yaml` - Pipeline definition with 3 steps (YAML v2 format: each step is a map with `id`, `type` and its properties)
- `schemas/*.json` - JSON Schemas for inputs and outputs
- `examples/script-invoice.yaml` - example of a `ScriptStep` (JavaScript, no LLM); the demo does not load it (it only reads `pipelines/`) and it runs as a test in `AITaskAgent.Extensions.Script.Tests`. Full grammar in [YAML pipelines](../../docs/guides/yaml-pipelines.md)
- `prompts/*.md` - System prompts for each step
- `appsettings.json` - OpenRouter and `default` profile configuration
- `appsettings.development.json` - Optional local override (excluded from git, not included in the repo)

## How the Event Observation Works

The program uses the `IEventChannel` event system to capture `LlmResponseEvent` in real time:

1. **Event Subscription**: An asynchronous subscription is created on the event channel
2. **Filtering**: the `IsThinking == true` filter is commented out; the `Content` of every `LlmResponseEvent` is shown, and the remaining events as JSON
3. **Display**: Everything is shown in **yellow**
4. **Execution**: The reasoning is captured **in parallel** while the pipeline runs

Relevant code in [Program.cs](Program.cs#L65-L93):
```csharp
var eventSubscription = eventChannel?.CreateSubscription(capacity: 500);
if (eventSubscription != null)
{
    reasoningTask = Task.Run(async () =>
    {
        await foreach (var evt in eventSubscription.Reader.ReadAllAsync())
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            if (evt is LlmResponseEvent res)
            {
                Console.Write(res.Content);
            }
            else
            {
                Console.WriteLine(JsonConvert.SerializeObject(evt, Formatting.Indented));
            }
            Console.ResetColor();
        }
    });
}
```

## Technical Notes

- Prompts are rendered with `PromptTemplateResolver`, whose model is `{ Input, Context }`: `{{input.<field>}}` accesses the step's input (the output of the previous step) and `{{context.<key>}}` the pipeline's metadata. There is no access by name to the results of other steps: each step receives the output of the previous one as its input.
- `systemPrompt: classifier` names the template `prompts/classifier.md` (loaded by `FileTemplateProvider`).
- The pipeline input is JSON (`JObject`): it is validated against the `inputSchema` of the first step before anything runs; the output of each step with `outputSchema` is JSON validated against it (if it does not comply, it is retried with the errors as feedback).
- The schemas have `"additionalProperties": false`, as the types that were generated before did: providers with strict JSON Schema require it.
- `YamlPipelineFactory.CreateFromFolderAsync` validates the document and the step graph (DAG) when it builds the pipeline; the steps then run in order.
- `Program.cs` publishes the static `PipelineContextFactory` with `sp.GetRequiredService<PipelineContextFactory>()` instead of calling `UseAITaskAgent()`. That works here because the pipeline uses no tools; with tools, call `UseAITaskAgent()` so they reach `AvailableTools` (see [Starting a New Project](../../docs/getting-started/new-project.md#4-two-calls-you-cannot-skip)).
- The event system is **asynchronous** and does not block the execution of the pipeline
