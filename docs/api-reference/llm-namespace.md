# LLM Namespace

`AITaskAgent.LLM.*`

> From v2 this code lives in the `AITaskAgent.Extensions.Llm` assembly, which depends on `AITaskAgent.Core` and is
> registered with `LlmExtension` (`AddAITaskAgentLlm()`, or `AddAITaskAgent()` for core plus LLM). Namespaces did not change.
> The conversation is no longer part of the base `PipelineContext`: it lives in `LlmPipelineContext` (below).

## Configuration model: provider × profile

There is no `LlmProviderConfig`, no `LlmProvidersConfig` and no `ILlmProviderResolver`. LLM
configuration is split along two axes:

- **`LlmProvider`** — *where* to call: connection details plus the catalogue of models available
  there, with their prices.
- **`LlmProfile`** — *which* model of which provider, its inference settings and a fallback chain.

What the model is told and given (system prompt, tools, skills) is not configuration: it is an **`LlmAgent`**, a profile
plus those, built in code or read from agent definition files. Every LLM step runs as an agent. See
[Configuration › Profiles and agents](../guides/configuration.md#profiles-and-agents).

`LlmEnvironment` is the root object, bound from `AITaskAgent:LlmProviders` and read via
`IOptions<LlmEnvironment>`.

### LlmEnvironment

<!-- snippet: signatures -->
```csharp
public sealed class LlmEnvironment : ILlmAgentResolver
{
    public Dictionary<string, LlmProvider> Providers { get; init; }  // case-insensitive keys
    public Dictionary<string, LlmProfile> Profiles { get; init; }    // AITaskAgent:LlmProviders:Profiles
    public Dictionary<string, LlmAgent> Agents { get; init; }        // agents of legacy Roles entries (see below)
    public string DefaultProfile { get; set; } = "default";
    public List<FallbackProviderSettings> FallbackProviders { get; init; } = [];
    public LlmProfileDefaults? ProfileDefaults { get; set; }          // AITaskAgent:LlmProviders:ProfileDefaults

    // ILlmAgentResolver
    public IReadOnlyList<string> Names { get; }
    public string DefaultName { get; }                                // DefaultProfile
    public bool TryGetProfile(string? name, out LlmProfile? profile);
    public bool TryGetAgent(string? name, out LlmAgent? agent);
    public LlmProfile GetProfile(string? name = null);               // throws InvalidOperationException when unknown
    public LlmAgent GetAgent(string? name = null);

    [Obsolete] public Dictionary<string, LlmRole> Roles { get; init; } // no longer filled from configuration
    [Obsolete] public string DefaultRole { get; set; }                  // forwards to DefaultProfile
    [Obsolete] public LlmRoleDefaults? RoleDefaults { get; set; }       // forwards to ProfileDefaults
}

public sealed class LlmProfileDefaults
{
    public LlmInferenceSettings? Inference { get; init; }
}

public class FallbackProviderSettings
{
    public string Provider { get; init; } = string.Empty;   // must be a key in Providers
    public string Model { get; init; } = string.Empty;
    public LlmInferenceSettings? Inference { get; init; }
}
```

`ProfileDefaults` is informative: when the configuration is bound its `Inference` is already merged into
every profile and fallback built from configuration. Precedence, lowest first: the provider's
`Inference`, `ProfileDefaults`, the profile's (or active fallback's) `Inference`, the agent's `InferenceOverrides`, and
what a step's `ConfigureRequest` hook writes. Levels merge key by key. A default applies only when the service of
the profile's provider declares that key in its schema (`ILlmService.Describe()`); profiles built in code do
not get the defaults.

