# Configuration

## Service Registration

Registration is a **two-phase** operation:

```csharp
using AITaskAgent.Configuration;

// Phase 1 - register services on the collection
services.AddSingleton<ILlmService, OpenAILlmService>();   // one or more providers
services.AddAITaskAgent();

// Phase 2 - initialize static factories on the built provider
var provider = services.BuildServiceProvider();
provider.UseAITaskAgent();
```

`AddAITaskAgent()` registers:

| Service | Implementation | Lifetime |
|---------|----------------|----------|
| `IPipeline` | `Pipeline` | Singleton |
| `PipelineContextFactory` | `PipelineContextFactory`; `AddAITaskAgent()` replaces it with `LlmPipelineContextFactory` (unless you registered your own factory) | Singleton |
| `IPipelineContextStorage` | per `AITaskAgent:Storage:Context`; default `InMemoryPipelineContextStorage` | Singleton |
| `IEventChannel` | `EventChannel` | Singleton |
| `ITemplateRendered` | `TinyTemplateRendered` | Singleton |
| `ITools` | `AvailableTools.Instance` | Singleton |
| `ICacheService` | `MemoryCacheService` | Singleton |
| `IConversationStorage` | per `AITaskAgent:Storage:Conversation`; default `InMemoryConversationStorage` | Singleton |
| `ConversationContext` | factory using `Conversation.MaxTokens` | Transient |
| `IOptions<AITaskAgentOptions>` | bound from `AITaskAgent` | Singleton |
| `IOptions<LlmEnvironment>` | built from `AITaskAgent:LlmProviders` | Singleton |
| `IOptions<PipelineOptions>` | derived from `AITaskAgent:Timeouts` | Singleton |

`UseAITaskAgent()` (`UseAITaskAgentCore()` for the core alone) resolves `IPipeline` and `PipelineContextFactory` (arming the static
`PipelineContextFactory.Create()` entry point, and building the context storage it depends on),
resolves `IConversationStorage` (so a wrong storage section fails at startup) and registers every
DI-registered `ITool` into `AvailableTools.Instance`.

`AddAITaskAgent()` (through `AddAITaskAgentLlm()`) also registers `LlmCircuitBreakerRegistry`
(singleton, `TryAdd`): one `CircuitBreaker` per configured LLM provider, used by every LLM step
(see [Resilience](resilience.md)). `UseAITaskAgentCore()` also applies
`Observability.EnableTracing` / `EnableMetrics` to the process-wide `Telemetry.TracingEnabled` /
`MetricsEnabled` switches.

> [!WARNING]
> `RateLimiter` is **not** registered by `AddAITaskAgent()`. It is a plain class you instantiate
> yourself — see [Resilience](resilience.md).

---

## The LLM configuration model

The old `LlmProviderConfig` / `LlmProvidersConfig` / `ILlmProviderResolver` "profiles" model is
gone. Configuration is now a **provider × role** matrix:

| Type | Answers | Key members |
|------|---------|-------------|
| `LlmProvider` | *where* do I connect? | `BaseUrl`, `ApiKey`, `ApiVersion`, `Inference`, `Models`, `Service`, `CalculateCost(...)` |
| `LlmRole` | *how* should this step behave? | `Provider`, `Model`, `SystemPrompt`, `Inference`, `Fallbacks`, `Tools` |
| `LlmEnvironment` | the root section | `Providers`, `Roles`, `DefaultRole`, `FallbackProviders` |
| `LlmInferenceSettings` | inference parameters | typed facades + free-form `Options` |

A provider is a connection target. A role is the behaviour of one step: which provider, which
model, which system prompt, which fallbacks. Several roles can share one provider, and a role can
fall back onto a different provider entirely.

![The provider × role model: the configuration matrix, how a provider binds to an ILlmService, and where each inference setting comes from](../assets/images/llm-role-provider-matrix.png)

<!-- Source: docs/assets/diagrams/llm-role-provider-matrix.excalidraw -->

Three things in that diagram are easy to get wrong from the tables alone:

- **A role holds a resolved `LlmProvider` object, not a provider name.** The name only exists while
  configuration is being bound.
