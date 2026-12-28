# Custom LLM Providers

## Overview

A provider is an implementation of `ILlmService`. It is a **protocol adapter**: it turns an
`LlmRequest` into an HTTP call and the answer back into an `LlmResult`. It holds no configuration
of its own — connection details arrive on every request — and it does not price the call.

Five projects ship with the repository, with these `ILlmService.Name` values (the `ServiceType` of a provider):

- [`OpenAILlmService`](../../OpenAILLmService/OpenAILlmService.cs) (`openai`) — raw HTTP against any
  OpenAI-compatible chat-completions endpoint (OpenAI, OpenRouter, Groq, NVIDIA, LM Studio). The same project has the variants
  `AzureOpenAILlmService` (`azure-openai`), `OpenRouterLlmService` (`openrouter`) and the Responses API ones,
  `OpenAIResponsesLlmService` (`openai-responses`) and `AzureOpenAIResponsesLlmService` (`azure-openai-responses`), which inherit
  its transport and only replace the wire format.
- [`OllamaLlmService`](../../OllamaLlmService/OllamaLlmService.cs) (`ollama`) — Ollama's own API.
- [`GeminiLlmService`](../../GeminiLlmService/GeminiLlmService.cs) (`gemini`) — the Google GenAI SDK, with
  rate limiting, retry policy, file and cache managers.
- `ClaudeCodeLlmService` (`claude-code`) — runs the Claude Code CLI as a program instead of calling an
  HTTP API, so its `BaseUrl` is optional and is the path of the executable, not a URL (default `claude`, looked up in PATH).
- `CopilotCliLlmService` (`copilot-cli`) — runs the GitHub Copilot CLI as a program; its required `BaseUrl` is the
  absolute path of the native `copilot` executable.

Each has a README with its configuration: [OpenAI-compatible](../../OpenAILLmService/README.md),
[Ollama](../../OllamaLlmService/README.md), [Gemini](../../GeminiLlmService/README.md),
[claude-code](../../ClaudeCodeLlmService/README.md), [copilot-cli](../../CopilotCliLlmService/README.md).

They are the best reference material.

## ILlmService Interface

```csharp
public interface ILlmService
{
    string Name { get; }

    Task<LlmResult> InvokeAsync(
        LlmRequest request,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(
        LlmRequest request,
        CancellationToken cancellationToken = default);

    int EstimateTokenCount(string text);

    int GetMaxContextTokens(string? model = null);

    // Default interface members: an implementation that does not override them still compiles.
    LlmProviderDescription Describe() => LlmProviderDescription.Generic;

    Task<LlmModelList> ListModelsAsync(
        LlmModelListRequest request,
        CancellationToken cancellationToken = default)
        => Task.FromException<LlmModelList>(LlmModelListHttp.NotSupported(Name));
}
```

### `Describe` and `ListModelsAsync`: the provider describes itself