The configuration keys `Roles`, `DefaultRole` and `RoleDefaults` are read as `Profiles`, `DefaultProfile` and
`ProfileDefaults` until 1.0, with a warning; each entry of `Roles` also gives an agent of its name in `Agents`, with
the entry's `SystemPrompt` and `Skills` (under `Profiles` those two are ignored, with a warning). `LlmEnvironmentMigrator.Migrate(JsonObject)` rewrites a file with the new keys. See
[Configuration › Profiles (formerly Roles)](../guides/configuration.md#profiles-formerly-roles). `LlmRole`,
`LlmRoleDefaults` and the members marked `[Obsolete]` carry diagnostic `AITASK001`.

**Source:** [LlmEnvironment.cs](../../AITaskAgent.Extensions.Llm/Configuration/LlmEnvironment.cs)

### LlmProvider

<!-- snippet: signatures -->
```csharp
public class LlmProvider
{
    public string? Name { get; init; }                         // the provider's key in configuration
    public string? BaseUrl { get; init; }
    public string? ApiKey { get; init; }
    public string? ApiVersion { get; init; }
    public LlmInferenceSettings? Inference { get; init; }
    public List<LlmModelSettings> Models { get; init; } = [];
    public required ILlmService Service { get; init; }
    public LlmCircuitBreakerSettings? CircuitBreaker { get; init; }   // per-provider circuit breaker overrides
    public IReadOnlySet<string>? InferenceKeys { get; init; }         // Inference keys the service's schema declares; null = unknown

    public decimal? CalculateCost(string? model, int? promptTokens, int? completionTokens, int? cachedPromptTokens = null);
}

public record LlmModelSettings(
    string Name,
    decimal? InputPricePerMillion,   // null = unknown: CalculateCost returns null
    decimal? OutputPricePerMillion,
    LlmInferenceSettings Inference,
    decimal? CachedInputPricePerMillion = null);   // null = cached tokens billed at InputPricePerMillion
```

Pricing lives on the provider, not in the `ILlmService`: every provider prices the same way and no
service ever receives the model catalogue. After each successful invocation whose service reported no cost,
`BaseLlmStep` calls `CalculateCost` and writes the value into `LlmResult.CostUsd`; a service that reports its own cost
(`claude-code` does) keeps it. The model is looked up
case-insensitively, first by the model the service reports and then by the requested one; cached
prompt tokens are clamped to the prompt tokens and billed at `CachedInputPricePerMillion`.

`Service` is resolved at binding time by matching the JSON `ServiceType` (defaulting to the
provider key) against the `Name` of each registered `ILlmService`: an exact match first; otherwise a
partial match is accepted only when it names a single service (with a warning), and several partial
matches or none are a binding error, raised the first time the environment is resolved (not at startup; see
[Extensions](extensions.md#llm-configuration-access)). `CircuitBreaker` overrides the global circuit breaker settings
for this provider; see [Resilience](../guides/resilience.md). `InferenceKeys` is filled at binding time from the
service's schema (`ILlmService.Describe()`); an agent's `InferenceOverrides` apply to the provider only for those keys,
and all of them apply when it is null (a provider built in code).

**Source:** [LlmProvider.cs](../../AITaskAgent.Extensions.Llm/Configuration/LlmProvider.cs)

### LlmProfile and LlmAgent

<!-- snippet: signatures -->
```csharp
public sealed record LlmProfile
{
    public string? Name { get; init; }
    public required LlmProvider Provider { get; init; }
    public required string Model { get; init; }
    public LlmInferenceSettings? Inference { get; init; }
    public IReadOnlyList<LlmFallback> Fallbacks { get; init; } = [];
}

public sealed record LlmAgent
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    public required LlmProfile Profile { get; init; }
    public string? SystemPrompt { get; init; }
    public string? PromptTemplate { get; init; }
    public IReadOnlyList<ITool> Tools { get; init; } = [];
    public IReadOnlyList<SkillDefinition> Skills { get; init; } = [];
    public IReadOnlyList<ITool> CommonTools { get; init; } = [];
    public IReadOnlyList<SkillDefinition> CommonSkills { get; init; } = [];
    public LlmInferenceSettings? InferenceOverrides { get; init; }

    public static LlmAgent FromProfile(LlmProfile profile);   // an agent that is only a model
    public LlmAgent WithCommon(IEnumerable<ITool>? tools, IEnumerable<SkillDefinition>? skills);   // adds to CommonTools/CommonSkills the names not there yet
    public IReadOnlyList<ITool> ComposeTools(IEnumerable<ITool>? stepTools);                     // common + agent's + step's, one per name, the later winning
    public IReadOnlyList<SkillDefinition> ComposeSkills(IEnumerable<SkillDefinition>? stepSkills);
    public static string? ComposeSystemPrompt(string? agentPrompt, string? stepPrompt);          // agent's first, a blank line, then the step's
    public LlmInferenceSettings? InferenceFor(LlmProvider provider, LlmInferenceSettings? configured);   // InferenceOverrides over configured
}

public record LlmFallback(
    string Model,
    LlmProvider Provider,
    LlmInferenceSettings? Inference = null);
```

A profile bound from configuration that declares no `Fallbacks` takes those of `FallbackProviders`; a profile built in code has
only the ones you give it.
`BaseLlmStep` walks the chain through `IFallbackable.SwitchToNextFallback`, rewinding the
conversation to its initial bookmark on each switch. It only switches when the error's
`OriginalException` is an `LlmProviderException`, and refuses a fallback whose `Model` or
`Provider.Service` did not resolve.

**Source:** [LlmProfile.cs](../../AITaskAgent.Extensions.Llm/Configuration/LlmProfile.cs),
[LlmAgent.cs](../../AITaskAgent.Extensions.Llm/Configuration/LlmAgent.cs)

### LlmInferenceSettings

A strongly-typed facade over a raw `JObject`. The typed properties are the parameters every vendor
understands; anything vendor-specific travels in `Options` and is read back with `GetOption<T>`.

<!-- snippet: signatures -->
```csharp
public record LlmInferenceSettings
{
    public JObject Options { get; init; } = [];   // single source of truth

    public float? Temperature { get; init; }
    public float? TopP { get; init; }
    public int? MaxTokens { get; init; }
    public bool UseStreaming { get; init; }       // default false
    public bool JsonSupport { get; init; }        // default false
    public bool ToolSupport { get; init; }        // default true
    public IList<string>? Stop { get; init; }
    public bool UseMaxCompletionTokens { get; init; }          // default false
    public int? RequestTimeoutSeconds { get; init; }
    public int? StreamingInactivityTimeoutSeconds { get; init; }

    public T? GetOption<T>(string key);           // case-insensitive
}
```

<!-- snippet: context
LlmRequest request = null!;
-->
```csharp
using Newtonsoft.Json.Linq;

// Inside an ILlmService implementation:
var topK = request.GetOption<int?>("TopK");
// GetOption reads only the top-level keys of Options: a nested value is read through its parent object.
var thinkingBudget = request.GetOption<JObject>("ThinkingConfig")?["ThinkingBudget"]?.Value<int?>()
    ?? request.GetOption<int?>("ThinkingBudget");
```

Configuration mirrors that split:

```json
{
  "Profiles": {
    "default": {
      "Provider": "Gemini",
      "Model": "gemini-2.5-flash",
      "Inference": {
        "Temperature": 0.7,
        "UseStreaming": true,
        "Options": {
          "ThinkingConfig": { "IncludeThoughts": true, "ThinkingBudget": 2048 }
        }
      }
    }
  }
}
```

**Source:** [LlmInferenceSettings.cs](../../AITaskAgent.Extensions.Llm/Configuration/LlmInferenceSettings.cs)

---

## BaseLlmStep

Base class for LLM-powered steps. It is constructed from an `LlmAgent`, not from an `ILlmService` — the service comes
from the provider of the agent's profile (or from the active fallback).

<!-- snippet: signatures -->
```csharp
public abstract partial class BaseLlmStep(
    string name,
    LlmAgent agent,
    Type inputType,
    Type outputType,
    string prompt,
    string? systemPrompt = null) : StepBase(name, inputType, outputType), IFallbackable
{
    public const string SummarizedToolResultMetadataKey = "toolResultSummarized";

    public int MaxToolIterations { get; set; } = 5;
    public LlmAgent Agent { get; }
    public virtual IList<ITool> Tools { get; set; } = [];               // the step's own
    public virtual IList<SkillDefinition> Skills { get; set; } = [];    // the step's own
    public IReadOnlyList<ITool> EffectiveTools { get; }                // common + agent's + step's, one per name
    public IReadOnlyList<SkillDefinition> EffectiveSkills { get; }
    public int SkillIndexMaxCharacters { get; set; } = SkillPrompt.DefaultIndexMaxCharacters;   // 4000
    public virtual List<ITagHandler> TagHandlers { get; init; } = [];
    public virtual ToolResultRetention? ToolResultRetention { get; set; }   // null: AITaskAgentOptions.Conversation's
    public string? SystemPrompt { get; set; }
    public virtual string? Prompt { get; set; }                        // agent.PromptTemplate when the prompt is blank
    public override Type? RequiredContext => typeof(LlmPipelineContext);

    // Resolved for the active engine (the agent's profile, or the current fallback) of this execution
    protected ILlmService GetLlmService(PipelineContext context);
    protected string GetModel(PipelineContext context);
    protected LlmProvider GetProvider(PipelineContext context);
    protected LlmInferenceSettings GetInference(PipelineContext context);

    protected virtual Task<string?> BuildUserMessageAsync(IStepResult input, PipelineContext context);
    protected virtual Task<string?> BuildSystemMessageAsync(IStepResult input, PipelineContext context);
    protected virtual ConversationContext GetConversationContext(PipelineContext context);
    protected virtual void AddConversationToContext(PipelineContext context, ConversationContext conversation, ILlmStepResult result);
    protected virtual Task<LlmRequest> BuildLlmRequestAsync(IStepResult input, PipelineContext context, ConversationContext conversation, CancellationToken cancellationToken);
    protected virtual LlmRequest ConfigureLlmRequest(LlmRequest request, PipelineContext context);
    protected virtual Task<(IStepResult? Result, string? Error)> ParseLlmResponseAsync(LlmResult response, PipelineContext context);
    public void SetAgent(LlmAgent newAgent);
    [Obsolete] protected internal void SetRole(LlmRole newRole);   // SetAgent(newRole.ToAgent())

    // Hooks (inherited from StepBase) take an LlmStepHooks: see the Hooks section below
}

public class BaseLlmStep<TIn, TOut>(
    string name,
    LlmAgent agent,
    string prompt,
    string? systemPrompt = null) : BaseLlmStep(name, agent, typeof(TIn), typeof(TOut), prompt, systemPrompt), IStep<TIn, TOut>
    where TIn : IStepResult
    where TOut : ILlmStepResult;
```

`ParseLlmResponseAsync` receives the `LlmResult`, not a bare response. `SetAgent` exists for steps built before their
agent is known (`YamlLlmStep` calls it once its configuration has been populated). It replaces the agent only: the step's
`Tools`, `Skills` and `SystemPrompt` are its own and are combined with the agent's on every turn (see
[Configuration › Profiles and agents](../guides/configuration.md#profiles-and-agents)).

`BaseLlmStep` declares `RequiredContext => typeof(LlmPipelineContext)`: running it with a base `PipelineContext` fails
before the first step runs. `GetConversationContext` reads the conversation through `context.AsLlmContext(Name)`.

<!-- snippet: context
LlmAgent agent = null!;
string userPrompt = "What time is it?";

class GetTimeTool : LlmTool
{
    public override string Name => "get_time";
    public override string Description => "Returns the current time.";
    protected override BinaryData ParametersSchema => BinaryData.FromString("{\"type\":\"object\",\"properties\":{}}");
    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
        => Task.FromResult(DateTime.Now.ToString("O"));
}
-->
```csharp
// agent: an LlmAgent; GetTimeTool: an LlmTool of your own (as in Samples/SimpleChatDemo)
var step = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>("Chat", agent, userPrompt)
{
    Tools = [new GetTimeTool()]
};
```

**Source:** [BaseLlmStep.cs](../../AITaskAgent.Extensions.Llm/Steps/BaseLlmStep.cs)

---

## Models

### LlmRequest

`LlmRequest` inherits from `LlmInferenceSettings`, so `Temperature`, `MaxTokens`, `UseStreaming`,
`Options` and `GetOption<T>` are all available on it directly.

<!-- snippet: signatures -->
```csharp
public sealed record LlmRequest : LlmInferenceSettings
{
    public required ConversationContext Conversation { get; init; }
    public required string Model { get; init; }

    public bool UseSlidingWindow { get; init; } = true;
    public int SlidingWindowMaxTokens { get; init; } = 8192;
    public int MessageMaxTokens { get; init; } = 8192;

    public string? SystemPrompt { get; init; }
    public ResponseFormatOptions? ResponseFormat { get; init; }
    public string? User { get; init; }
    public IList<ToolDefinition>? Tools { get; init; }

    public string? BaseUrl { get; init; }
    public string? ApiKey { get; init; }
    public string? ApiVersion { get; init; }

    public LlmRequest Copy();
}
```

There is no `Profile` property. Connection data is copied onto the request by the step, so an
`ILlmService` is stateless with respect to configuration.

**Source:** [LlmRequest.cs](../../AITaskAgent.Extensions.Llm/Models/LlmRequest.cs)

### LlmResult

What `ILlmService.InvokeAsync` returns: the whole call, including every candidate and the error
state. It implements the Result pattern — provider failures come back as `Error`/`IsRetriable`
rather than as exceptions.

<!-- snippet: signatures -->
```csharp
public sealed class LlmResult
{
    public IReadOnlyList<LlmResponse> Candidates { get; init; } = [];

    public int? TokensUsed { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public int? ReasoningTokens { get; init; }
    public int? CachedPromptTokens { get; init; }
    public decimal? CostUsd { get; internal set; }   // the service's own, else filled by BaseLlmStep from the provider's prices
    public string? Model { get; init; }
    public object? NativeResponse { get; init; }

    public Exception? Error { get; init; }
    public bool IsRetriable { get; init; }
    public bool IsSuccess => Error == null;

    // Shortcuts to the first candidate
    public string Content { get; }
    public string? Reasoning { get; }
    public FinishReason? FinishReason { get; }
    public List<ToolCall>? ToolCalls { get; }

    public static LlmResult Success(
        IReadOnlyList<LlmResponse> candidates,
        int? tokensUsed = null, int? promptTokens = null, int? completionTokens = null,
        decimal? costUsd = null, string? model = null, object? nativeResponse = null,
        int? reasoningTokens = null, int? cachedPromptTokens = null);

    public static LlmResult Failure(Exception error, bool isRetriable);
}
```

**Source:** [LlmResult.cs](../../AITaskAgent.Extensions.Llm/Models/LlmResult.cs)

### LlmResponse

`LlmResponse` is now **one candidate**, not the whole response. `LlmChoice` no longer exists.

<!-- snippet: signatures -->
```csharp
public sealed record LlmResponse
{
    public int Index { get; init; }
    public required string Content { get; init; }
    public string? Reasoning { get; init; }
    public FinishReason? FinishReason { get; init; }
    public string? RawFinishReason { get; init; }
    public List<ToolCall>? ToolCalls { get; init; }
    public string? ToolLoopStopMessage { get; init; }   // set when the step cut its tool loop
}
```

**Source:** [LlmResponse.cs](../../AITaskAgent.Extensions.Llm/Models/LlmResponse.cs)

### LlmStreamChunk

<!-- snippet: signatures -->
```csharp
public sealed class LlmStreamChunk
{
    public required string Delta { get; init; }
    public bool IsThinking { get; init; }
    public bool IsComplete { get; init; }
    public FinishReason? FinishReason { get; init; }
    public string? RawFinishReason { get; init; }
    public int? TokensUsed { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public int? ReasoningTokens { get; init; }
    public int? CachedPromptTokens { get; init; }
    public IReadOnlyList<ToolCallUpdate>? ToolCallUpdates { get; init; }
    public int ChoiceIndex { get; init; }
    public object? NativeChunk { get; init; }
}
```

### ToolCall / ToolDefinition

<!-- snippet: signatures -->
```csharp
public sealed record ToolCall
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Arguments { get; init; }   // JSON string
    public NativeObject? Native { get; init; }        // [JsonIgnore]
}

public sealed record ToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string ParametersJsonSchema { get; init; }   // JSON Schema as a string
    public NativeObject? Native { get; init; }
}
```

`ToolDefinition` carries the schema as a **string**, not as an anonymous object.

### FinishReason

<!-- snippet: signatures -->
```csharp
public enum FinishReason { Streaming, Stop, Length, ToolCalls, ContentFilter, Other }
```

`FinishReasonExtensions.Parse(string?)` returns `(FinishReason, string? Raw)`; `Raw` is non-null
only for `Other`, preserving the provider's original string.

### ILlmService

<!-- snippet: signatures -->
```csharp
// namespace AITaskAgent.LLM.Abstractions
public interface ILlmService
{
    string Name { get; }    // matched against the provider's ServiceType
    Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default);
    IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default);
    int EstimateTokenCount(string text);
    int GetMaxContextTokens(string? model = null);

    // Default implementations
    LlmProviderDescription Describe() => LlmProviderDescription.Generic;
    Task<LlmModelList> ListModelsAsync(LlmModelListRequest request, CancellationToken cancellationToken = default);   // fails: NotSupported
}

// namespace AITaskAgent.LLM.Configuration
public sealed record LlmProviderDescription(JsonSchema Schema, bool CanListModels = false, bool AllowsCustomModel = true);
```

`Describe()` publishes the JSON Schema of a provider entry that uses the service; the framework validates
the configuration against it when it binds `AITaskAgent:LlmProviders`. See
[Custom LLM Providers](../extensibility/custom-llm-providers.md).

### Model listing

<!-- snippet: signatures -->
```csharp
public sealed record LlmModelInfo(
    string Name,
    string? DisplayName = null,
    int? ContextWindow = null,
    decimal? InputPricePerMillion = null,
    decimal? OutputPricePerMillion = null,
    decimal? CachedInputPricePerMillion = null);

public sealed record LlmModelList(IReadOnlyList<LlmModelInfo> Models, string Source);   // Source: "api" or "builtin"
```

`ListModelsAsync` receives an `LlmModelListRequest` (provider name, `BaseUrl`, `ApiKey`, `ApiVersion`,
`Options`, optional `Handler` and `Timeout`) and fails with `LlmModelListException`, whose `Code` is one of
`models_not_supported`, `models_no_key`, `models_bad_config`, `models_unauthorized`, `models_unreachable`
or `models_failed`. Fields other than `Name` are filled only when the provider's API returns them.

### Message and attachments

<!-- snippet: signatures -->
```csharp
public sealed record Message
{
    public required string Role { get; init; }            // "system", "user", "assistant", "tool"
    public string? Content { get; init; }
    public string? Name { get; init; }
    public string? ToolCallId { get; init; }
    public List<ToolCall>? ToolCalls { get; init; }
    public IReadOnlyList<MessageAttachment>? Attachments { get; init; }   // images / PDFs of a user message
    public Dictionary<string, object?> Metadata { get; init; } = [];
    public NativeObject? Native { get; init; }
}
```

`MessageAttachment` (`Kind`: `Image` or `Pdf`, `MediaType`, `DataBase64`, `Name`) is described in
[Attachments](../guides/attachments.md).

---

## Step Results

<!-- snippet: signatures -->
```csharp
public interface ILlmStepResult : IStepResult
{
    string AssistantMessage { get; set; }
    decimal? CostUsd { get; }
    FinishReason? FinishReason { get; }
    string? Model { get; }
    int? TokensUsed { get; }
    string GetAssistantMessageOrDefault(string? defaultMessage = null);
}

public interface ILlmStepResult<T> : ILlmStepResult, IStepResult<T> { }
```

| Class | Value | Notes |
|-------|-------|-------|
| `LlmStepResult` | `object?` | Adds `Reasoning` and `ToolLoopStopMessage` on top of `ILlmStepResult` |
| `LlmStepResult<T>` | `T` | Typed variant |
| `LlmStringStepResult` | `string` | Adds `Content` and `ToolCalls`; valid when either is present |
| `LlmIntentionResult` | `Intention` | Produced by `IntentionAnalyzerStep`, consumed by `RouterStep` |
| `LlmJsonStepResult` | `JToken` | `LlmStepResult<JToken>` plus `Schema` (`JsonSchema?`); validates with `JsonStepResult.Validate`. Produced by `YamlLlmStep` when it has an `outputSchema` |

---

## Tool Base Class

<!-- snippet: signatures -->
```csharp
public abstract class LlmTool : ITool, IDisplayable
{
    public const string ParametersDataKey = "parameters";   // keys used in the tool events' AdditionalData
    public const string ResultDataKey = "result";

    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual string? UsageGuidelines => null;
    public virtual bool IsReadOnly => false;
    public virtual TimeSpan? ExecutionTimeout { get; set; }   // null: AITaskAgent:Timeouts:DefaultToolTimeout

    // IDisplayable: templates of the text shown in ToolStartedEvent.Display / ToolCompletedEvent.Display
    public virtual string? DisplayStart { get; set; }
    public virtual string? DisplayEnd { get; set; }

    protected abstract BinaryData ParametersSchema { get; }
    public virtual ToolDefinition GetDefinition();

    // Text that replaces a result in the conversation when tool results are kept summarized (ToolResultRetention.Summarize)
    public virtual string SummarizeResult(string argumentsJson, string result);
    public static string DefaultResultSummary(string toolName, string? argumentsJson, string? result,
        int maxArguments = 200, int maxStart = 200);

    // Template Method: ExecuteAsync (not virtual) handles traces, metrics and tool.* events
    public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName,
        ILogger logger, CancellationToken cancellationToken = default);

    protected abstract Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken);

    protected virtual void EnrichActivityBefore(Activity? activity, string argumentsJson, PipelineContext context);
    protected virtual void EnrichActivityAfter(Activity? activity, string result, PipelineContext context);
    protected virtual ToolStartedEvent EnrichStartedEvent(ToolStartedEvent baseEvent, string argumentsJson, PipelineContext context);
    protected virtual ToolCompletedEvent EnrichCompletedEvent(ToolCompletedEvent baseEvent, string result, PipelineContext context);
}
```

`ExecutionTimeout` limits one call to the tool; when it fires the call fails with a `TimeoutException` that
the tool loop returns to the model as the call's error (the step is not cancelled). Zero, a negative value or
`Timeout.InfiniteTimeSpan` means no limit; a tool that ignores its cancellation token is not cut.

`LlmTool` implements `ITool` and `IDisplayable` — it is not an `IEnrichable`. `DisplayStart` / `DisplayEnd` are the templates of
`ToolStartedEvent.Display` / `ToolCompletedEvent.Display`; see [Display text](observability-namespace.md#display-text).

**Source:** [LlmTool.cs](../../AITaskAgent.Extensions.Llm/Tools/Base/LlmTool.cs)

### Registry

<!-- snippet: signatures -->
```csharp
public sealed class AvailableTools : ITools
{
    public static AvailableTools Instance { get; }

    public AvailableTools();
    public AvailableTools(IEnumerable<ITool> tools);

    public void Register(ITool tool);
    public ITool? GetTool(string name);
    public IReadOnlyList<ITool> GetTools(params string[] names);
    public IReadOnlyList<ITool> GetAllTools(string? moduleName = null);
}
```

`AvailableTools` replaces `ToolRegistry`; `ITools` replaces `IToolRegistry`. Keys are
case-insensitive, and `GetAllTools(moduleName)` filters by the assembly name declaring the tool.

---

## LlmPipelineContext

The context LLM steps require. It extends the base `PipelineContext` with the conversation.

<!-- snippet: signatures -->
```csharp
// namespace AITaskAgent.LLM.Conversation.Context
public record LlmPipelineContext : PipelineContext, IPersistableContextState   // the conversation is saved with a suspended run
{
    public LlmPipelineContext(IEventChannel? eventChannel = null);
    public LlmPipelineContext(IEventChannel? eventChannel, IServiceProvider serviceProvider);

    public ConversationContext Conversation { get; init; }
    public override LlmPipelineContext CloneForBranch();   // clones the conversation

    public static LlmPipelineContext From(PipelineContext context, string? requester = null);
}

public static class LlmPipelineContextExtensions
{
    public static LlmPipelineContext AsLlmContext(this PipelineContext context, string? requester = null);
}

public class LlmPipelineContextFactory(
    IEventChannel? eventChannel,
    IServiceProvider serviceProvider,
    IPipelineContextStorage storage) : PipelineContextFactory(eventChannel, serviceProvider, storage)
{
    public static LlmPipelineContext Create(
        ConversationContext? conversation = null,
        IEnumerable<Func<IProgressEvent, CancellationToken, Task>>? subscribers = null);

    // The stored conversation with that id (IConversationStorage), or a new empty one with it
    public static Task<LlmPipelineContext> CreateForConversationAsync(
        IServiceProvider services,
        string conversationId,
        IEnumerable<Func<IProgressEvent, CancellationToken, Task>>? subscribers = null,
        CancellationToken cancellationToken = default);
}
```

`AddAITaskAgent()` / `AddAITaskAgentLlm()` register `LlmPipelineContextFactory` as the `PipelineContextFactory`, so the context a pipeline gets by
default is already an `LlmPipelineContext`. `AsLlmContext` (and `From`) throw `InvalidOperationException` with a message that names the
requesting step and the actual context type when the context is not an LLM one. A parallel branch gets a clone with its own conversation, so
concurrent branches never write into each other.

**Source:** [LlmPipelineContext.cs](../../AITaskAgent.Extensions.Llm/Conversation/Context/LlmPipelineContext.cs)

---

## ConversationContext

<!-- snippet: signatures -->
```csharp
public sealed class ConversationContext(
    int maxTokens = 4000,
    Func<string, int>? tokenCounter = null,
    ILogger<ConversationContext>? logger = null,
    ConversationOptions? conversationOptions = null)   // KeepFirstNMessages, UseBookmarks
{
    public string ConversationId { get; init; }
    public MessageHistory History { get; }
    public Dictionary<string, object?> Metadata { get; init; }
    public DateTime StartedAt { get; init; }
    public DateTime LastActivityAt { get; set; }

    public ConversationContext AddUserMessage(string content);
    public ConversationContext AddUserMessage(string content, IReadOnlyList<MessageAttachment>? attachments = null);
    public ConversationContext AddAssistantMessage(string content);
    public ConversationContext AddSystemMessage(string content);
    public ConversationContext AddToolMessage(string toolCallId, string content);
    public ConversationContext AddAssistantMessageWithToolCalls(IEnumerable<ToolCall> toolCalls, string? content = null);
    public ConversationContext ReplaceMessage(int index, Message message);
    public void AddMessage(Message message);

    public string CreateBookmark();
    public void RestoreBookmark(string bookmark);

    public List<Message> GetMessagesForRequest(
        int? maxTokens = null,
        string? fromBookmark = null,
        bool useSlidingWindow = true);

    public ConversationContext Clone();
}
```

**Source:** [ConversationContext.cs](../../AITaskAgent.Extensions.Llm/Conversation/Context/ConversationContext.cs)

---

## LLM Steps

| Class | Description |
|-------|-------------|
| `BaseLlmStep<TIn, TOut>` | Generic typed LLM step (there is no `LlmStep<TIn, TOut>`) |
| `TemplateLlmStep<TIn, TOut>` | Prompts rendered from templates, stateful conversation |
| `StatelessTemplateLlmStep<TIn, TOut>` | Same, with an isolated conversation per invocation |
| `IntentionAnalyzerStep<TIn>` | Classifies input into one of a list of `IntentionOption` |
| `RouterStep` | `SwitchStep<IRouterResult>` that routes by the analyzed intention |
| `YamlLlmStep` | Declarative LLM step (tag `LlmStep`) created by the step registry from YAML; implements `IJsonSchemaStep`, resolves its agent (`profileName`, or the default profile) from `LlmEnvironment`, then from the `ILlmAgentResolver` registered in DI, after its configuration is populated, and fails while the pipeline is built if the name does not exist |

<!-- snippet: signatures -->
```csharp
public class TemplateLlmStep<TIn, TOut> : BaseLlmStep<TIn, TOut>
    where TIn : IStepResult
    where TOut : ILlmStepResult
{
    public TemplateLlmStep(
        string name,
        LlmAgent agent,
        ITemplateProvider? templateProvider = null,
        IList<string>? tools = null,          // the step's own tool NAMES, resolved via AvailableTools.Instance
        string? promptTemplateString = null,   // defaults to agent.PromptTemplate ?? "{name}_prompt.md"
        string? systemTemplateString = null);  // defaults to none when the agent has a SystemPrompt, else "{name}_system.md"
}

public sealed class RouterStep(
    string name,
    Dictionary<string, IStep> routes,     // matched case-insensitively
    IStep? defaultRoute = null)
    : SwitchStep<IRouterResult>(name), IRouterOptions;
```

## Hooks

`BaseLlmStep` is `[HooksType(typeof(LlmStepHooks))]`: its `Hooks` property takes an `LlmStepHooks`, the generic
`StepHooks` plus these slots (namespace `AITaskAgent.LLM.Steps`):

<!-- snippet: signatures -->
```csharp
public record LlmStepHooks : StepHooks
{
    public HookAround<BuildMessageArgs, string?>? BuildUserMessage { get; init; }
    public HookAround<BuildMessageArgs, string?>? BuildSystemMessage { get; init; }
    public Func<ConfigureRequestArgs, LlmRequest>? ConfigureRequest { get; init; }
    public HookAround<ParseResponseArgs, (IStepResult? Result, string? Error)>? ParseResponse { get; init; }
    public Func<SelectConversationArgs, Task>? SelectConversation { get; init; }
    public Func<ConversationCreatedArgs, Task>? OnConversationCreated { get; init; }
    public Func<ToolLimitArgs, Task<ToolLimitDecision>>? OnToolLimit { get; init; }
}
```

When each slot runs, and an example, are in [LLM Steps](../guides/llm-steps.md#hooks); the hook model as a
whole is in [Hooks and Validators](../guides/hooks-and-validators.md).

## Streaming tags

`AITaskAgent.LLM.Streaming` holds the in-text action tags: `ITagHandler`, `TagHandlerBase`,
`ITagProgressAware`, `StreamingTagParser` and the built-in `RequestUserInputTagHandler`. Handlers are
registered per step in `BaseLlmStep.TagHandlers`. See [Tag Handlers](../guides/tag-handlers.md).

---

## Prompt Templates

`ITemplateEngine`/`JsonTemplateEngine` were replaced by `ITemplateRendered`/`TinyTemplateRendered`.
Formatting is done with pipes rather than the old `{{X:format}}` syntax:

```text
{{ input.title }}
{{ input.items | json }}
{{ input.name | upcase }}
{{ context.mykey | default "none" }}
{{ include 'partials/header.md' }}
```

Built-in filters: `json`, `yaml`, `upcase`, `downcase`, `capitalize`, `strip` / `strip_newlines`,
`date`, `default`, `csv`, `size`. Filters chain left to right (`{{ name | strip | upcase }}`), each on the
previous one's text; `default` also applies when the value is missing; an unknown filter leaves the value as it
is and, when the renderer has a logger, logs a warning.

<!-- snippet: signatures -->
```csharp
public sealed class FileTemplateProvider(
    string folderPath,
    ITemplateRendered? templateEngine = null,   // falls back to TinyTemplateRendered
    bool enableCache = true,
    TimeSpan? ttl = null,
    long? maxCacheSizeBytes = null,
    bool validateTemplates = false) : ITemplateProvider;
```

Both the code-first path (`TemplateLlmStep`) and the declarative one (`YamlLlmStep`) render through
the shared helper `PromptTemplateResolver`, so the template surface is identical:

<!-- snippet: signatures -->
```csharp
public static class PromptTemplateResolver
{
    public static string Resolve(
        string? rawPrompt,
        IStepResult input,
        PipelineContext context,
        ITemplateProvider? templateProvider = null,
        IEnumerable<KeyValuePair<string, object?>>? variables = null);
}
```

The model exposed to templates is `Input` (the step input's `Value`, as `{{ input.x }}`) and
`Context` (pipeline metadata merged with step variables, as `{{ context.key }}`). Keys are
lowercased; step variables win over pipeline metadata on collision.

**Source:** [PromptTemplateResolver.cs](../../AITaskAgent.Extensions.Llm/Support/PromptTemplateResolver.cs)