- **`ServiceType` is matched twice**, first by case-insensitive equality against `ILlmService.Name`
  and then by `Contains`, which is accepted only when it names a single registered service (and logs
  a warning asking for the exact name). A miss on both, or a partial name that matches several
  services, is a startup failure, never a silent pick.
- **`Models[].Inference` is never read.** `Models` feeds `CalculateCost` and nothing else.

---

## appsettings.json

Everything lives under the single `AITaskAgent` root section. `LlmProviders` is a **child** of it.

```json
{
  "AITaskAgent": {
    "Observability": {
      "EventLogLevel": "Trace",
      "EventChannelCapacity": 1000,
      "EnableTracing": true,
      "EnableMetrics": false
    },
    "Timeouts": {
      "DefaultPipelineTimeout": "03:00:00",
      "DefaultStepTimeout": "01:00:00"
    },
    "Conversation": {
      "MaxTokens": 8192,
      "UseSlidingWindow": true,
      "SlidingWindowMaxTokens": 8192,
      "KeepFirstNMessages": 2,
      "UseBookmarks": true,
      "ToolResultRetention": "Discard"
    },
    "LlmProviders": {
      "Providers": {
        "OpenRouter": {
          "ServiceType": "openai",
          "BaseUrl": "https://openrouter.ai/api/v1/",
          "ApiKey": "${OPENROUTER_API_KEY}"
        },
        "Groq": {
          "ServiceType": "openai",
          "BaseUrl": "https://api.groq.com/openai/v1",
          "ApiKey": "${GROQ_API_KEY}"
        },
        "Ollama": {
          "ServiceType": "openai",
          "BaseUrl": "http://localhost:11434/v1",
          "ApiKey": "ollama"
        },
        "Gemini": {
          "ServiceType": "gemini",
          "BaseUrl": "https://generativelanguage.googleapis.com/",
          "ApiKey": "${GEMINI_API_KEY}",
          "ApiVersion": "v1beta",
          "Models": [
            {
              "Name": "gemini-2.5-flash",
              "InputPricePerMillion": 0.30,
              "OutputPricePerMillion": 2.50,
              "Inference": { "Temperature": 0.7 }
            }
          ]
        }
      },
      "FallbackProviders": [
        { "Provider": "OpenRouter", "Model": "openai/gpt-4o-mini" }
      ],
      "DefaultRole": "default",
      "Roles": {
        "default": {
          "Provider": "Gemini",
          "Model": "gemini-2.5-flash",
          "SystemPrompt": "You are a helpful assistant.",
          "Inference": {
            "Temperature": 0.7,
            "UseStreaming": true,
            "Options": {
              "ThinkingConfig": {
                "IncludeThoughts": true,
                "ThinkingBudget": 2048
              }
            }
          }
        },
        "thinking": {
          "Provider": "OpenRouter",
          "Model": "minimax/minimax-m2.5:free",
          "Inference": {
            "Temperature": 0.7,
            "Options": { "enable_thinking": true }
          },
          "Fallbacks": [
            { "Provider": "Groq", "Model": "qwen/qwen3-32b" }
          ]
        }
      }
    }
  }
}
```

### Provider keys

