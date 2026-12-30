# OpenAILLmService for AITaskAgent

OpenAILLmService contains the AITaskAgent provider services for OpenAI and for every API that speaks
the OpenAI protocol. The services call the HTTP API directly, without an OpenAI SDK. Five services
share one transport, which provides the cached HTTP clients, retries, a concurrency gate per base URL and model,
timeouts and key-safe logging. They differ in the wire format and in how they address and authenticate.

| Service class (namespace `OpenAILLmService`) | `Name` (`ServiceType`) | API |
|-----------------------------------------------|------------------------|-----|
| `OpenAILlmService` | `openai` | Chat completions: OpenAI and any compatible server (Groq, NVIDIA, LM Studio, vLLM, the `/v1` endpoint of Ollama...) |
| `AzureOpenAILlmService` | `azure-openai` | Azure OpenAI chat completions |
| `OpenRouterLlmService` | `openrouter` | OpenRouter (chat completions plus OpenRouter's attribution headers) |
| `OpenAIResponsesLlmService` | `openai-responses` | OpenAI Responses API (`POST {BaseUrl}/responses`) |
| `AzureOpenAIResponsesLlmService` | `azure-openai-responses` | Azure OpenAI Responses API |

## Features

- **Chat completions and Responses API**, streaming and non-streaming, with tool calling and structured
  output. Chat completions also returns several candidates when the request asks for them (`n`).
- **Reasoning.** Chat completions reads the `reasoning_content` / `reasoning` field of the message
  when the server sends one, and extracts `<think>…</think>` blocks written inline in the content
  (models served without a reasoning parser). The Responses API sends `reasoning.effort`,
  `reasoning.summary` and `text.verbosity`, and returns the reasoning summary as the response's
  `Reasoning`.
- **Open-weight tool calls** (chat completions only). When a response has no native tool calls but its text
  contains calls of the request's tools (XML-like or JSON notations), they are converted into tool calls. See
  [Open Weight Models](../docs/guides/open-weight-models.md).
- **Resilience.** Transient failures of non-streaming calls (HTTP 429, 500, 502, 503, 504, timeouts,
  network errors) are retried inside the service. A 429 or 503 also pauses every other call to the same endpoint and model (see
  [Concurrency and throttling](#concurrency-and-throttling)).
- **Attachments.** Images on every service; PDF only on the Responses services. See
  [Attachments](../docs/guides/attachments.md).
- **Model listing** with `GET {BaseUrl}/models` (OpenRouter also returns context window and prices); the Azure
  services list the resource's deployments, priced from the public Azure retail prices.

## Registration

Register every service you configure a provider for, before building the service provider:

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddAITaskAgent();
services.AddSingleton<ILlmService, OpenAILLmService.OpenAILlmService>();
services.AddSingleton<ILlmService, OpenAILLmService.OpenAIResponsesLlmService>();   // used by "Responses" below
services.AddSingleton<ILlmService, OpenAILLmService.AzureOpenAILlmService>();       // used by "Azure" below
```

Each constructor takes an `ILogger<T>` and an optional `AITaskAgent.Resilience.RetryPolicy` with the
service's default attempts and delays (only `MaxAttempts`, `InitialDelay` and `MaxDelay` are read).
Without one, the defaults below apply.

A provider entry is bound to a service by `ServiceType` (or by the provider's key when `ServiceType` is
omitted), compared with the service's `Name`. An exact name wins; a partial name is accepted only when
it matches a single registered service (with a warning), and is a binding error (raised the first time the
configuration is resolved, not at startup) when it matches several (`azure`
matches both `azure-openai` and `azure-openai-responses`). Use the exact name.

## Configuration

```json
{
  "AITaskAgent": {
    "LlmProviders": {
      "Providers": {
        "OpenAI": {
          "ServiceType": "openai",
          "BaseUrl": "https://api.openai.com/v1",
          "ApiKey": "${OPENAI_API_KEY}",
          "Inference": { "Options": { "MaxConcurrentRequests": 4 } },
          "Models": [
            { "Name": "gpt-4o-mini", "InputPricePerMillion": 0.15, "OutputPricePerMillion": 0.60 }
          ]
        },
        "Azure": {
          "ServiceType": "azure-openai",
          "BaseUrl": "https://my-resource.openai.azure.com",
          "ApiKey": "${AZURE_OPENAI_KEY}",
          "ApiVersion": "2024-08-01-preview"
        },
        "Responses": {
          "ServiceType": "openai-responses",
          "ApiKey": "${OPENAI_API_KEY}"
        }
      },
      "Profiles": {
        "default": {
          "Provider": "OpenAI",
          "Model": "gpt-4o-mini",
          "Inference": { "Temperature": 0.2, "MaxTokens": 4096, "UseStreaming": true }
        },
        "reasoner": {
          "Provider": "Responses",
          "Model": "gpt-5",
          "Inference": { "Options": { "reasoning_effort": "medium", "reasoning_summary": "auto" } }
        },
        "azure": { "Provider": "Azure", "Model": "my-gpt-4o-deployment" }
      },
      "DefaultProfile": "default"
    }
  }
}
```

### Connection

| Property | `openai`, `openai-responses` | `openrouter` | `azure-openai` | `azure-openai-responses` |
|----------|------------------------------|--------------|----------------|--------------------------|
| `BaseUrl` | `openai`: **required** (e.g. `https://api.openai.com/v1`; no default, so a compatible server's key never goes to OpenAI). `openai-responses`: optional, default `https://api.openai.com/v1` | **Required** (e.g. `https://openrouter.ai/api/v1`) | **Required**: the resource endpoint | **Required**: the resource endpoint |
| `ApiKey` | Bearer token; may be empty for a local server | Bearer token | `api-key` header | `api-key` header |
| `ApiVersion` | Not used | Not used | **Required**, sent as `api-version` | Empty: v1 API (`/openai/v1/responses`); set: legacy API (`/openai/responses?api-version=…`) |
| Profile `Model` | Model name | Model name | **Deployment name** | **Deployment name** |

The service appends the path: `/chat/completions` or `/responses` to `BaseUrl` for OpenAI and
OpenRouter, `/openai/deployments/{deployment}/chat/completions?api-version=…` for Azure chat
completions. OpenRouter requests carry the `HTTP-Referer` and `X-Title` headers that OpenRouter's
dashboard reads; no other service sends them.

### Inference settings

Set them in the provider's or the profile's `Inference`; the profile wins.

| Setting | Chat completions | Responses API |
|---------|------------------|---------------|
| `Temperature`, `TopP` | `temperature`, `top_p` | With a reasoning effort set, sent only when it is `none`; without one, only when there is no `reasoning` option and the model name does not look like a reasoning model |
| `MaxTokens` | `max_tokens`; `max_completion_tokens` when `UseMaxCompletionTokens` is true or the model name looks like a reasoning model | `max_output_tokens` |
| `Stop` | `stop` | Not sent |
| `UseMaxCompletionTokens` | See `MaxTokens` | Not used |
| `UseStreaming` | Streamed call (`stream_options.include_usage` is requested so usage arrives) | Streamed call (SSE events) |
| `JsonSupport` | Native structured output: `response_format` `json_schema` or `json_object`; strict unless the schema has something strict mode cannot express (see below) | `text.format` with the same shapes |
| `RequestTimeoutSeconds` | Per-attempt limit of a non-streaming call, default 300; 0 or less: no limit | Same |
| `StreamingInactivityTimeoutSeconds` | Longest wait for the next line of a stream (also for the response headers, the opening of the body and the error body of a non-2xx answer), default 120; 0 or less: no limit | Same |

Strict mode refuses a schema with optional properties, so the ones the step leaves out of `required` are sent as required and nullable,
and `default` is not sent; the step reads the null the model writes there as a property that did not come. A schema with a dictionary or
with an object whose properties are not known goes with `strict: false`: the model is guided by it and not held to it.

A model name "looks like a reasoning model" when it contains `gpt-5` or `gpt-6`, or has an o-series
name (`o` and a digit) at the start or after a separator (`o3`, `openai/o4-mini`; not `gpt-4o`).

### Options

`Inference.Options` holds the service's own keys and anything you want to send to the API:

| Option | Default | Meaning |
|--------|---------|---------|
| `MaxConcurrentRequests` | 9 | Calls in flight at once per base URL and model; 0 or less: no limit. Settable on provider and profile |
| `RetryMaxAttempts` | 7 | Attempts per call, the first one included |
| `RetryInitialDelaySeconds` | 5 | First backoff, and floor of every wait after a 429 or 503 |
| `RetryMaxDelaySeconds` | 60 | Ceiling of the computed retry wait; the shared pause after a 429 or 503 can be longer (see [Concurrency and throttling](#concurrency-and-throttling)) |
| `StreamingNoProgressTimeoutSeconds` | 300 | Longest provider time of a stream without a useful event (text, reasoning or tool-call delta, output item, completion); keep-alives and status events such as `response.in_progress` do not restart it, unlike `StreamingInactivityTimeoutSeconds`. 0 or less: no limit |
| `reasoning_effort` | — | Responses only: sent as `reasoning.effort`. `none` re-enables `Temperature`/`TopP` |
| `reasoning_summary` | — | Responses only: sent as `reasoning.summary` |
| `reasoning` | — | Responses only: the API's reasoning object, sent as is; the two keys above fill the fields it leaves out |
| `verbosity` | — | Responses only: sent as `text.verbosity` |
| `PricingRegion` | — | Azure services, provider only: the region whose retail prices fill the model listing (e.g. `westeurope`). Empty: a region named in the host of `BaseUrl`, else `eastus`. Never sent in a request |
| `PricingDeploymentType` | `Global` | Azure services, provider only: `Global`, `DataZone` or `Regional`, the deployment type whose prices fill the model listing. Never sent in a request |

Any **other** key is copied as is into the request body. That is how vendor-specific fields reach the
API (for example `n` for several candidates, `tool_choice`, `reasoning_effort` on chat completions,
or a server's `enable_thinking`). The framework's own keys (`Temperature`, `MaxTokens`, `UseStreaming`,
the retry and concurrency keys above, ...) are never forwarded raw. The Responses service additionally
drops the chat-only keys `stream_options`, `max_tokens`, `max_completion_tokens`, `response_format`,
`n` and `stop`, which that API rejects.

## Concurrency and throttling

All calls to the same base URL and model share one gate in the process, whichever profile or service
instance makes them:

- At most `MaxConcurrentRequests` calls are in flight. The value of the first call that creates the
  gate wins; later different values for the same base URL and model are ignored.
- When the API answers 429 or 503, the wait before the retry is the larger of its `Retry-After`
  (`retry-after-ms` on Azure) and `RetryInitialDelaySeconds × 2^(attempt-1)`, capped at
  `RetryMaxDelaySeconds`. The pause is also published to the gate, capped at `RetryMaxDelaySeconds` as well
  (and never over 120 s): calls to the same base URL and model do not start until it is over, and then leave
  staggered by a small deterministic delay instead of all at once. With `Retry-After: 100` and the defaults,
  the call waits 60 s.
- Other transient failures wait for the server's `Retry-After` when it sends one, else an exponential
  backoff starting at `RetryInitialDelaySeconds`.
- A queued call waits outside the per-attempt timeout; the retry wait does not hold a slot.
- A streamed call goes through the same gate and reports a 429/503 pause to it, but the service does
  not retry a stream.
- A call that waits for the gate longer than 10 s is logged as a warning while it waits.

After the last attempt the failure reaches the step, which treats it as a provider failure (fallback
chain and circuit breaker; see [Resilience](../docs/guides/resilience.md)).

## Model listing

`ListModelsAsync` asks `GET {BaseUrl}/models` with the key as a bearer token when one is set (`openai`,
`openai-responses`, which uses its default `BaseUrl` when none is set, and `openrouter`). The OpenAI
protocol returns identifiers only; OpenRouter's listing also fills the context window and the input,
output and cached-input prices. The Azure services list the resource's deployments, since a profile's
`Model` is a deployment name: `GET {BaseUrl}/openai/deployments?api-version=2022-12-01` with the
`api-key` header, only the deployments whose status is `succeeded`, each with its underlying model. Their
prices come from the public Azure Retail Prices API (`https://prices.azure.com/api/retail/prices`, no
key; only the region is sent), for the region and deployment type of the `PricingRegion` and
`PricingDeploymentType` options; a failure of that API leaves the list without prices. A resource that
answers 404 or 400 to the deployments API cannot be listed: add its deployment names by hand.

## Usage and cost

The services report prompt, completion and total tokens, reasoning tokens
(`completion_tokens_details.reasoning_tokens`, or `output_tokens_details.reasoning_tokens` in the
Responses API) and cached prompt tokens when the API sends them. They do not compute cost: the LLM step
computes it from the prices in the provider's `Models` list. See
[PRICING.md](../AITaskAgent.Extensions.Llm/Configuration/PRICING.md).

## Extending the normalization

The `<think>` extraction and the XML tool-call conversion are plug-ins of `OpenAiPluginRegistry`
(namespace `OpenAILLmService.Normalization`), applied by the chat-completions services:
`RegisterExtractor(IReasoningExtractor)` and `RegisterNormalizer(IResponseNormalizer)` add your own.
Normalizers run on streamed answers too, when each candidate closes (see the open-weight models guide for what a
normalizer can still change there). The registry is static: a registration applies to every chat-completions call in the process. Each kind runs in
registration order, the built-in one first.

To support another vendor whose endpoint, authentication or headers differ, derive from
`OpenAILlmService` and override `Name`, `Describe()`, `GetEndpoint`, `ConfigureAuthentication` or
`ConfigureExtraHeaders`, as the Azure and OpenRouter services do. See
[Custom LLM Providers](../docs/extensibility/custom-llm-providers.md).

## Limitations

- PDF attachments fail on the chat-completions services (`openai`, `azure-openai`, `openrouter`) with a
  non-retriable `NotSupportedException`; use a Responses service.
- `GetMaxContextTokens` returns a fixed 8,192 and `EstimateTokenCount` assumes four characters per
  token; neither knows the real model.
- The Responses service sends `store: false` and the whole conversation on every call; it does not use
  `previous_response_id`.
- `MaxConcurrentRequests` is decided by the first call for a base URL and model; changing it requires a
  new process.

## See also

- [LLM Steps](../docs/guides/llm-steps.md)
- [Configuration](../docs/guides/configuration.md)
- [Open Weight Models](../docs/guides/open-weight-models.md)
- [Attachments](../docs/guides/attachments.md)
- [OllamaLlmService](../OllamaLlmService/README.md), [GeminiLlmService](../GeminiLlmService/README.md)
