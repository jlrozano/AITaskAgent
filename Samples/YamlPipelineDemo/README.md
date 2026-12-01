# YAML Pipeline Demo - Document Processing Pipeline with LLM Reasoning

A 3-step pipeline that demonstrates the YAML engine with OpenRouter integration and **real-time observation of LLM reasoning**. The pipeline classifies documents, extracts information depending on the type, and generates a summary with recommendations.

## Features

- ✨ **LLM Reasoning Observation**: Captures and shows the LLM's internal thinking in real time
- 🔄 **3-Step Pipeline**: Classification → Extraction → Summary
- 📊 **JSON Schemas at run time**: `SchemaRegistry` loads `schemas/*.json` and each step validates its output against its `outputSchema` (NJsonSchema), without generating C# types
- 🎯 **Real-Time Events**: Observability system with `IEventChannel`

## Structure

- **Step 1 - Classify**: Detects the document type (INVOICE, REPORT, CONTRACT, OTHER)
- **Step 2 - Extract**: Extracts key fields according to the detected type
- **Step 3 - Summarize**: Generates an executive summary with insights and recommendations

## Requirements

- .NET 10 SDK (`net10.0`)
- OpenRouter API key

## Setup

### 1. Configure the OpenRouter API Key

The `appsettings.json` is already preconfigured with OpenRouter (provider `OpenRouter`, `ServiceType: openai`) and the `default` role with the model `openai/gpt-oss-120b:free`.

You only need your OpenRouter API key (it is expanded from `${OPENROUTER_API_KEY}`):

```bash
# Windows
set OPENROUTER_API_KEY=sk-or-v1-...

# Linux/macOS
export OPENROUTER_API_KEY=sk-or-v1-...
```

To use another model, change `Roles:default:Model` (or override it in `appsettings.development.json`).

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
      "Roles": {
        "default": {
          "Provider": "OpenAI",
          "Model": "gpt-4o"
        }
      },
      "DefaultRole": "default"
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
dotnet run
```

`Program.cs` loads `appsettings.development.json` (optional) without checking `DOTNET_ENVIRONMENT`, and then the environment variables.

## Expected Output

During execution you will see in yellow the **content of each `LlmResponseEvent`** (including the reasoning, if the model emits it) and the remaining events serialized as JSON. The `IsThinking` filter and the header `[💭 LLM Thinking - ...]` are commented out in `Program.cs`, as is the printing of the results of steps 1 and 2; the output below is illustrative:

```
=== YAML Pipeline Engine Demo with LLM Reasoning ===

1. Cargando schemas JSON...
   Schemas cargados: ClassificationOutput, DocumentInput, ExtractionOutput, FacturaInput, FinalOutput, ResumenOutput

2. Construyendo pipeline desde YAML...
   Pipeline 'DocumentProcessingPipeline' construido con 3 step(s)

3. Input creado (JSON, validado contra DocumentInput al ejecutar)

4. Ejecutando pipeline (observando razonamiento en tiempo real)...

[💭 LLM Thinking - step_1_classify]
Let me analyze this document content to determine its type.
This appears to be an invoice because:
1. It mentions "Invoice from [company]"
2. It specifies an amount in dollars ($1500.00)
3. It has a date (March 1, 2026)
4. It describes services rendered

The document type should be INVOICE with high confidence.

[💭 LLM Thinking - step_2_extract]
Now I need to extract key fields for an INVOICE:
- Vendor/Company: Acme Corporation
- Amount: $1500.00
- Date: March 1, 2026
- Description: Consulting services

...


=== Pipeline Results ===
HasError: False

[Step 1 - Classification]
Type: INVOICE, Confidence: 0.95

[Step 2 - Extraction]
Key Fields: {"vendor":"Acme Corporation","amount":"$1500.00","date":"March 1, 2026",...}

[Step 3 - Final Output]
Document Type: INVOICE
Summary: Invoice from Acme Corporation for $1500.00 of consulting services in March 2026...
Recommendation: Process payment and file in Q1 2026 expenses
```

## Key Files

- `pipelines/main.yaml` - Pipeline definition with 3 steps (YAML v2 format: each step is a map with `id`, `type` and its properties)
- `schemas/*.json` - JSON Schemas for inputs and outputs
- `examples/script-invoice.yaml` - example of a `ScriptStep` (JavaScript, no LLM); the demo does not load it (it only reads `pipelines/`) and it runs as a test in `AITaskAgent.Extensions.Script.Tests`. Full grammar in `docs/guides/yaml-pipelines.md`
- `prompts/*.md` - System prompts for each step
- `appsettings.json` - OpenRouter and `default` role configuration
- `appsettings.development.json` - Optional local override (excluded from git, not included in the repo)

## How the Reasoning Observation Works

The program uses the `IEventChannel` event system to capture `LlmResponseEvent` in real time:

1. **Event Subscription**: An asynchronous subscription is created on the event channel
2. **Filtering**: the `IsThinking == true` filter is commented out; the `Content` of every `LlmResponseEvent` is shown, and the remaining events as JSON
3. **Display**: Everything is shown in **yellow**
4. **Execution**: The reasoning is captured **in parallel** while the pipeline runs

Relevant code in [Program.cs](Program.cs#L66-L88):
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
- Each step runs sequentially with dependency validation (DAG)
- The event system is **asynchronous** and does not block the execution of the pipeline