Both are default interface members, so they must be called **through the interface**. `Describe()` returns the JSON Schema of the properties a
provider of your service takes (`LlmProviderSchema`: a flat schema whose property names are the configuration keys, with `x-path`, `x-scope`, `x-secret`, `x-reasoning`, `required`, `default`
and `additionalProperties: false` when you ignore options you do not list), plus `CanListModels` and `AllowsCustomModel`. The default is the generic description (`BaseUrl`
required, `ApiKey` an optional secret, no listing). The binder (`LlmProviderSchemaBinder`) checks the required properties against your schema and fills the provider-level
defaults (`BaseUrl`, `ApiKey`, `ApiVersion`) into the bound `LlmProvider`, so a service that needs no URL (a program) or has its own default endpoint can say so; the error is
`LLM provider '<name>' has no <x-path> configured.` `ListModelsAsync` throws `LlmModelListException` (`models_not_supported`) by default; override it together with
`CanListModels: true`, and build the HTTP calls with `LlmModelListHttp` (no redirects, 15 s, 8 MB, at most 5 pages and 5000 models, only the status on an error, never the key).
Only fill the prices of `LlmModelInfo` when the provider's API returns them. The details and what each bundled service declares are in
[Configuration](../guides/configuration.md#what-each-service-declares).

### `Name` is load-bearing

`Name` is how configuration finds the service. When binding `AITaskAgent:LlmProviders`, each
provider's `ServiceType` (defaulting to the provider key when absent) is matched case-insensitively
against the `Name` of every registered `ILlmService`. An exact match wins. Otherwise a substring match
is accepted only when it names exactly one service, and a warning asks you to use the exact name; a
substring that matches several services (`azure` with `azure-openai` and `azure-openai-responses`
registered) is an error. No match means the binder throws rather than silently sending the prompt to
another vendor. The binding runs the first time `LlmEnvironment` is resolved (`IOptions<LlmEnvironment>.Value` or an `ILlmAgentResolver`),
not in `UseAITaskAgent`; resolve it right after building the provider, or run `ILlmEnvironmentValidator`, to see the error at
startup.

<!-- snippet: signatures -->
```csharp
public class OpenAILlmService : ILlmService, IDisposable
{
    public virtual string Name => "openai";
    // ...
}
```

```json
{
  "Providers": {
    "OpenRouter": { "ServiceType": "openrouter", "BaseUrl": "https://openrouter.ai/api/v1/", "ApiKey": "${OPENROUTER_API_KEY}" },
    "Gemini":     { "ServiceType": "gemini", "BaseUrl": "https://generativelanguage.googleapis.com/", "ApiKey": "${GEMINI_API_KEY}", "ApiVersion": "v1beta" }
  }
}
```

### Cost is not your job

`LlmResult.CostUsd` has an assembly-internal setter. A service normally reports token counts and does not price them, because it
never sees the model catalogue. `LlmResult.Success(...)` does accept a `costUsd`, but `BaseLlmStep` only prices the call when the
result carries none (`result.CostUsd is null`), so leaving it out is the usual path:

<!-- snippet: skip excerpt of a private helper of BaseLlmStep; CostUsd has an internal setter, so it cannot compile from user code -->
```csharp
// private helper in BaseLlmStep: priced by the model the service reports, then by the requested one
result.CostUsd = PriceOf(provider, result.Model, model, result.PromptTokens, result.CompletionTokens, result.CachedPromptTokens);
```

`LlmProvider.CalculateCost` reads `InputPricePerMillion` / `OutputPricePerMillion` (and
`CachedInputPricePerMillion` for cached prompt tokens) from the provider's `Models` list. Report
`PromptTokens`, `CompletionTokens` and, if the vendor gives it, `CachedPromptTokens` accurately and
pricing takes care of itself.

### Errors are results, not exceptions

`LlmResult` implements the Result pattern. Return `LlmResult.Failure(exception, isRetriable)`
instead of throwing, so the step's retry and fallback machinery can decide what to do:

<!-- snippet: context
HttpResponseMessage httpResponse = null!;
string rawJson = "";
bool IsRetriable(int status) => status is 429 or 500 or 502 or 503 or 504;
LlmResult ParseSuccess(string json) => throw new NotImplementedException();
-->
```csharp
if (!httpResponse.IsSuccessStatusCode)
{
    var statusCode = (int)httpResponse.StatusCode;
    // Pass the status: the circuit breaker reads it to keep client errors (400, 401...) out of its count.
    var ex = new HttpRequestException($"HTTP {statusCode}: {rawJson}", null, httpResponse.StatusCode);
    return LlmResult.Failure(ex, IsRetriable(statusCode));   // 429, 500, 502, 503, 504
}

return ParseSuccess(rawJson);
```

## Reading the request

Everything the call needs is on `LlmRequest`, which itself derives from `LlmInferenceSettings`:

```text
request.Model            // string, required
request.BaseUrl          // from LlmProvider
request.ApiKey
request.ApiVersion
request.SystemPrompt
request.Conversation     // ConversationContext
request.Tools            // IList<ToolDefinition>?
request.ResponseFormat
request.Temperature, request.MaxTokens, request.TopP, request.Stop, request.UseStreaming
request.Options          // JObject: everything vendor-specific
```

Vendor-specific parameters are read from `Options` with `GetOption<T>` (case-insensitive). It reads top-level keys only: a
value nested in an object of `Options` (Gemini's `ThinkingConfig.ThinkingBudget`) is not found by its own name; read the
object (`GetOption<JObject>("ThinkingConfig")`) and then its property.

<!-- snippet: context
LlmRequest request = null!;
-->
```csharp
var topK           = request.GetOption<int?>("TopK");
var enableThinking = request.GetOption<bool?>("EnableThinking");
var budget         = request.GetOption<int?>("ThinkingBudget");
```

`OpenAILlmService` takes the simpler route for an OpenAI-compatible body: it copies every property
of `Options` straight into the JSON payload, except the framework's own keys. `Options` also holds the
typed facade properties (`Temperature`, `MaxTokens`, `UseStreaming`, `JsonSupport`, ...), which the
service has already translated, and its own settings (`MaxConcurrentRequests`, the retry keys); some
endpoints reject unknown fields with a 400, so those must not be forwarded raw.

<!-- snippet: context
using Newtonsoft.Json.Linq;
LlmRequest request = null!;
HashSet<string> FrameworkFacadeOptionKeys = [];
JObject body = new();
-->
```csharp
foreach (var prop in request.Options.Properties())
    if (!FrameworkFacadeOptionKeys.Contains(prop.Name))   // your own set of keys you translate yourself
        body[prop.Name] = prop.Value.DeepClone();
```

## Basic implementation

<!-- snippet: name custom-service -->
<!-- snippet: context
using System.Runtime.CompilerServices;

// The other half of the partial class below, and the DTOs of the vendor's API.
public sealed partial class CustomLlmService
{
    private HttpClient GetOrCreateClient(string? baseUrl, string? apiKey) => new();

    private IAsyncEnumerable<SseDelta> ReadServerSentEventsAsync(LlmRequest request, CancellationToken cancellationToken) =>
        throw new NotImplementedException();

    private int? totalTokens, promptTokens, completionTokens;
}

public sealed record SseDelta(string Text, bool IsReasoning, int Index);

public sealed class ApiResponse
{
    public List<ApiChoice> Choices { get; set; } = [];
    public ApiUsage? Usage { get; set; }
    public string? Model { get; set; }
}

public sealed class ApiChoice
{
    public int Index { get; set; }
    public string? FinishReason { get; set; }
    public ApiMessage Message { get; set; } = new();
}

public sealed class ApiMessage
{
    public string? Content { get; set; }
    public string? Reasoning { get; set; }
    public List<ApiToolCall>? ToolCalls { get; set; }
}

public sealed class ApiToolCall
{
    public string Id { get; set; } = "";
    public ApiFunction Function { get; set; } = new();
}

public sealed class ApiFunction
{
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
}

public sealed class ApiUsage
{
    public int? TotalTokens { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
}
-->
```csharp
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;

// Sketch: GetOrCreateClient, ApiResponse, ReadServerSentEventsAsync and the streamed token counters
// stand for your own HTTP client cache, response DTOs and SSE reader (the other half of this partial class).

public sealed partial class CustomLlmService(ILogger<CustomLlmService> logger) : ILlmService
{
    public string Name => "custom";

    public async Task<LlmResult> InvokeAsync(
        LlmRequest request,
        CancellationToken cancellationToken = default)
    {
        var client = GetOrCreateClient(request.BaseUrl, request.ApiKey);

        var messages = request.Conversation.GetMessagesForRequest(
            maxTokens: request.SlidingWindowMaxTokens,
            useSlidingWindow: request.UseSlidingWindow);

        var payload = new
        {
            model       = request.Model,
            system      = request.SystemPrompt,
            messages    = messages.Select(m => new { role = m.Role, content = m.Content }),
            temperature = request.Temperature,
            max_tokens  = request.MaxTokens
        };

        HttpResponseMessage httpResponse;
        string rawJson;
        try
        {
            httpResponse = await client.PostAsJsonAsync("/v1/chat", payload, cancellationToken);
            rawJson = await httpResponse.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not TaskCanceledException)
        {
            logger.LogError(ex, "HTTP request failed");
            return LlmResult.Failure(ex, isRetriable: true);
        }

        if (!httpResponse.IsSuccessStatusCode)
        {
            var status = (int)httpResponse.StatusCode;
            return LlmResult.Failure(
                new HttpRequestException($"HTTP {status}: {rawJson}", null, httpResponse.StatusCode),
                isRetriable: status is 429 or 500 or 502 or 503 or 504);
        }

        var api = JsonConvert.DeserializeObject<ApiResponse>(rawJson)!;

        // One LlmResponse per candidate; usage belongs to the call as a whole.
        var candidates = api.Choices.Select(c =>
        {
            var (finishReason, rawFinishReason) = FinishReasonExtensions.Parse(c.FinishReason);
            return new LlmResponse
            {
                Index           = c.Index,
                Content         = c.Message.Content ?? string.Empty,
                Reasoning       = c.Message.Reasoning,
                FinishReason    = finishReason,
                RawFinishReason = rawFinishReason,
                ToolCalls       = c.Message.ToolCalls?.Select(tc => new ToolCall
                {
                    Id        = tc.Id,
                    Name      = tc.Function.Name,
                    Arguments = tc.Function.Arguments
                }).ToList()
            };
        }).ToList();

        return LlmResult.Success(
            candidates,
            tokensUsed:       api.Usage?.TotalTokens,
            promptTokens:     api.Usage?.PromptTokens,
            completionTokens: api.Usage?.CompletionTokens,
            model:            api.Model ?? request.Model,
            nativeResponse:   api);
    }

    public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var delta in ReadServerSentEventsAsync(request, cancellationToken))
        {
            yield return new LlmStreamChunk
            {
                Delta       = delta.Text,
                IsThinking  = delta.IsReasoning,
                IsComplete  = false,
                ChoiceIndex = delta.Index
            };
        }

        // Final chunk carries the usage; without it TokensUsed stays at zero.
        yield return new LlmStreamChunk
        {
            Delta            = string.Empty,
            IsComplete       = true,
            FinishReason     = FinishReason.Stop,
            TokensUsed       = totalTokens,
            PromptTokens     = promptTokens,
            CompletionTokens = completionTokens
        };
    }

    public int EstimateTokenCount(string text) => (int)Math.Ceiling(text.Length / 4.0);

    public int GetMaxContextTokens(string? model = null) => 128_000;
}
```

The shipped services estimate tokens as `ceil(length / 4)`. `GeminiLlmService` additionally exposes
`CountTokensExactAsync` for when an exact number matters.

## Streaming

`InvokeStreamingAsync` yields `LlmStreamChunk`. Points that bite in practice:

- `Delta` is the increment, never the accumulated text.
- Set `IsThinking` for reasoning traces so the consumer can render them separately.
- Token counts only arrive on the final chunk. On OpenAI-compatible endpoints you have to ask for
  them: `body["stream_options"] = new JObject { ["include_usage"] = true }`. Without it,
  `total_tokens` never arrives.
- Use `ToolCallUpdates` (`IReadOnlyList<ToolCallUpdate>`) for incremental tool-call fragments and
  `ChoiceIndex` to keep multiple candidates apart.

## Tool calls

Tools reach the service as `IList<ToolDefinition>`, with the schema already serialized as a JSON
string:

```csharp
public sealed record ToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string ParametersJsonSchema { get; init; }
    public NativeObject? Native { get; init; }
}
```

Translate them into the vendor's shape, and translate the model's answer back into `ToolCall`
(`Id`, `Name`, `Arguments` as a JSON string). Models served on open-weight endpoints often emit tool
calls as text rather than structured fields; `OpenAILlmService` handles that with a normalization
plugin chain rather than in the transport code — see
[Open-weight models](../guides/open-weight-models.md).

## Attachments

User messages can carry images and PDFs in `Message.Attachments` (`MessageAttachment`: `Kind`,
`MediaType`, `DataBase64`, `Name`). A service converts the attachments it supports into the vendor's
format (`DataUrl` and `Data` give the content as a data URL or as bytes) and, for one it cannot send,
returns `LlmResult.Failure(new NotSupportedException(...), isRetriable: false)`: retrying an unsupported
request changes nothing. `InvokeStreamingAsync` has no result to return, so there the exception is thrown. Not every shipped
service refuses: `copilot-cli` sends text only, logs a warning and drops the attachments. Keep the base64 out of your logs (`MessageAttachment.ToString()` already omits
it; a logged request body does not). See [Attachments](../guides/attachments.md) for what the shipped
services do.

## What the step does for you

Tag handling, the tool loop, JSON schema injection and cost are the step's job, not the service's;
the step also sets the sliding-window values on the request, which the service applies with
`Conversation.GetMessagesForRequest`. A service receives tools as definitions and returns tool calls; it never runs
them. It returns the raw text, and the step scans it for action tags (see
[Tag Handlers](../guides/tag-handlers.md)).

## Registration

Register every implementation as `ILlmService`. Multiple registrations are expected: the
configuration binder picks per provider by `Name`.

<!-- snippet: with custom-service -->
<!-- snippet: context
IServiceCollection services = new ServiceCollection();
-->
```csharp
// A bare ServiceCollection has neither configuration nor logging; a host builder registers both.
services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddJsonFile("appsettings.json").Build());
services.AddLogging();

services.AddSingleton<ILlmService, GeminiLlmService.GeminiLlmService>();
services.AddSingleton<ILlmService, OpenAILLmService.OpenAILlmService>();
services.AddSingleton<ILlmService, CustomLlmService>();

services.AddAITaskAgent();

var provider = services.BuildServiceProvider();
provider.UseAITaskAgent();
```

There is no keyed registration and no `ILlmServiceFactory`: selection happens through
`LlmProvider.ServiceType` in configuration.

## Provider configuration

```json
{
  "AITaskAgent": {
    "LlmProviders": {
      "DefaultProfile": "default",
      "Providers": {
        "MyGateway": {
          "ServiceType": "custom",
          "BaseUrl": "https://my-api.com/v1/",
          "ApiKey": "${MY_API_KEY}",
          "Models": [
            {
              "Name": "my-model-large",
              "InputPricePerMillion": 3.0,
              "OutputPricePerMillion": 15.0
            }
          ]
        }
      },
      "Profiles": {
        "default": {
          "Provider": "MyGateway",
          "Model": "my-model-large",
          "Inference": {
            "Temperature": 0.7,
            "UseStreaming": true,
            "Options": { "my_vendor_flag": true }
          }
        }
      }
    }
  }
}
```

An entry of `Models` is read for its name and prices only (cost and the validator's model check); inference settings go in the
profile's or the provider's `Inference`.

Binding fails — deliberately, and loudly, the first time `LlmEnvironment` is resolved (see above) — when `ServiceType` matches no registered
service, when a property the service's schema requires is missing (`BaseUrl` for a service that does not default it), when a profile names no provider or an unknown one, when a profile omits
`Model`, or when `DefaultProfile` is not among the configured profiles (checked only when at least one profile is configured).

## See also

- [LLM Steps](../guides/llm-steps.md)
- [Attachments](../guides/attachments.md)
- [Open Weight Models](../guides/open-weight-models.md)
- Provider READMEs: [OpenAI-compatible](../../OpenAILLmService/README.md), [Ollama](../../OllamaLlmService/README.md), [Gemini](../../GeminiLlmService/README.md), [claude-code](../../ClaudeCodeLlmService/README.md), [copilot-cli](../../CopilotCliLlmService/README.md)