| Key | Type | Notes |
|-----|------|-------|
| `BaseUrl` | `string?` | Required **unless the provider's service says otherwise**: each `ILlmService` declares what it needs (see [What each service declares](#what-each-service-declares)). A service that declares nothing is held to the generic schema, where `BaseUrl` is required; startup fails if it is missing or blank. A service that gives `BaseUrl` a default (`openai`, `gemini`, `ollama`, `claude-code`) makes it optional and the default is bound into the provider. |
| `ApiKey` | `string?` | Supports `${VAR}` environment-variable expansion. Optional unless the service requires it. |
| `ApiVersion` | `string?` | Passed through to the service (e.g. Gemini's `v1beta`). Required by `azure-openai`. |
| `ServiceType` | `string?` | Which registered `ILlmService` to bind. Defaults to the provider key itself. |
| `Inference` | `LlmInferenceSettings?` | Provider-wide inference defaults. |
| `Models` | `LlmModelSettings[]` | `Name`, `InputPricePerMillion`, `OutputPricePerMillion`, `CachedInputPricePerMillion` (optional; falls back to the input price), `Inference`. Drives `CalculateCost` **only** — the per-model `Inference` is not read by anything. A `null` price means unknown: the cost comes out `null`, not 0. |
| `CircuitBreaker` | `LlmCircuitBreakerSettings?` | Per-provider override of `AITaskAgent:CircuitBreaker`: `FailureThreshold` and `OpenDurationSeconds`, both optional (what is left out comes from the global section). `FailureThreshold` 0 or less turns the breaker off for this provider. |

`ServiceType` is matched against `ILlmService.Name`, first by exact case-insensitive equality and
then by `Contains`. Several providers may share the same service (the three OpenAI-compatible
endpoints above use `"openai"`). Each still has its own circuit breaker: breakers are kept per
configured provider, not per service.

### What each service declares

`ILlmService` has two default interface members (`AITaskAgent.Extensions.Llm/Abstractions/ILlmService.cs:52`, `:64`), so an existing implementation compiles untouched; call them through the interface:

- `LlmProviderDescription Describe()` returns the JSON Schema of the properties a provider of that service takes, whether it can list models (`CanListModels`) and whether a model outside that list may be used (`AllowsCustomModel`). The default is `LlmProviderDescription.Generic`: `BaseUrl` required, `ApiKey` an optional secret, the typed inference properties, no listing.
- `Task<LlmModelList> ListModelsAsync(LlmModelListRequest, CancellationToken)` lists the provider's models; the default throws `LlmModelListException` with code `models_not_supported`.

The schema (`Configuration/LlmProviderSchema.cs`) is a flat NJsonSchema whose property names are the configuration keys. Extension keywords: `x-path` (where the value lives: `BaseUrl`, `ApiKey`, `ApiVersion`, `Inference.<Typed>`, `Inference.Options.<Key>`), `x-scope` (`provider`, `role`, `step`) and `x-secret`; `required` and `default` are the standard ones, and `additionalProperties: false` on the root means the service ignores every `Inference.Options` key the schema does not list. At bind time (`Configuration/LlmProviderSchemaBinder.cs`) the required properties are checked against the service's schema, and the provider-level defaults (`BaseUrl`, `ApiKey`, `ApiVersion`) are written into the bound `LlmProvider`; the default of an `Inference` property is informative, the service applies it per request.

### Validating an environment without starting

`ILlmEnvironmentValidator` (`Configuration/LlmEnvironmentValidation.cs`) checks an environment section without binding it and without throwing: `Validate(configuration.GetSection("AITaskAgent:LlmProviders"))` returns an `LlmEnvironmentValidationResult` with every `Errors` and `Warnings` entry (`LlmEnvironmentProblem`: `Severity`, `Path` such as `Providers:Main:BaseUrl`, `Message`). The rules are the startup's own (`Configuration/LlmEnvironmentBinder.cs` builds `IOptions<LlmEnvironment>` and feeds the validator), so the first error is the message the startup throws. On top of them the validator reports what the startup accepts in silence: a service type resolved by partial name, a model the provider does not list (an error when the service's `AllowsCustomModel` is false), an `Inference.Options` key the service ignores (`additionalProperties: false`), an `Inference` key that is not a typed setting, unknown keys of `RoleDefaults` (errors) and an empty `DefaultRole` (error). `AddAITaskAgentLlm()` registers it (TryAdd) over the registered `ILlmService` instances; `AddLlmEnvironmentValidator()` registers it alone. With `LlmEnvironmentValidationOptions.ExpandEnvironmentVariables = false`, `${NAME}` references stay literal, count as a value present and are not type-checked.

`x-scope: step` is **not** a declarative property: the framework has no per-step inference in YAML or configuration. The only way for a step to change such a value is the `configureRequest` hook (`Steps/LlmStepHooks.cs`).

What the bundled services declare (from their `Describe()`):

