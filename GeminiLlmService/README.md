# GeminiLlmService for AITaskAgent

GeminiLlmService is an LLM provider implementation for the AITaskAgent framework, using the official Google.GenAI SDK (`Google.GenAI` 0.10.0). This service enables Google Gemini features like Context Caching, Google Search Grounding, and the Files API.

## Features

- Google Search Grounding: Retrieval of real-time information with citations, enabled per conversation with the metadata key `Gemini.EnableGoogleSearch` set to the boolean `true` (any other value, such as the string `"true"`, is ignored).
- Context Caching: Significant cost reduction for requests using large, repetitive contexts.
- Files API: upload, list, inspect and delete large files (PDFs, videos, images) through `FileManager`.
- Attachments: images and PDFs on user messages are sent as inline data. See [Attachments](../docs/guides/attachments.md).
- Streaming Support: Real-time response delivery.
- Resilience: Integrated retry of transient errors (408, 429, 5xx, network, HTTP timeout), both for a call and for the start of a stream: 7 attempts by default, exponential backoff from 5 s capped at 60 s. A 429 or 503 waits the larger of the server's `RetryInfo.retryDelay` and `5 s * 2^(attempt-1)`, capped at 60 s; a 429 whose message says `limit: 0` (a quota the account does not have) fails at once. The same `Inference.Options` keys as `OpenAILlmService` override it per provider, profile or step (`RetryMaxAttempts`, `RetryInitialDelaySeconds`, `RetryMaxDelaySeconds`); the `RetryPolicy` passed to the constructor sets the service default. Other 4xx are not retried. Optional rate limiting (`RateLimiter` passed to the constructor).

## Configuration

Register the service in DI (`services.AddSingleton<ILlmService, GeminiLlmService.GeminiLlmService>()`) and declare the provider and a profile in your application configuration. The provider is matched to the service by `ServiceType` (or by its key when `ServiceType` is omitted) against `Name = "gemini"`; `BaseUrl` is optional (the service declares the default `https://generativelanguage.googleapis.com` in `Describe()`). The same `Describe()` publishes the provider's schema with `additionalProperties: false` (an `Inference.Options` key it does not list is ignored with a warning), and `ListModelsAsync` lists the models with their context window (`inputTokenLimit`); it needs an `ApiKey` and the Gemini API returns no prices. `${GEMINI_API_KEY}` is expanded from the environment variable when the configuration is bound.

```json
{
  "AITaskAgent": {
    "LlmProviders": {
      "Providers": {
        "Gemini": {
          "ServiceType": "gemini",
          "BaseUrl": "https://generativelanguage.googleapis.com/",
          "ApiKey": "${GEMINI_API_KEY}",
          "Models": [
            { "Name": "gemini-2.5-flash", "InputPricePerMillion": 0.075, "OutputPricePerMillion": 0.30 }
          ]
        }
      },
      "Profiles": {
        "default": {
          "Provider": "Gemini",
          "Model": "gemini-2.5-flash",
          "Inference": { "Temperature": 0.7, "MaxTokens": 8192 }
        }
      },
      "DefaultProfile": "default"
    }
  }
}
```

Gemini-specific inference options (`TopK`, `EnableThinking`, `ThinkingBudget`, and a nested `ThinkingConfig` with `IncludeThoughts` / `ThinkingBudget`) are read from `Inference.Options`, as is `ChoiceCount` (number of candidates).

Usage: completion tokens are the candidates' plus the thinking tokens (also reported as reasoning tokens, billed as output), prompt tokens include the tool results fed back to the model, and the cached-content tokens are reported so the cached price applies. A prompt blocked by the safety filters (`promptFeedback.blockReason`) is a failed call that is not retried. The SDK (0.10.0) takes no `CancellationToken`: cancelling a call, or a stream before its first chunk, stops waiting for it at once, but the HTTP request is abandoned, not aborted; once a stream has started, the token is not looked at again: cancelling does not cut the stream, whose remaining chunks are still delivered.

## Context Caching in Conversations

Context Caching allows you to store a large block of information (minimum 1024 tokens) on Google's infrastructure. Once cached, you can refer to this content in subsequent conversation turns without re-sending the full data, which reduces latency and provides 75-90% discount on input token costs.

