# OllamaLlmService for AITaskAgent

OllamaLlmService is the AITaskAgent provider service for Ollama's **native** API (`POST {host}/api/chat`),
not the OpenAI-compatible `/v1` endpoint. It exists for one reason: `/v1` cannot set the context
window per request. A model whose Modelfile says `num_ctx 8192` silently truncates a longer prompt
there and often answers nothing. This service sends the configured `options.num_ctx` with every request, and turns
an answer that came back empty because the prompt did not fit into a visible error.

Use it for local models served by Ollama. You can also reach Ollama through `OpenAILlmService` at
`http://localhost:11434/v1` (see [OpenAILLmService](../OpenAILLmService/README.md)), but then the
context window is whatever the model's Modelfile or the server default says.

## Features

- Chat with tools, structured output (`format`), streaming (NDJSON) and non-streaming calls.
- **Context window per request** (`num_ctx`), configurable on the provider or the profile.
- **Thinking.** The `thinking` field of the response (and of each streamed chunk) becomes the
  response's `Reasoning` (streamed as thinking chunks). Ollama's `think` parameter is passed through.
- **Images** on user messages (the message's `images` array). PDF is not supported. See
  [Attachments](../docs/guides/attachments.md).
- **Retries** of transient failures of non-streaming calls (HTTP 429, 500, 502, 503, 504, timeouts,
  network errors).
- **Model listing** with `GET {host}/api/tags`.

## Registration

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddAITaskAgent();
services.AddSingleton<ILlmService, AITaskAgent.Ollama.OllamaLlmService>();
```

The constructor takes an `ILogger<OllamaLlmService>` and an optional `AITaskAgent.Resilience.RetryPolicy`.
The provider entry is bound to the service by `ServiceType` `ollama` (or by the provider's key when
`ServiceType` is omitted).

## Configuration

```json
{
  "AITaskAgent": {
    "LlmProviders": {
      "Providers": {
        "Local": {
          "ServiceType": "ollama",
          "BaseUrl": "http://localhost:11434",
          "Inference": { "Options": { "num_ctx": 32768, "keep_alive": "30m" } }
        }
      },
      "Profiles": {
        "default": {
          "Provider": "Local",
          "Model": "qwen3:14b",
          "Inference": { "Temperature": 0.3, "UseStreaming": true, "Options": { "think": false } }
        }
      },
      "DefaultProfile": "default"
    }
  }
}
```

### Connection

| Property | Meaning |
|----------|---------|
| `BaseUrl` | Address of the Ollama server, optional (default `http://localhost:11434`). A trailing `/v1` or `/api` is accepted and dropped, so an address written for the OpenAI-compatible endpoint works too |
| `ApiKey` | Optional; sent as a bearer token when set (for a server behind an authenticating proxy). A local server needs none |

### Inference settings and options

| Setting / option | Sent as |
|------------------|---------|
| `Temperature`, `TopP` | `options.temperature`, `options.top_p` |
| `MaxTokens` | `options.num_predict` |
| `Stop` | `options.stop` |
| `UseStreaming` | Streamed call (`stream: true`) |
| `JsonSupport` | `format: "json"`, or the step's JSON schema as `format` |
| `RequestTimeoutSeconds` | Per-attempt limit of a non-streaming call; default 600; 0 or less: no limit |
| `StreamingInactivityTimeoutSeconds` | Longest silence of a stream; default 300 (a local model can take minutes to load and evaluate a long prompt); 0 or less: no limit |
| `num_ctx` (option) | `options.num_ctx`, the context window in tokens |
| `ContextTokens` (option) | Alias of `num_ctx`; `num_ctx` wins when both are set |
| `think`, `keep_alive`, `format` (options) | Copied as is to the **root** of the body. A `format` option wins over the one derived from `JsonSupport` |
| Any other option | Copied into the body's `options` object (for example `num_gpu`, `repeat_penalty`, `seed`) |

The framework's own keys (`Temperature`, `MaxTokens`, `UseStreaming`, `JsonSupport`, `MaxConcurrentRequests`,
...) are never forwarded raw. `UseMaxCompletionTokens` and `MaxConcurrentRequests` have no effect on this
service.

## Context window

When neither `num_ctx` nor `ContextTokens` is set, no `num_ctx` is sent and Ollama uses the Modelfile's
value or its server default. Two checks make a too-small window visible:

- An **empty answer** (no text, no tool calls, no thinking) that ended with `done_reason: length`
  without using up `num_predict` fails the call with `OllamaContextTooSmallException` (namespace
  `AITaskAgent.Ollama`), which is not retried. Its `ConfiguredContext` is the `num_ctx` that was sent
  (null when none) and `PromptTokens` the prompt size Ollama reported. The message tells you to raise
  `num_ctx`. A reasoning model that spent its whole output budget thinking is not this case.
- When the evaluated prompt reaches `num_ctx`, a warning is logged: the prompt was probably truncated.

`GetMaxContextTokens(model)` returns the `num_ctx` of the latest request for that model that carried
one, else 8,192. The value is only known after the first call.

## Retries

The service retries failed non-streaming calls whose result is retriable, by default **3 attempts** starting with a
2-second backoff that doubles up to 60 seconds. A `Retry-After` from the server is honoured (capped at
the maximum delay). Pass a `RetryPolicy` to the constructor to change the defaults: unlike the OpenAI
services, this service has no per-profile retry options, and it has no concurrency gate. A streamed call is not retried by the service. A request that
cannot be expressed (a PDF attachment) fails at once with a non-retriable `NotSupportedException`.

## Tool calls

Tools are sent in the native `tools` format and tool results as `tool` messages with `tool_name`. Ollama
does not number tool calls, so the service generates the call ids (an `id` the server does send is kept). A stream that ends before Ollama's
final `done` chunk finishes with `FinishReason.Other` and the raw finish reason
`stream_closed_without_done`, so a cut answer is not taken for a normal stop.

## Model listing

`ListModelsAsync` asks `GET {host}/api/tags` (with the key as a bearer token when set) and returns the
name of each installed model. Ollama reports no context window and no price.

## Usage and cost

Prompt tokens come from `prompt_eval_count`, completion tokens from `eval_count`, and the total is
their sum. No reasoning or cached-token counts are reported. Cost is computed by the LLM step from the
prices in the provider's `Models` list, which for a local server you normally leave empty (no cost is
reported then). See [PRICING.md](../AITaskAgent.Extensions.Llm/Configuration/PRICING.md).

## Limitations

- No PDF attachments.
- No per-profile retry settings and no concurrency limit.
- `EstimateTokenCount` assumes four characters per token.
- Without `num_ctx`, the context window depends on the Modelfile or the server: set it explicitly for
  long prompts and tool loops.

## See also

- [Open Weight Models](../docs/guides/open-weight-models.md)
- [LLM Steps](../docs/guides/llm-steps.md)
- [Configuration](../docs/guides/configuration.md)
- [OpenAILLmService](../OpenAILLmService/README.md), [GeminiLlmService](../GeminiLlmService/README.md)