| `ServiceType` | `BaseUrl` | `ApiKey` | `ApiVersion` | Lists models |
|---------------|-----------|----------|--------------|--------------|
| `openai`, `openai-responses` | optional, default `https://api.openai.com/v1` | optional | – | yes (`GET {BaseUrl}/models`) |
| `openrouter` | **required** | optional | – | yes, with context window and prices from its own API |
| `azure-openai` | **required** | optional | **required** | no |
| `azure-openai-responses` | **required** | optional | optional (empty: v1 API) | no |
| `gemini` | optional, default `https://generativelanguage.googleapis.com`; `additionalProperties: false` | optional (listing needs it) | optional | yes, with context window |
| `ollama` | optional, default `http://localhost:11434` | optional | – | yes (`GET {host}/api/tags`) |
| `claude-code` | optional, default `claude` (the path of the executable, not a URL) | none | none | fixed list `haiku`, `opus`, `sonnet` (source `builtin`); no `Temperature`, `TopP` or `Stop`; options in `ClaudeCodeLlmService/ClaudeCodeProviderSchema.cs` |

Because `openai` and `openai-responses` default `BaseUrl` to OpenAI, a provider of an OpenAI-compatible third party that forgets `BaseUrl` is not refused: it talks to `api.openai.com` and sends its key there. This is a known open decision, see `Samples/WorkflowDesignerWeb/PENDIENTES.md`.

Listing models (`Models/LlmModelList.cs`, `Support/LlmModelListHttp.cs`): `LlmModelInfo` carries `Name` and, only when the provider's own API returns them, `DisplayName`, `ContextWindow` and the three prices per million tokens. Only OpenRouter returns prices; there is no hand-maintained price table. The list has source `api` or `builtin`. Safety rules of the HTTP calls: redirects are not followed, 15 s per call by default, 8 MB of body, at most 5 pages and 5000 models; on an error only the status is reported and the key is never put in a message. Error codes: `models_not_supported`, `models_no_key`, `models_bad_config`, `models_unauthorized`, `models_unreachable`, `models_failed`.

```json
"Providers": {
  "OpenRouter": {
    "ServiceType": "openai",
    "BaseUrl": "https://openrouter.ai/api/v1/",
    "CircuitBreaker": { "FailureThreshold": 3, "OpenDurationSeconds": 120 }
  }
}
```

### Role keys

| Key | Type | Notes |
|-----|------|-------|
| `Provider` | `string` | **Required.** Must be a key under `Providers`. |
| `Model` | `string` | **Required.** |
| `SystemPrompt` | `string?` | Default system prompt for steps using this role. |
| `Inference` | `LlmInferenceSettings?` | Overrides `RoleDefaults` and the provider's inference settings, key by key. |
| `Fallbacks` | `[{ Provider, Model, Inference? }]` | When absent, the global `FallbackProviders` list is used instead. |

### RoleDefaults

Optional `AITaskAgent:LlmProviders:RoleDefaults:Inference` (`LlmEnvironment.RoleDefaults`, `LlmRoleDefaults`) gives a default inference to every role:

```json
"RoleDefaults": { "Inference": { "Temperature": 0.2, "Options": { "reasoning_effort": "low" } } }
```

Precedence, key by key and with arrays united (the same merge `Steps/BaseLlmStep.cs` already applied to provider and role): provider < `RoleDefaults` < role < the step's `configureRequest` hook. A default reaches a role only for the keys the schema of that role's provider declares; the others are left out for that provider without error. It also reaches the roles' fallbacks, and does **not** reach roles built in code.

> [!NOTE]
> `LlmRole.Tools` exists on the object model but is **not** bound from configuration. Assign tools
> programmatically (`step.Tools = [...]`) or through the step's `tools` constructor argument.

### Environment variables in `ApiKey`

Any string value matching `${NAME}` is replaced with the value of the environment variable `NAME`
while the section is being reconstructed. When the variable is not set the literal `${NAME}` is
left in place — so a missing key surfaces as an authentication failure from the provider, not as a
silent empty string.

---

## Startup validation

Binding `LlmEnvironment` is strict and **fails fast** at startup with an explicit message. There is
no silent fallback to "whatever service happens to be registered".

