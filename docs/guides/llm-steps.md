# LLM Steps

## Overview

LLM steps interact with Large Language Models. They support:
- Automatic retry with conversation bookmarks
- Tool execution
- JSON response parsing
- Streaming
- Provider fallback

Every LLM step runs as an `LlmAgent`: a model profile (`LlmProfile`: the provider, which carries the
`ILlmService`, the model, the inference settings and the fallback chain) plus what the model is told and given
(instructions, user prompt template, tools, skills). See [Profiles and agents](configuration.md#profiles-and-agents).

## BaseLlmStep

<!-- snippet-context: tools
public abstract class StubTool : LlmTool
{
    public override string Name => GetType().Name;
    public override string Description => "Stub tool.";
    protected override BinaryData ParametersSchema => BinaryData.FromString("{}");
    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
        => Task.FromResult("");
}
public class SearchTool : StubTool;
public class CalculatorTool : StubTool;
public class WebSearchTool : StubTool;
public class DatabaseQueryTool : StubTool;
-->

<!-- snippet: signatures -->
```csharp
public class BaseLlmStep<TIn, TOut>(
    string name,
    LlmAgent agent,
    string prompt,
    string? systemPrompt = null)
    where TIn : IStepResult
    where TOut : ILlmStepResult
```

<!-- snippet: with tools -->
<!-- snippet: context
LlmEnvironment env = null!;
-->
```csharp
var agent = env.GetAgent("default");

var llmStep = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>(
    name: "AnalyzeText",
    agent: agent,
    prompt: "Analyze the sentiment of the last user message.",
    systemPrompt: "You are an analyst.")
{
    Tools = [new SearchTool(), new CalculatorTool()],
    MaxToolIterations = 5,
    MaxRetries = 3
};
```

### Constructor Parameters

| Parameter | Type | Description |
|-----------|------|-------------|
| `name` | `string` | Step identifier; also the key under which the result is cached |
| `agent` | `LlmAgent` | The agent the step runs as: its profile, instructions, tools and skills (the rules are in [Profiles and agents](configuration.md#profiles-and-agents)) |
| `prompt` | `string` | User message, sent **verbatim**: `BaseLlmStep` renders no template, so `{{ input }}` would reach the model literally. Use `TemplateLlmStep` (or override `BuildUserMessageAsync`) to render one. When blank, the agent's `PromptTemplate` is used |
| `systemPrompt` | `string?` | The step's own part of the system prompt, after the agent's |

### Notable properties

| Property | Default | Description |
|----------|---------|-------------|
| `Tools` | `[]` | The step's own tools; the model is offered them with the agent's and the common ones (`EffectiveTools`) |
| `MaxToolIterations` | `5` | Tool-calling round trips before aborting |
| `TagHandlers` | `[]` | `ITagHandler` instances for in-text action tags (e.g. `<write_file>`); scanned in every response, streamed or not, reasoning or content. See [Tag Handlers](tag-handlers.md) |
| `SystemPrompt` / `Prompt` | from ctor | Mutable after construction |
| `MaxRetries` | `3` | Inherited from `StepBase` |

### How a step combines its agent

The step's own tools, skills and system prompt are combined with those of its agent on every turn: the system prompt is
the agent's, a blank line and the step's; tools and skills are the common ones, the agent's and the step's, one per name,
the step's winning; inference is the profile's, with the agent's overrides on top. The rules, and how to migrate from
`LlmRole`, are in [Profiles and agents](configuration.md#profiles-and-agents).

## TemplateLlmStep

Renders prompts through a template engine, with step-scoped variables.

<!-- snippet: signatures TemplateLlmStep -->
```csharp
public TemplateLlmStep(
    string name,
    LlmAgent agent,
    ITemplateProvider? templateProvider = null,
    IList<string>? tools = null,
    string? promptTemplateString = null,
    string? systemTemplateString = null);
```

<!-- snippet: context
LlmAgent agent = null!;
-->
```csharp
var step = new TemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
    name: "TemplatedAnalysis",
    agent: agent,
    tools: ["web_search"],
    promptTemplateString: "Analyze the following data: {{ input }}\nFocus on: {{ context.focus }}",
    systemTemplateString: "You are a data analyst.");

step.SetVariable("focus", "trends");
```

When `promptTemplateString` / `systemTemplateString` are omitted they default to the template
**names** `agent.PromptTemplate ?? "{name}_prompt.md"` and `"{name}_system.md"` (the last only when the agent has no system prompt), resolved by the
provider. Without a `templateProvider` those defaults are rendered as inline text, so the model
receives the literal string `"{name}_prompt.md"`: pass the template strings explicitly in that case.
In `TemplateLlmStep` the `tools` argument is a list of tool **names**, resolved through
`AvailableTools.Instance`; an unknown name is left out with a warning on the step's first run. Names
are the step's own tools, offered with the agent's and the common ones; without names (`null`) the step has none of its own. `YamlLlmStep` resolves names from the service
provider (its `ITool` services, then its `ITools`, then the `ToolAlias` services) and throws `InvalidOperationException` for
an unknown one (see [Tools](tools.md)). Known limitation: the `ITools` service `AddAITaskAgent()` registers is that same
process-wide `AvailableTools.Instance`, so with two providers in one process a tool registered by either one is found.

### The template model

Prompts are rendered against a two-property model:

| Expression | Resolves to |
|------------|-------------|
| `{{ input }}` | The step input's `Value` |
| `{{ input.someproperty }}` | A property of that value |
| `{{ context.mykey }}` | Pipeline `Metadata` merged with step variables (variables win) |

Keys are matched case-insensitively. Formatters are **pipes**:

```
{{ input | json }}
{{ input.items | yaml }}
{{ context.name | upcase }}
{{ context.total | default "0" }}
{{ context.total ?? 0 }}
```

`default` replaces a value that is missing, null or empty. A key that does not resolve and has neither
a `default` filter nor a `?? fallback` renders empty, and a warning is logged.

Available filters: `json`, `yaml`, `upcase`, `downcase`, `capitalize`, `strip`, `date`, `default`,
`csv`, `size`. The engine also supports `{{ include 'path' }}`, the legacy `@[path]` include form,
and `{{# comments #}}`.

> [!IMPORTANT]
> The old `{{X:format}}` formatter syntax is gone — formatters are pipes. So are the old type
> names: the engine interface is `ITemplateRendered` (implementation `TinyTemplateRendered`), not
> `ITemplateEngine` / `JsonTemplateEngine`. `AddAITaskAgent()` registers
> `ITemplateRendered → TinyTemplateRendered`.

### FileTemplateProvider

<!-- snippet: signatures -->
```csharp
public sealed class FileTemplateProvider(
    string folderPath,
    ITemplateRendered? templateEngine = null,   // falls back to TinyTemplateRendered
    bool enableCache = true,
    TimeSpan? ttl = null,                       // default 5 minutes
    long? maxCacheSizeBytes = null,             // default 1 MB
    bool validateTemplates = false)             // throw when a template is missing
    : ITemplateProvider
```

Templates are `.md` files under `folderPath`. The provider **appends `.md`** to the name it is
given: `GetTemplate("Analyze_prompt")` reads `Analyze_prompt.md`. A name that already ends in `.md`
is used as is, so `TemplateLlmStep`'s default names (`"{name}_prompt.md"`, `"{name}_system.md"`)
resolve to `{name}_prompt.md` and `{name}_system.md`. Paths that escape `folderPath` are rejected.

The provider keeps an LRU + TTL + size-bounded cache. When the file does not exist `Render` returns
`null`, and `TemplateLlmStep` then decides what the string was: a single line ending in `.md` (such as
the default `"{name}_prompt.md"`) is a missing template, and the step throws `InvalidOperationException`;
anything else is taken as an inline template and rendered (a single word also logs a warning, in case
it is a misspelled name). Set `validateTemplates: true` to make every missing template throw
`FileNotFoundException` from the provider instead.

With a provider, pass template **names** (`templateProvider: new FileTemplateProvider("./templates")`,
`promptTemplateString: "Analyze_prompt"`); without one, the strings are the templates themselves.

`StatelessTemplateLlmStep` is the same thing on a throwaway conversation: it does not append to the
pipeline conversation, which makes it the right choice for classifiers and side queries.

## Retry with Bookmarks

When validation fails, the step:

1. Creates a conversation bookmark before the first attempt
2. On failure, adds the error message to the conversation
3. The LLM sees the error and tries to self-correct
4. When the step ends, restores the bookmark; on success it then appends only the user message and the
   final answer (plus the tool traffic the step keeps, see [Conversation](conversation.md)), on failure
   nothing

![Bookmark, retry, then rewind: what the conversation holds after a step succeeds or fails](../assets/images/llm-step-conversation-lifecycle.png)

<!-- Source: docs/assets/diagrams/llm-step-conversation-lifecycle.excalidraw -->

Every attempt appends to the conversation so role alternation stays valid mid-retry;
`FinalizeAsync` rewinds to the bookmark and rewrites the turn, so the mid-retry noise never
survives. Between attempts `RetryMiddleware` waits the step's `MillisecondsBetweenRetries` (100 ms by
default: a fixed delay, no backoff); a provider fallback restarts at attempt 1 without waiting.

Exceptions are **not** retried — they are treated as system failures. Only error results without an
`OriginalException` (invalid JSON, failed validation) trigger another attempt. See
[Resilience](resilience.md).

## Provider Fallback

`BaseLlmStep` implements `IFallbackable`. When an attempt fails with a provider error (an error
whose `OriginalException` is an `LlmProviderException`), the step switches to the next entry of
the profile's `Fallbacks` (or the global `FallbackProviders` list when the profile has none). Any other failure
— a tool-iteration limit, a parsing or template bug, a cancellation — does not switch.
`RetryMiddleware` then **resets the attempt counter to 1**, so a fresh provider gets a full retry
budget instead of inheriting the exhausted one.

<!-- snippet: signatures BaseLlmStep -->
```csharp
protected ILlmService GetLlmService(PipelineContext context);          // current provider's service
protected string GetModel(PipelineContext context);                    // current model
protected LlmProvider GetProvider(PipelineContext context);            // current provider
protected LlmInferenceSettings GetInference(PipelineContext context);  // current inference settings
```

The fallback position lives in per-invocation state inside the `PipelineContext`, not in the step
instance, which is why these take the context.

These reflect the *active* fallback position, not the profile's primary entry.

## Hooks

`BaseLlmStep` is marked `[HooksType(typeof(LlmStepHooks))]`, so the `Hooks` property it inherits
from `StepBase` takes an `LlmStepHooks`: the generic `StepHooks` plus seven LLM-specific slots. Hooks
let you change one stage of the step without subclassing it.

| Slot | Delegate | When it runs |
|------|----------|--------------|
| `BuildUserMessage` | `HookAround<BuildMessageArgs, string?>` | When the user message is built; `next` returns the step's own message (`Prompt`, or the rendered template) |
| `BuildSystemMessage` | `HookAround<BuildMessageArgs, string?>` | Same, for the system message. Tool guidelines, the skills index and tag instructions are appended **after** it, so the hook does not see them |
| `ConfigureRequest` | `Func<ConfigureRequestArgs, LlmRequest>` | After the request is built and **before** the JSON response format is applied; returns the request to send |
| `ParseResponse` | `HookAround<ParseResponseArgs, (IStepResult? Result, string? Error)>` | When the response is parsed; a non-null `Error` fails the attempt and the step retries with it as feedback |
| `SelectConversation` | `Func<SelectConversationArgs, Task>` | First attempt of every round: set `args.UseHistory` to `false` to run on a fresh empty conversation |
| `OnConversationCreated` | `Func<ConversationCreatedArgs, Task>` | Notification right after the conversation is chosen |
| `OnToolLimit` | `Func<ToolLimitArgs, Task<ToolLimitDecision>>` | When the tool loop ends without an answer (`MaxToolIterations` reached, or the repeat detector or a tool's `ToolLoopStopRequestedException` cut the loop) |

The three *around* slots receive `next`, the built-in behaviour. When you only want to adjust what the
built-in behaviour produced, wrap a plain callback with `HookForms.After` (namespace
`AITaskAgent.Core.Hooks`): it runs `next` first, stores its value in the arguments (`Message`, or
`Result`/`Error`) and continues with whatever your callback leaves there.

<!-- snippet: context
LlmAgent agent = null!;
-->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;

var step = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>(
    "Summarize", agent, "Summarize the conversation so far.")
{
    Hooks = new LlmStepHooks
    {
        // Lower the temperature for this step only.
        ConfigureRequest = args => args.Request with { Temperature = 0.2f },

        // Reject answers that are too short: the step retries with this error as feedback.
        ParseResponse = HookForms.After<ParseResponseArgs, (IStepResult? Result, string? Error)>(args =>
        {
            if (args.Error is null && args.Response.Content.Length < 40)
                args.Error = "The summary is too short; write at least two sentences.";
            return Task.CompletedTask;
        }),

        // Instead of failing at the tool limit, ask once more for an answer without tools.
        OnToolLimit = args => Task.FromResult(
            ToolLimitDecision.FinalAnswer("Stop calling tools and answer with what you have."))
    }
};
```

Things to keep in mind:

- `SelectConversation` and `OnConversationCreated` run again after a provider fallback restarts the
  invocation, so they must be idempotent. A turn resumed after a suspension does not run them, nor
  `BuildUserMessage`; `BuildSystemMessage` and `ConfigureRequest` do run, to rebuild the request.
- `ToolLimitDecision.FinalAnswer(prompt)` adds `prompt` as a user message and calls the model once
  more, in the same attempt, with `tool_choice: none`. `ToolLimitDecision.Fail` (or no hook) keeps the
  default behaviour: the iteration limit is an error and a loop cut is the answer.
- Any exception thrown by a hook (other than a cancellation) is wrapped in a `StepHookException` that
  names the hook and the step. The `enrich*` hooks are the exception: their failures are logged and
  ignored.
- The same slots can be declared in YAML and JavaScript; see the guide below for those forms.

For the full hook model (generic `StepHooks`, validators, YAML/JavaScript forms, error handling) see
[Hooks and Validators](hooks-and-validators.md). To enrich the step's activity and events, see
[Event System](event-system.md); for the `PostProcess` override and other extension points of a step
class, see [Custom Steps](../extensibility/custom-steps.md).

### Observability of LLM calls

Each provider call (not one refused by an open circuit breaker) records the metrics
`aitaskagent.llm.requests`, `aitaskagent.llm.tokens`, `aitaskagent.llm.cost` (USD) and
`aitaskagent.llm.duration` (ms) on the `AITaskAgent.Pipeline` meter, and a successful call emits
`LlmResponseEvent`. `LlmRequestEvent` is emitted once per round, on its first attempt (and again after a
provider fallback), not on every retry or tool iteration, and not on a turn resumed after a suspension. The step-level activity and `StepStarted`/`StepCompleted`
events can be enriched (override, `Enrichable` or `Hooks`); the LLM request/response events have no
enrichment point of their own. See [OpenTelemetry](opentelemetry.md).

## Tool Execution

Tools are executed iteratively until the LLM returns a response without tool calls:

<!-- snippet: with tools -->
<!-- snippet: context
LlmAgent agent = null!;
-->
```csharp
var step = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>(
    "ResearchAgent", agent, "Research the topic the user asked about.")
{
    Tools = [new WebSearchTool(), new DatabaseQueryTool()],
    MaxToolIterations = 5
};
```

Repetition of the same tool calls cuts the loop early, turning the response into a final one that
tells the model why: a read-only call (`IsReadOnly`) is cut when the same call appears in 3 of the
last 10 iterations, consecutive or not (an iteration whose response executed an action tag counts
as progress and restarts the count); a batch containing a non-read-only call is cut when it repeats
identically on consecutive iterations for the second time. See [Tools Advanced](tools-advanced.md).

## Streaming

Streaming is an inference setting on the profile (its entry in the configuration's `Profiles`), not a flag on the
request you build:

```json
{
  "Profiles": {
    "default": {
      "Provider": "Gemini",
      "Model": "gemini-2.5-flash",
      "Inference": { "UseStreaming": true }
    }
  }
}
```

<!-- snippet: context
IEventChannel eventChannel = null!;
PipelineContext context = null!;
-->
```csharp
using var subscription = eventChannel.Subscribe(async (evt, ct) =>
{
    if (evt is LlmResponseEvent e)
    {
        if (e.FinishReason == FinishReason.Streaming)
            Console.Write(e.Content);                        // chunk
        else
            Console.WriteLine($"\n[Done: {e.TokensUsed} tokens]");
    }
}, correlationId: context.CorrelationId);
```

`LlmResponseEvent.IsThinking` marks reasoning/thought chunks, so a UI can render them separately
from the answer.

When the step has `TagHandlers`, the streamed text is scanned as it arrives: the body of an action tag
is never emitted, and the handler's placeholder is emitted where the tag closes. `TagStartedEvent` and
`TagCompletedEvent` report the action. See [Tag Handlers](tag-handlers.md) and
[Event System](event-system.md).

## LlmResult and LlmResponse

`ILlmService.InvokeAsync` returns `Task<LlmResult>` — **not** `LlmResponse`, which is now a single
candidate.

<!-- snippet: signatures -->
```csharp
public interface ILlmService
{
    string Name { get; }                                     // matched against provider ServiceType
    Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken ct = default);
    IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken ct = default);
    int EstimateTokenCount(string text);
    int GetMaxContextTokens(string? model = null);

    // Default implementations: generic schema, no model listing.
    LlmProviderDescription Describe();
    Task<LlmModelList> ListModelsAsync(LlmModelListRequest request, CancellationToken ct = default);
}
```

<!-- snippet: signatures -->
```csharp
public sealed class LlmResult
{
    public IReadOnlyList<LlmResponse> Candidates { get; init; }   // one entry per candidate
    public int? TokensUsed { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public int? ReasoningTokens { get; init; }
    public int? CachedPromptTokens { get; init; }
    public decimal? CostUsd { get; internal set; }                // filled by BaseLlmStep
    public string? Model { get; init; }
    public object? NativeResponse { get; init; }
    public Exception? Error { get; init; }
    public bool IsRetriable { get; init; }
    public bool IsSuccess => Error == null;

    // Shortcuts to Candidates[0]
    public string Content { get; }
    public string? Reasoning { get; }
    public FinishReason? FinishReason { get; }
    public List<ToolCall>? ToolCalls { get; }
}

public sealed record LlmResponse
{
    public int Index { get; init; }
    public required string Content { get; init; }
    public string? Reasoning { get; init; }
    public FinishReason? FinishReason { get; init; }
    public string? RawFinishReason { get; init; }
    public List<ToolCall>? ToolCalls { get; init; }
    public string? ToolLoopStopMessage { get; init; }   // set when the step cut a repeating tool loop
}
```

`LlmResult` follows the Result pattern for provider-level failures: build it with
`LlmResult.Success(...)` or `LlmResult.Failure(error, isRetriable)` instead of throwing.
`IsRetriable` is consumed by the provider services themselves (`OpenAILlmService` and its subclasses,
`OllamaLlmService`, `GeminiLlmService`, `ClaudeCodeLlmService`), which retry those failures internally
with their own retry settings.
Whatever failure reaches the step, retriable or not, is wrapped in an `LlmProviderException`, is not
retried by `RetryMiddleware`, and goes to the fallback chain.

## JSON Response Parsing

For typed results, the step:

1. Generates a JSON schema from `TOut`'s value type
2. Uses native structured output when `Inference.JsonSupport` is `true` — the profile's (or the
   active fallback's) when it sets it, else the provider's;
   otherwise it injects the schema into the system prompt (no JSON mode is requested)
3. Leaves out the properties the schema does not require and the model wrote as `null` (in the strict mode of some
   providers a model cannot omit them), so they keep the value the type gives them
4. Deserializes the response; a parse failure is a recoverable error, retried with the parse error
   as feedback. The parsed value is **not** validated against the schema — the schema only guides
   the model — so add structural or semantic validation if you need its constraints enforced

`[Description]` attributes on the value type become part of the schema the model sees, so they are
prompt surface, not just documentation. Data annotations are translated too: `[Required]` marks the
property as required, `[Range]` sets minimum/maximum on integer and floating-point properties, and
`[StringLength]`, `[MinLength]`, `[MaxLength]`, `[RegularExpression]`, `[EmailAddress]` and `[Url]`
map to their schema keywords; `[ExcludeFromLlmSchema]` hides a property:

<!-- snippet: context
LlmAgent agent = null!;
-->
```csharp
using System.ComponentModel;

public sealed class Analysis
{
    [Description("Overall sentiment: positive, neutral or negative.")]
    public string Sentiment { get; init; } = "";

    [Description("Main topics mentioned by the user.")]
    public List<string> Topics { get; init; } = [];
}

var step = new BaseLlmStep<LlmStringStepResult, LlmStepResult<Analysis>>(
    "Analyze", agent, "Analyze the last user message.");
```

For open-weight models whose tool-call formatting is non-standard, see
[Open Weight Models](open-weight-models.md).

## See also

- [Tools](tools.md) and [Tools Advanced](tools-advanced.md)
- [Tag Handlers](tag-handlers.md): in-text action tags
- [Attachments](attachments.md): images and PDFs in user messages
- [Hooks and Validators](hooks-and-validators.md)
- [Conversation](conversation.md)
- Provider READMEs: [OpenAI-compatible](../../OpenAILLmService/README.md), [Ollama](../../OllamaLlmService/README.md), [Gemini](../../GeminiLlmService/README.md)
- [Pricing configuration](../../AITaskAgent.Extensions.Llm/Configuration/PRICING.md)