### Managing the Cache

The service provides a `CacheManager` accessible through `svc.CacheManager` (and a `FileManager` for the Files API). Both are created from the credentials a request carries and belong to those of the most recent request, so they throw `InvalidOperationException` until the service has been invoked once.

1. Creation: Upload content to create a cache.
   <!-- snippet: context
   GeminiLlmService.GeminiLlmService svc = null!;
   string model = "";
   List<Google.GenAI.Types.Content> contents = [];
   -->
   ```csharp
   // svc: the GeminiLlmService, already invoked once; model: a model name, e.g. "gemini-2.5-flash"
   // contents: List<Google.GenAI.Types.Content>; minTokenCount defaults to 1024
   var cache = await svc.CacheManager.CreateAsync(model, contents, "my-cache", TimeSpan.FromHours(1));
   ```
2. Persistence: Caches have a Time-To-Live (TTL). Use `UpdateTtlAsync` to extend it if needed.
3. Cleanup: Use `DeleteAsync` to remove the cache manually when the conversation or session ends.

### Using the Cache in Conversations

The core utility of caching is attaching it to a long-running conversation so the LLM always has access to the "foundation" data.

#### Automatic Attachment via Metadata

You can link a conversation to a cache using the provided extension method. Once linked, every request made with that `ConversationContext` will automatically include the cache reference.

<!-- snippet: context
GeminiLlmService.GeminiLlmService svc = null!;
ConversationContext conversation = null!;
LlmRequest request = null!;
-->
```csharp
using GeminiLlmService;

// conversation: the ConversationContext (AITaskAgent.LLM.Conversation.Context) of your requests;
// svc: the GeminiLlmService; request: an LlmRequest built on that conversation.

// Create or retrieve your cache ID
string cacheName = "cachedContents/abc123...";

// Link the conversation to the cache
conversation.UseGeminiCache(cacheName);

// All subsequent calls will now use the cached content automatically
var response = await svc.InvokeAsync(request);
```

#### Manual Metadata Control

If you prefer not to use extension methods, you can set the metadata key directly:

<!-- snippet: context
ConversationContext conversation = null!;
-->
```csharp
conversation.Metadata["Gemini.CachedContentName"] = "cachedContents/xyz...";
```

## Files API

`svc.FileManager` wraps the Gemini Files API: `UploadAsync` (from a path, a byte array or a stream),
`UploadManyAsync`, `GetAsync`, `ListAsync`, `DeleteAsync` and `WaitForProcessingAsync` (for files such as
videos that need processing after upload). The upload, get, list and wait methods return the SDK's file
information, including the URI; `DeleteAsync` returns nothing.

The framework's `Message` has no way to reference an uploaded file: the service sends text, inline
attachments and tool calls only. An uploaded file is used through SDK contents you build yourself, for
example the `contents` of a cache created with `CacheManager.CreateAsync`.

## Not available through the service

The Gemini SDK's code-execution tool is not enabled by `GeminiLlmService`: the service adds only the
framework's function declarations and, with `Gemini.EnableGoogleSearch`, the Google Search tool.

## Project Structure

- GeminiLlmService.cs: Core service implementation of ILlmService.
- GeminiCacheManager.cs: API for creating and managing cached content.
- GeminiFileManager.cs: API for the Gemini Files management.
- GeminiToolsConfig.cs: Holds the `UseGeminiCache` conversation extension used above, and `GeminiToolsConfig` with extensions that add Gemini's built-in tools to an SDK `GenerateContentConfig` you build yourself (the service does not use them).
- GeminiTypeConverters.cs: Logic for mapping between framework and SDK models.

## Limitations

Context Caching is currently a paid feature. Using it on a Free Tier API key will result in a "Quota exceeded (limit=0)" error. The library includes pre-validation to ensure content meets the minimum 1024 token requirement before attempting to create a cache.

## See also

- [LLM Steps](../docs/guides/llm-steps.md)
- [Conversation](../docs/guides/conversation.md) (conversation metadata)
- [Attachments](../docs/guides/attachments.md)
- [OpenAILLmService](../OpenAILLmService/README.md), [OllamaLlmService](../OllamaLlmService/README.md)