| Mistake | Exception message (abridged) |
|---------|------------------------------|
| `ServiceType` with no matching `ILlmService` | `LLM provider 'X' requests service type 'Y', but no matching ILlmService is registered. Registered services: ...` |
| Provider without a property its service requires (and with no default) | `LLM provider 'X' has no <x-path> configured.` (for example `BaseUrl`, or `ApiVersion` with `azure-openai`) |
| Role without `Provider` | `LLM role 'X' does not declare a Provider.` |
| Role pointing at an unknown provider | `LLM role 'X' references provider 'Y', which is not configured. Available providers: ...` |
| Role without `Model` | `LLM role 'X' does not declare a Model.` |
| Fallback naming an unknown provider | `Fallback in role 'X' references provider 'Y', which is not configured.` |
| Fallback without `Model` | `Fallback in FallbackProviders for provider 'Y' does not declare a Model.` |
| `DefaultRole` not present in `Roles` | `Default LLM role 'default' is not configured. Available roles: ...` |

The rationale is deliberate: a typo in a fallback provider only shows up as an outage when the
primary provider is already failing, and routing a prompt to a different vendor than the one
configured is worse than refusing to start.

---

## LlmInferenceSettings

`LlmInferenceSettings` is a **facade over a `JObject`**. The properties below are the ones the
framework itself understands; every other knob goes into `Options`.

| Property | Type | Default |
|----------|------|---------|
| `Temperature` | `float?` | – |
| `TopP` | `float?` | – |
| `MaxTokens` | `int?` | – |
| `UseStreaming` | `bool` | `false` |
| `JsonSupport` | `bool` | `false` |
| `ToolSupport` | `bool` | `true` |
| `Stop` | `IList<string>?` | – |
| `UseMaxCompletionTokens` | `bool` | `false` |
| `RequestTimeoutSeconds` | `int?` | – (OpenAI service: 10 min; `0` disables) |
| `StreamingInactivityTimeoutSeconds` | `int?` | – (OpenAI service: 2 min; `0` disables) |
| `Options` | `JObject` | `{}` — the single source of truth |

`ToolSupport` is declared but no framework code reads it: tools are sent whenever the step has
any. `RequestTimeoutSeconds` and `StreamingInactivityTimeoutSeconds` are only read by the OpenAI
service.

Vendor-specific parameters (Gemini's `ThinkingConfig`, a gateway's `enable_thinking`, routing
hints, `TopK`, penalties…) live in `Options` and are read by the `ILlmService` implementation:

```csharp
var thinking = request.GetOption<JObject>("ThinkingConfig");
var topK = request.GetOption<int?>("TopK");
```

`GetOption<T>(key)` resolves keys case-insensitively. Setting a typed property writes into the same
`Options` object, so `Temperature` and `Options["temperature"]` are the same entry. Assigning
`Options` merges its keys into the ones already there instead of replacing them, so facade keys
next to `Options` survive whatever order the binder reads them in.

`LlmRequest` derives from `LlmInferenceSettings`, so the same accessors are available inside a
service implementation.

---

## Cost calculation

Pricing is configuration, not protocol, so it lives on the provider:

```csharp
decimal? cost = provider.CalculateCost(model, promptTokens, completionTokens, cachedPromptTokens);
```

It looks the model up in `Provider.Models` (case-insensitive) and returns `null` when the model has
no pricing configured. Cached prompt tokens (optional argument) are billed at
`CachedInputPricePerMillion`, or at the input price when that is not set. `BaseLlmStep` calls it after each request and stores the value in
`LlmResult.CostUsd`, which surfaces on the step result as `CostUsd`.

---

## AITaskAgentOptions

| Property | Type | Default | Consumed by the framework |
|----------|------|---------|---------------------------|
| `Observability.EventLogLevel` | `LogLevel` | `Debug` | Yes — `EventChannel` |
| `Observability.EventChannelCapacity` | `int` | `1000` | Yes — `EventChannel` options built in `AddAITaskAgent()` and in `PipelineContextFactory` |
| `Observability.EnableMetrics` | `bool` | `true` | Yes — process-wide `Telemetry.MetricsEnabled`, set by `UseAITaskAgentCore()` |
| `Observability.EnableTracing` | `bool` | `true` | Yes — process-wide `Telemetry.TracingEnabled`, set by `UseAITaskAgentCore()` |
| `Timeouts.DefaultPipelineTimeout` | `TimeSpan` | `00:10:00` | Yes — `PipelineOptions` |
| `Timeouts.DefaultStepTimeout` | `TimeSpan` | `00:01:00` | Yes — `PipelineOptions` |
| `Timeouts.DefaultToolTimeout` | `TimeSpan` | `-00:00:00.001` (`Timeout.InfiniteTimeSpan`: no limit) | Yes — opt-in limit per call of tools derived from `LlmTool` that set no `ExecutionTimeout`; zero or negative means no limit. On expiry the call fails with a `TimeoutException` returned to the model and the step goes on. Does not apply to MCP tools (`McpToolWrapper` implements `ITool`, not `LlmTool`): each of those calls is bounded by the server's `McpServerConfig.TimeoutSeconds` (30 by default) on every transport, `Stdio` included, and ends with the same kind of `TimeoutException` (on HTTP it is also the `HttpClient.Timeout`) |
| `Timeouts.StreamingActivityTimeout` | `TimeSpan` | `00:00:30` | No — `[Obsolete]`; use `LlmInferenceSettings.StreamingInactivityTimeoutSeconds` |
| `Conversation.MaxTokens` | `int` | `8192` | Yes — the transient `ConversationContext` registered in DI and the contexts `LlmPipelineContextFactory` creates take it; 4000 is only the fallback when no `AITaskAgentOptions` is available |
| `Conversation.UseBookmarks` | `bool` | `true` | Yes — the DI factory passes `config.Conversation`; constructing a `ConversationContext` by hand without `ConversationOptions` keeps the default |
| `Conversation.UseSlidingWindow` | `bool` | `true` | Yes — copied into every `LlmRequest` by `BaseLlmStep` |
| `Conversation.KeepFirstNMessages` | `int` | `2` | Yes — the DI factory passes `config.Conversation`; by hand without `ConversationOptions` it is 2 |
| `Conversation.SlidingWindowMaxTokens` | `int` | `8192` | Yes — copied into every `LlmRequest` by `BaseLlmStep` |
| `CircuitBreaker.FailureThreshold` | `int` | `5` | Yes — default of every LLM provider's breaker (`LlmCircuitBreakerRegistry`); 0 or less turns it off |
| `CircuitBreaker.OpenDurationSeconds` | `int` | `60` | Yes — same |
| `RateLimit.MaxTokens` | `int` | `100` | No |
| `RateLimit.RefillIntervalMs` | `int` | `1000` | No |
| `RateLimit.TokensPerRefill` | `int` | `10` | No |
| `Storage.Context.Type` / `.Directory` | `string` | `memory` / — | Yes — `IPipelineContextStorage` (see below) |
| `Storage.Conversation.Type` / `.Directory` | `string` | `memory` / — | Yes — `IConversationStorage` (see below) |

> [!WARNING]
> The options marked "No" are bound and readable through `IOptions<AITaskAgentOptions>`, but the
> framework does not act on them today. `RateLimit` in particular exists so that *you* can
> construct the corresponding primitive (see [Resilience](resilience.md)); setting it alone changes
> nothing. The sliding window *is* applied: `BaseLlmStep` copies
> `Conversation.UseSlidingWindow` / `SlidingWindowMaxTokens` into each `LlmRequest` (when the step
> runs under DI; otherwise `LlmRequest`'s own defaults, `true` / `8192`, apply) and every bundled
> provider trims the history with them. The token count is an estimate (about 4 characters per
> token). The window keeps the first `KeepFirstNMessages` messages and the last group (the last
> message, plus the `assistant(tool_calls)` message it answers) even over budget, and never sends an
> orphaned `tool` message. Size it to the model's context: a long tool loop with the 8192 default
> silently drops the intermediate tool results of the turn. With `UseSlidingWindow: false` the whole
> history is sent and `SlidingWindowMaxTokens` is ignored; exceeding the context then fails with the
> provider's error instead of silently losing messages.

All of these are classes with `init`-only properties: they are bound from configuration, not mutated at runtime.
To change them programmatically, supply the values through a configuration source (for example
`AddInMemoryCollection`) rather than `services.Configure<AITaskAgentOptions>(o => ...)`.

### Storage (`AITaskAgent:Storage`)

Chooses where suspended pipeline contexts and conversations are kept. Both default to memory, which
is what `AddAITaskAgent()` registered before the section existed.

```json
"AITaskAgent": {
  "Storage": {
    "Context":      { "Type": "file", "Directory": "data/contexts" },
    "Conversation": { "Type": "yaml", "Directory": "${APP_DATA}/conversations" }
  }
}
```

| Key | Values | Builds |
|---|---|---|
| `Context:Type` | `memory` (default), `file` | `InMemoryPipelineContextStorage`, `FilePipelineContextStorage(Directory)` |
| `Conversation:Type` | `memory` (default), `file`, `yaml` | `InMemoryConversationStorage`, `FileConversationStorage(Directory)`, `YamlFileConversationStorage(Directory)` |
| `*:Directory` | folder | Required by the file types, created if missing |

- The type is case-insensitive. A relative `Directory` is resolved against the current directory,
  and `${VAR}` is replaced by the environment variable as in any other value of the section.
- An unknown type, a file type without `Directory`, or a `Directory` whose `${VAR}` is not defined
  throw `InvalidOperationException` naming the key (`'AITaskAgent:Storage:Context:Type' is 'redis'
  ... Valid values: memory, file.`). Both storages are built in `UseAITaskAgent()`, so it fails at startup.
- Both are registered with `TryAddSingleton`: a storage you register yourself wins, before
  `AddAITaskAgent()` or after it, and the section is then not read.
- `Pipeline.ExecuteAsync` saves the context in `IPipelineContextStorage` when a run ends suspended
  and deletes it when a resumed run completes without error; without a registered storage it only
  logs a warning, and if `Save` fails the exception propagates.
- What the file context storage keeps, and which values it accepts, is described in
  [Human-in-the-Loop](human-in-the-loop.md#persisting-a-suspended-run).

### PipelineOptions

`PipelineOptions` (section name `"Pipeline"`, also available as the constant `PipelineOptions.SectionName`) carries the two timeouts the `Pipeline` singleton is
built with. `AddAITaskAgent()` seeds it from `AITaskAgent:Timeouts`:

| Property | Type | Default |
|----------|------|---------|
| `DefaultPipelineTimeout` | `TimeSpan` | 60 min (overwritten by `Timeouts`) |
| `DefaultStepTimeout` | `TimeSpan` | 30 min (overwritten by `Timeouts`) |

---

## Configuration binding notes

The framework binds configuration through `BindEx` / `GetEx`, which rebuild the section as a
`JToken` before deserializing with Newtonsoft.Json. Consequences worth knowing:

- Numeric-only child keys are reconstructed as a **JSON array**, so array syntax works as expected.
- Scalars are parsed to their natural type: `bool`, `int`/`long`, `decimal`, `double`, and finally
  `string`. Dates and time spans stay strings, which Newtonsoft converts when the target property is
  a `TimeSpan` (`"03:00:00"`) or `DateTimeOffset`/`DateTime` (ISO 8601); a `string` property such as
  `ApiVersion: "2024-10-21"` gets the value untouched.
- Only values that end up as strings get `${VAR}` expansion.
- `JObject`-typed members such as `LlmInferenceSettings.Options` accept arbitrary nested JSON.
- A numeric string is only parsed as a number when it round-trips unchanged: `"007"`, `"+5"` or `"1,2,3"` stay strings.

### Using the binder for your own options

The same binder is public (`AITaskAgent.Configuration`), so an application or extension can get the same behaviour for its own sections:

| Method | What it does |
|---|---|
| `services.ConfigureEx<T>(string sectionName)` / `services.ConfigureEx<T>(IConfigurationSection section)` | Registers `IOptions<T>` bound with `BindEx` (plus a change-token source, so `IOptionsMonitor<T>` sees reloads). `T` needs a parameterless constructor. |
| `section.BindEx(instance, sp?)` | Populates an existing object from the section. |
| `configuration.GetEx<T>(key?, sp?)` | Builds a new `T` from the section at `key` (or the whole configuration); `null` when the section does not exist. With `T` = `JToken`/`JObject`/`JArray` it returns the reconstructed JSON. |

When a service provider is passed, nested objects are created with `ActivatorUtilities.CreateInstance` (`DiContractResolver`), so classes with
constructor dependencies can be bound.

```csharp
services.ConfigureEx<MyFeatureOptions>("MyFeature");

MyFeatureOptions? direct = configuration.GetEx<MyFeatureOptions>("MyFeature");
```
