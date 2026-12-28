# AITaskAgent Framework

Extensible framework for creating AI agents that execute complex tasks through pipelines of steps (Steps).

> **Structure in v2.** This README lives in `AITaskAgent.Core`, the engine, but describes the complete framework, which is now split across
> `AITaskAgent.Abstractions` (contracts, base `PipelineContext`, base events), `AITaskAgent.Core` (engine), `AITaskAgent.Extensions.Llm`
> (LLM steps, conversation, tools, `LlmPipelineContext`), `AITaskAgent.Yaml` and `AITaskAgent.Extensions.Script`. The namespaces have not changed.
> See [docs/ARCHITECTURE-v2.md](../docs/ARCHITECTURE-v2.md).

## Table of Contents

- [Architectural Decisions](#architectural-decisions)
- [General Architecture](#general-architecture)
- [Class Hierarchy](#class-hierarchy)
- [API Reference](#api-reference)
- [Hooks and Enrichment](#hooks-and-enrichment)
- [Creating a Custom Step](#creating-a-custom-step)
- [Creating an LLM Step](#creating-an-llm-step)
- [Creating a Tool for LLM](#creating-a-tool-for-llm)
- [Observability Guide](#observability-guide)
- [System Events](#system-events)
- [Metrics](#metrics)
- [Pipeline Configuration](#pipeline-configuration)

---

## Architectural Decisions

This framework is built on fundamental architectural decisions that guarantee robustness, observability and maintainability in production environments.

### Observability: OpenTelemetry

**Decision:** Use of **OpenTelemetry** as the standard for distributed tracing.

**Rationale:**
- Industry standard (CNCF)
- Native support in .NET with `System.Diagnostics.Activity`
- Integration with Jaeger, Zipkin, Azure Application Insights, AWS X-Ray
- Clear separation between Traces, Metrics and Logs

**Implementation:**
- `Telemetry.Source` (`AITaskAgent.Core.Base`) is the centralized `ActivitySource` (name `AITaskAgent`)
- Pipeline, Steps (via `ObservabilityMiddleware`), LLM invocations and Tools create spans automatically
- Standardized tags in `AITaskAgentConstants.TelemetryTags`
- Centralized constants in `AITaskAgentConstants`

**Usage:**
```csharp
using System.Diagnostics;

// Honours AITaskAgent:Observability:EnableTracing (null while tracing is off); the current span becomes the parent.
using Activity? activity = Telemetry.StartActivity("Operation");
activity?.SetTag(AITaskAgentConstants.TelemetryTags.StepName, "MyStep");
```

`Telemetry.Source.StartActivity(...)` also works but ignores that switch. See [OpenTelemetry](../docs/guides/opentelemetry.md#adding-your-own-spans).

### JSON: Newtonsoft.Json + NJsonSchema

**Decision:** Use of **Newtonsoft.Json** and **NJsonSchema** for all LLM response deserialization and schema validation.

**Rationale:**
- **Robustness:** `System.Text.Json` is too strict for the syntactic "creativity" of LLMs (extra commas, comments)
- **Fault tolerance:** Newtonsoft prioritizes tolerance over CPU micro-optimizations
- **I/O-bound context:** The overhead of JSON parsing is negligible compared to LLM latency (1-5 seconds)
- **Validation:** NJsonSchema provides robust JSON schema validation

**Rejected alternatives:**
- `System.Text.Json`: Too strict, fails with "creative" LLM JSON
- Manual validation: Error-prone and hard to maintain

### Mandatory Async

**Decision:** The entire public API is asynchronous. Blocking threads with `.Result`, `.Wait()` or excessive locks is prohibited.

**Rationale:**
- LLM operations are inherently asynchronous (HTTP, streaming)
- Scalability: Thousands of concurrent requests without exhausting threads
- Natural integration with ASP.NET Core, Blazor, etc.

**Requirements:**
- Use `Task.WhenAll` or `Parallel.ForEachAsync` for concurrency
- `CancellationToken` propagated in all operations
- Avoid `ConfigureAwait(false)` (unnecessary in .NET Core+)

### Hybrid Validation (Structural vs Semantic)

**Decision:** Clear distinction between DTO validation (`IStepResult.ValidateAsync`) and business validation (`IStepValidator` validators of the Step).

**Separation of responsibilities:**

| Type | Responsible | When it runs | Examples |
|------|-------------|--------------|----------|
| **Structural** | `IStepResult.ValidateAsync(PipelineContext)` | After each attempt that does not return an error | Nulls, types, basic formats |
| **Semantic** | `IStep.ValidateAsync()` (in `StepBase`, the `IStepValidator` added with `AddValidator`) | After passing structural validation | Compilation, DB queries, complex logic |

Both are executed by `RetryMiddleware`; if one fails, it emits a `StepValidationEvent` and retries the Step.

**Constants:**
- `AITaskAgentConstants.ValidationTypes.Structural`
- `AITaskAgentConstants.ValidationTypes.Semantic`

### Internal Validation with Feedback Loop

**Decision:** The correction of semantic errors (e.g. code that does not compile) happens **inside** the Step's execution through the retry loop of `RetryMiddleware`, which calls the Step again passing the failed result of the previous attempt (`lastStepResult`) as feedback. The main Pipeline does not manage backtracking (*forward-only*).

**Rationale:**
- **Observability:** The pipeline sees only "Step completed successfully or failed"
- **Encapsulation:** The correction logic is contained within the Step
- **Performance:** Retries do not traverse the whole observability chain

### Separation of Contexts (Technical vs Business)

**Decision:** `PipelineContext` (technical, without LLM state) is separated from `ConversationContext` (business, mutable but cloneable). The conversation is not in the base context: it is provided by `LlmPipelineContext : PipelineContext` (`AITaskAgent.Extensions.Llm`), which LLM steps require through `RequiredContext`.

**Rationale:**
- **Thread-safety:** The technical context is a C# record, but not deeply immutable: `Metadata` is a mutable `ConcurrentDictionary` shared with the branches (like `StepResults` and the `EventChannel`, all thread-safe), and `CloneForBranch()` gives each parallel branch its own copy of the path state
- **Context Scoping:** Cloning copies the whole conversation; a step that should not see it chooses another one (`GetConversationContext` or the `SelectConversation` hook of `LlmStepHooks`)
- **Isolation:** Each parallel branch owns its own instance (`CloneForBranch()` is virtual and keeps the derived type, with the conversation cloned), avoiding corruption

### Use of Reflection

**Decision:** Use `System.Reflection` for extracting template parameters (`StepResult.GetParameters`, not cached) and for creating results (`StepResultFactory`, which does cache the compiled constructors per type).

**Rationale:**
- **Ergonomics:** Users define normal properties, the framework reads them automatically
- **Performance reality:** In an I/O-bound system, optimizing CPU is premature optimization
- **Empirical measurements:** Reflection is ~0.0015% of total time (15µs vs 1000ms of the LLM)

### Centralized Constants

**Decision:** The strings the framework shares (event types, telemetry tags, validation types, message roles) are constants of
`static partial` classes, to ease maintenance.

**Structure:**
```
AITaskAgent.Abstractions/Constants/
├── AITaskAgentConstants.EventTypes.cs      ← Event types
├── AITaskAgentConstants.TelemetryTags.cs   ← OpenTelemetry tags, ActivitySource and Meter
└── AITaskAgentConstants.ValidationTypes.cs ← Validation types

AITaskAgent.Extensions.Llm/Constants/
├── LlmConstants.cs                         ← Message roles
└── FinishReason.cs                         ← Finish reason enum
```

**Advantages:**
- One place for the shared strings
- Centralized IntelliSense
- Safe refactoring

`partial` works inside one assembly only: the LLM extension has its own `LlmConstants`.



## General Architecture

The framework follows a **Pipeline** architecture where each task is decomposed into **Steps** that run sequentially. Each Step receives a result from the previous step and produces a new result.

```
┌─────────────┐    ┌─────────────┐    ┌─────────────┐    ┌─────────────┐
│   Input     │───▶│   Step 1    │───▶│   Step 2    │───▶│   Step N    │───▶ Output
│ (StepResult)│    │             │    │             │    │             │
└─────────────┘    └─────────────┘    └─────────────┘    └─────────────┘
                         │                  │                  │
                         ▼                  ▼                  ▼
                   ┌──────────────────────────────────────────────┐
                   │         PipelineContext                      │
                   │  - CorrelationId (distributed tracing)       │
                   │  - EventChannel (real-time events)           │
                   │  - ServiceProvider (DI)                      │
                   │  - (LlmPipelineContext) Conversation         │
                   │  - StepResults / Metadata (shared storage)   │
                   └──────────────────────────────────────────────┘
```

### Design Principles

1. **Template Method Pattern**: The base classes control the observability flow; the derived classes implement the specific logic.
2. **Virtual Hooks**: Methods that derived classes can override to enrich events and traces.
3. **Separation of Responsibilities**: Logs, Traces, Metrics and Events are independent pillars.
4. **Extensibility**: Designed as an extensible library (NuGet package `AITaskAgent.Core` or project reference) - all base classes can be derived from.

---

## Class Hierarchy

### Steps (Pipeline Steps)

```
IStep (interface)
├── StepBase (abstract class)
│   │   ├── ExecuteAsync()                   [protected abstract] - IMPLEMENT: the step's logic
│   │   │       (input, context, attempt, lastStepResult, cancellationToken)
│   │   │
│   │   │   Retries, timeout and observability are NOT in StepBase: the Pipeline's
│   │   │   middleware chain applies them (ObservabilityMiddleware → TimeoutMiddleware
│   │   │   → RetryMiddleware), and calls the enrichment methods through IEnrichable.
│   │   │
│   │   │   ══════════════════════════════════════════════════════════════
│   │   │   OBSERVABILITY HOOKS (uniform pattern)
│   │   │   Pre-exec: (input, context) | Post-exec: (result, context)
│   │   │   ══════════════════════════════════════════════════════════════
│   │   ├── EnrichActivityBefore()           [protected internal virtual] - Tags before execution
│   │   ├── EnrichStartedEvent()             [protected virtual] - Start event
│   │   ├── EnrichActivityAfter()            [protected internal virtual] - Tags after execution
│   │   ├── EnrichCompletedEvent()           [protected virtual] - End event
│   │   ├── Validate()                       [protected virtual] - Semantic validation (IStepValidator)
│   │   ├── FinalizeAsync()                  [protected virtual] - Hook after the last attempt
│   │   ├── SaveStateAsync() / RestoreStateAsync() [protected virtual] - Suspension and resumption
│   │   ├── SwitchToNextFallback()           [protected virtual] - Fallback (IFallbackable)
│   │   ├── CreateResult()                   [protected] - Result factory
│   │   └── CreateErrorResult()              [protected] - Error factory
│   │
│   ├── TypedStep<TIn, TOut> (generic abstract class)
│   │   │   ├── ExecuteAsync(TIn, ...)       [protected abstract] - IMPLEMENT: typed logic
│   │   │   ├── CreateResult()               [protected new] - Typed factory
│   │   │   └── CreateErrorResult()          [protected new] - Typed error factory
│   │   │
│   │   ├── DelegatedStep<TIn, TOut>
│   │   │   └── Simple step based on a lambda
│   │   └── ActionStep<TIn>
│   │       └── Action that returns ActionResult (optionally fire-and-forget)
│   │
│   ├── GroupStep / LoopStep / ParallelStep / BreakStep / DeclarativeSwitchStep
│   │   └── Flow control (declarable in YAML through their [StepTag]); ParallelStep.FailFast (true by default)
│   │
│   ├── ExecStep
│   │   └── Runs an executable without a shell (a .bat/.cmd through cmd.exe /d /s /c) and returns its stdout; optional IExecStepPolicy from DI
│   │
│   └── BaseLlmStep (abstract, non-generic)
│       │   ├── BuildUserMessageAsync()      [protected virtual] - User message
│       │   ├── BuildSystemMessageAsync()    [protected virtual] - System prompt
│       │   ├── BuildLlmRequestAsync()       [protected virtual] - Customize the request
│       │   ├── ConfigureLlmRequest()        [protected virtual] - Minor request adjustments
│       │   └── ParseLlmResponseAsync()      [protected virtual] - Parse the response
│       │
│       ├── YamlLlmStep
│       │   └── LLM step declared in YAML (tag LlmStep, optional JSON Schema)
│       └── BaseLlmStep<TIn, TOut>
│           └── TemplateLlmStep<TIn, TOut>
│               ├── StatelessTemplateLlmStep<TIn, TOut>
│               └── IntentionAnalyzerStep<TIn>
│                   └── Intention analysis over a list of IntentionOption
│
└── SwitchStep<TIn> (implements IStep directly)
    └── RouterStep
        └── Routing by the chosen option (IRouterResult)
```

### Results (Step Results)

**IMPORTANT:** `Value` is the main property where the result content is stored. Additional properties in derived classes are step **metadata** (e.g. TokensUsed in LLM), NOT the main content.

- Use `StepResult<T>` or `LlmStepResult<T>` where `T` is the content type.
- Additional properties in derived classes are for observability metadata.

```
IStepResult (interface)
└── StepResult (abstract class)
    │   ├── Value                    [public, set internal protected] - MAIN CONTENT of the result
    │   ├── HasError                 [public] - Whether there is an error
    │   ├── Error                    [public] - Error information
    │   ├── StepName / StepType      [public] - Step that produced the result
    │   ├── NextSteps                [public virtual] - Steps to run next (flow control)
    │   ├── ValidateAsync(context)   [public virtual] - Structural validation
    │   └── GetParameters()          [public virtual] - Parameters for templates
    │
    ├── StepResult<T>                [Generic typed result]
    │   └── Value                    [public T?] - Typed content
    │
    └── LlmStepResult (class)        [Additional LLM metadata]
        │   ├── TokensUsed           [public] - Tokens consumed (metadata)
        │   ├── CostUsd              [public] - Estimated cost (metadata)
        │   ├── Model                [public] - Model used (metadata)
        │   ├── FinishReason         [public] - Finish reason (metadata)
        │   ├── Reasoning            [public] - Model reasoning, if any (metadata)
        │   └── AssistantMessage     [public] - Text of the answer (the error message on failure)
        │
        └── LlmStepResult<T>         [USE THIS for structured JSON responses]
            └── Value                [public T?] - Content deserialized from the LLM
```

### Tools (Tools for LLM)

```
ITool (interface)
└── LlmTool (abstract class)
    │   ══════════════════════════════════════════════════════════════
    │   PROPERTIES
    │   ══════════════════════════════════════════════════════════════
    ├── Name                     [public abstract] - IMPLEMENT: tool name
    ├── Description              [public abstract] - IMPLEMENT: description
    ├── UsageGuidelines          [public virtual] - Guidelines for the system prompt (Description when null)
    ├── IsReadOnly               [public virtual] - Read-only: the loop detector tolerates more repeats
    ├── ParametersSchema         [protected abstract] - IMPLEMENT: JSON Schema
    ├── GetDefinition()          [public virtual] - Builds the ToolDefinition
    │
    │   ══════════════════════════════════════════════════════════════
    │   EXECUTION (Template Method)
    │   ══════════════════════════════════════════════════════════════
    ├── ExecuteAsync()           [public] - Orchestrator: handles observability
    ├── InternalExecuteAsync()   [protected abstract] - IMPLEMENT: your logic
    │
    │   ══════════════════════════════════════════════════════════════
    │   OBSERVABILITY HOOKS (same pattern as StepBase)
    │   Pre-exec: (argumentsJson, context) | Post-exec: (result, context)
    │   ══════════════════════════════════════════════════════════════
    ├── EnrichActivityBefore()     [protected virtual] - Tags before execution
    ├── EnrichStartedEvent()       [protected virtual] - Start event
    ├── EnrichActivityAfter()      [protected virtual] - Tags after execution
    └── EnrichCompletedEvent()     [protected virtual] - End event
```

---

## API Reference

### Access Modifiers

| Modifier | Meaning |
|----------|---------|
| `public` | Accessible from any code |
| `protected` | Only from derived class |
| `protected internal` | From derived class or same assembly |
| `abstract` | **MUST** be implemented in derived class |
| `virtual` | **CAN** be overridden in derived class |

### StepBase - Observability Hooks (Uniform Pattern)

All of them receive the `PipelineContext`; the pre-execution ones also receive the input and the post-execution ones, the result. They are invoked by `ObservabilityMiddleware` through `IEnrichable`:

| Hook | Parameters | When |
|------|------------|------|
| `EnrichActivityBefore()` | `(Activity?, IStepResult input, PipelineContext context)` | Before executing |
| `EnrichStartedEvent()` | `(StepStartedEvent, IStepResult input, PipelineContext context)` | Before sending event |
| `EnrichActivityAfter()` | `(Activity?, IStepResult result, PipelineContext context)` | After executing |
| `EnrichCompletedEvent()` | `(IStepCompletedEvent, IStepResult result, PipelineContext context)` | Before sending event |

### LlmTool - Observability Hooks (Same Pattern)

Pre-execution receive `(argumentsJson, context)`, post-execution receive `(result, context)`:

| Hook | Parameters | When |
|------|------------|------|
| `EnrichActivityBefore()` | `(Activity?, string argumentsJson, PipelineContext context)` | Before executing |
| `EnrichStartedEvent()` | `(ToolStartedEvent, string argumentsJson, PipelineContext context)` | Before sending event |
| `EnrichActivityAfter()` | `(Activity?, string result, PipelineContext context)` | After executing |
| `EnrichCompletedEvent()` | `(ToolCompletedEvent, string result, PipelineContext context)` | Before sending event |

### BaseLlmStep - Additional LLM Hooks

`BaseLlmStep` is **non-generic**: it receives `Type inputType` and `Type outputType` through its constructor, so that the same step serves both the code-first path and the declarative YAML path, where the response schema (`JsonSchema`) is known when the files are loaded and there are no generated C# types. `BaseLlmStep<TIn, TOut>` still exists as the typed heir for those who write steps in C#.

The constructor takes `(string name, LlmAgent agent, Type inputType, Type outputType, string prompt,
string? systemPrompt = null)`. It does not receive `ILlmService`: the service comes from `agent.Profile.Provider.Service`,
and changes only when advancing through the *fallback* chain.

| Method | Access | Type | Description |
|--------|--------|------|-------------|
| `BuildUserMessageAsync()` | protected | virtual | Builds the user message (by default, `Prompt`) |
| `BuildSystemMessageAsync()` | protected | virtual | Builds the system message (by default, the agent's `SystemPrompt` followed by the step's) |
| `GetConversationContext()` | protected | virtual | Chooses the step's conversation (by default, the pipeline's) |
| `BuildLlmRequestAsync()` | protected | virtual | Fully customizes the request |
| `ConfigureLlmRequest()` | protected | virtual | Minor adjustments to the already built request |
| `ParseLlmResponseAsync()` | protected | virtual | Parses the LLM response |
| `SwitchToNextFallback()` | protected | override | Advances to the next provider in the chain (`IFallbackable`) |

The tool loop (`MaxToolIterations`, 5 by default) and its execution are private to `BaseLlmStep`;
retries are decided by `RetryMiddleware`.

---

## Hooks and Enrichment

Every `StepBase` has a `Hooks` property (`StepHooks`; `LlmStepHooks` for LLM steps) whose delegates run at fixed points
of the step's lifecycle, so you can adjust a step **without subclassing it**:

| Slots | Delegate record | When |
|-------|-----------------|------|
| `PostProcess`, `OnFinalize` | `StepHooks` | After each successful attempt (before validation); once with the final result |
| `OnTimeout` (code only) | `StepHooks` | When the step's own time limit expires, before it is cancelled |
| `EnrichActivityBefore/After`, `EnrichStarted`, `EnrichCompleted` | `StepHooks` | Once per step: before the first attempt, and after the retry loop with its final result, to add span tags and event data |
| `BuildUserMessage`, `BuildSystemMessage`, `ConfigureRequest`, `ParseResponse`, `SelectConversation`, `OnConversationCreated`, `OnToolLimit` | `LlmStepHooks` | Inside an LLM invocation |

<!-- snippet: context
StepBase step = null!;
-->
```csharp
using AITaskAgent.Core.Hooks;
using AITaskAgent.Observability.Events;

step.Hooks = new StepHooks
{
    EnrichCompleted = args => args.BaseEvent is StepCompletedEvent completed
        ? completed with { AdditionalData = new(completed.AdditionalData) { ["tenant"] = "acme" } }
        : args.BaseEvent,
    OnFinalize = args => Task.CompletedTask,
};
step.AddValidator(new DelegateValidator("HasValue", step, args =>
    Task.FromResult<(bool IsValid, string? Error)>(args.Result.Value is null ? (false, "No value.") : (true, null))));
```

The same slots (except `OnTimeout`, which is set from code only), validators (`validators:`) and result validators
(`resultValidators:`) can be named from YAML, in C# or JavaScript. For the enrichment points the order is: the step's
override, then `Enrichable` (an `IEnrichable` attached to the step), then the hook. A hook that throws in an enrichment
slot is logged and ignored (an override or an `Enrichable` that throws is not caught); an `OnTimeout` hook that throws is
logged and counts as `false`; any other hook that throws ends the step with a `StepHookException` and no retry.

The full reference (every slot, its signature, when it runs, what it may change, how errors and retries behave, how to
register hooks from code, YAML, JavaScript and extensions, and how to write your own) is
[Hooks and Validators](../docs/guides/hooks-and-validators.md). Enrichment of events and spans is in
[Event System](../docs/guides/event-system.md#enriching-events) and [OpenTelemetry](../docs/guides/opentelemetry.md).

---

## Creating a Custom Step

### Step 1: Define the Result

Each Step needs a result type that extends `StepResult` (normally `StepResult<T>`, with the content in `Value`):

<!-- snippet: name dv-result -->
```csharp
namespace MyProject.Results;

using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.StepResults;

/// <summary>Content of the validation result.</summary>
public sealed record DataValidation(bool IsValid, IReadOnlyList<string> ValidationErrors);

/// <summary>
/// Result of the data validation step. Value holds DataValidation.
/// </summary>
public class DataValidationResult(IStep step) : StepResult<DataValidation>(step)
{
}
```

### Step 2: Create the Step

<!-- snippet: name data-validation-step -->
<!-- snippet: with dv-result -->
```csharp
namespace MyProject.Steps;

using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Microsoft.Extensions.Logging;
using MyProject.Results;

/// <summary>
/// Step that validates its input data.
/// Retries are applied by RetryMiddleware: MaxRetries is the total number of attempts (3 by default; 1 = no retries).
/// </summary>
public class DataValidationStep(string name = "DataValidation")
    : TypedStep<StepResult<object>, DataValidationResult>(name)
{
    /// <summary>
    /// Main logic of the step (protected abstract - MUST be implemented).
    /// </summary>
    protected override Task<DataValidationResult> ExecuteAsync(
        StepResult<object> input,                 // Result of the previous step
        PipelineContext context,                  // Pipeline context
        int attempt,                              // Current attempt number (1-based)
        DataValidationResult? lastStepResult,     // Failed result of the previous attempt
        CancellationToken cancellationToken)
    {
        Logger.LogDebug("Validating data, attempt {Attempt}", attempt);

        // Validation logic...
        List<string> errors = [];

        if (input.Value == null)
        {
            errors.Add("The input data is null");
        }

        // Create the result with the protected factory (Value has an internal protected setter)
        return Task.FromResult(CreateResult(new DataValidation(errors.Count == 0, errors)));
    }
}
```

### Step 3: Enrich Observability (Optional)

If your Step has specific data, add it to its span and events. You can do it without subclassing, with the
`Hooks` of the step (see [Hooks and Enrichment](#hooks-and-enrichment)), or by overriding the enrichment methods in the
step itself. An override must call `base`: the base implementation is what runs the attached `Enrichable` and the
hooks. Compute the data from the result, not from fields: one step instance serves concurrent runs.

<!-- snippet: with dv-result -->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.Observability.Events;
using MyProject.Results;
using System.Diagnostics;

public class DataValidationStep(string name = "DataValidation")
    : TypedStep<StepResult<object>, DataValidationResult>(name)
{
    /// <summary>Adds OpenTelemetry tags before execution (called by ObservabilityMiddleware).</summary>
    protected override void EnrichActivityBefore(Activity? activity, IStepResult input, PipelineContext context)
    {
        activity?.SetTag("validation.input_type", input.Value?.GetType().Name);
        base.EnrichActivityBefore(activity, input, context);
    }

    /// <summary>Adds OpenTelemetry tags after execution.</summary>
    protected override void EnrichActivityAfter(Activity? activity, IStepResult result, PipelineContext context)
    {
        if (result.Value is DataValidation validation)
        {
            activity?.SetTag("validation.errors", validation.ValidationErrors.Count);
        }

        base.EnrichActivityAfter(activity, result, context);
    }

    /// <summary>Adds data to the step.completed event before it is sent.</summary>
    protected override IStepCompletedEvent EnrichCompletedEvent(IStepCompletedEvent baseEvent, IStepResult result, PipelineContext context)
    {
        IStepCompletedEvent enriched = baseEvent is StepCompletedEvent completed && result.Value is DataValidation validation
            ? completed with { AdditionalData = new(completed.AdditionalData) { ["errorCount"] = validation.ValidationErrors.Count } }
            : baseEvent;
        return base.EnrichCompletedEvent(enriched, result, context);
    }

    protected override Task<DataValidationResult> ExecuteAsync(StepResult<object> input, PipelineContext context, int attempt,
        DataValidationResult? lastStepResult, CancellationToken cancellationToken)
        => throw new NotImplementedException();   // the body of Step 2
}
```

`EnrichActivityBefore` and `EnrichActivityAfter` are declared `protected internal` in `StepBase`; from your own assembly
you override them as `protected override`. Enrichment runs once per step: the before points before the first attempt (the
`StepStartedEvent` of a retry is not enriched) and the after points with the final result of the retry loop. An exception
thrown by an override or by an attached `Enrichable` fails the step (a hook that throws is only logged); see [Event System](../docs/guides/event-system.md#enriching-events).

There is no metrics hook: metrics are native `System.Diagnostics.Metrics` instruments that the framework records (see [Metrics](#metrics)).

---

## Creating an LLM Step

For Steps that interact with LLMs, extend `BaseLlmStep`:

### Step 1: Define the DTO and the LLM Result

**IMPORTANT:** The LLM content goes in `Value`. Create a DTO for the JSON data and use `LlmStepResult<T>`.

<!-- snippet: name sent-result -->
```csharp
namespace MyProject.Results;

using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Results;
using Newtonsoft.Json;

/// <summary>
/// DTO with the JSON data the LLM returns.
/// It becomes Value in the result.
/// </summary>
public sealed record SentimentData
{
    /// <summary>Detected sentiment.</summary>
    [JsonProperty("sentiment")]
    public string Sentiment { get; init; } = "neutral";

    /// <summary>Confidence of the analysis (0-1).</summary>
    [JsonProperty("confidence")]
    public double Confidence { get; init; }

    /// <summary>Explanation of the analysis.</summary>
    [JsonProperty("reasoning")]
    public string Reasoning { get; init; } = string.Empty;
}

/// <summary>
/// Result of the sentiment analysis.
/// Value holds SentimentData (the LLM content).
/// The inherited properties (TokensUsed, CostUsd, etc.) are metadata.
/// </summary>
public sealed class SentimentAnalysisResult(IStep step) : LlmStepResult<SentimentData>(step)
{
    /// <summary>Structural validation of the result.</summary>
    public override Task<(bool IsValid, string? Error)> ValidateAsync(PipelineContext context)
    {
        if (Value == null)
            return Task.FromResult((false, (string?)"Sentiment data is null"));

        if (Value.Confidence < 0 || Value.Confidence > 1)
            return Task.FromResult((false, (string?)"Confidence must be between 0 and 1"));

        // Own check passed: base runs the validators attached to the result (YAML resultValidators)
        return base.ValidateAsync(context);
    }
}
```

**Accessing the data:**
<!-- snippet: with sent-result -->
<!-- snippet: context
MyProject.Results.SentimentAnalysisResult result = null!;
-->
```csharp
// CORRECT: access through Value
string sentiment = result.Value?.Sentiment ?? "unknown";
double confidence = result.Value?.Confidence ?? 0;

// CORRECT: step metadata
int? tokens = result.TokensUsed;
decimal? cost = result.CostUsd;
```

### Step 2: Create the LLM Step

The LLM service is not injected into the Step: it comes from the `LlmAgent` the step runs as (`agent.Profile.Provider.Service`); its profile also provides the model, inference settings and *fallbacks*, and the agent its own system prompt, tools and skills.

<!-- snippet: name sentiment-step -->
<!-- snippet: with sent-result -->
```csharp
namespace MyProject.Steps;

using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Steps;
using MyProject.Results;

/// <summary>
/// Step that analyses the sentiment of a text with an LLM.
/// </summary>
public class SentimentAnalysisStep(LlmAgent agent, string name = "SentimentAnalysis")
    : BaseLlmStep<StepResult<string>, SentimentAnalysisResult>(
        name,
        agent,
        prompt: string.Empty,
        // The step's own system prompt; it goes after the agent's SystemPrompt, if the agent has one
        systemPrompt: """
            You are an expert sentiment analyser.
            You always answer in JSON with the properties:
            - sentiment: "positive", "negative" or "neutral"
            - confidence: a number between 0 and 1
            - reasoning: a short explanation
            """)
{
    /// <summary>
    /// Builds the message for the LLM (protected virtual; Prompt by default).
    /// BaseLlmStep<TIn, TOut> has already converted the input to TIn.
    /// </summary>
    protected override Task<string?> BuildUserMessageAsync(
        IStepResult input,
        PipelineContext context)
    {
        string? text = ((StepResult<string>)input).Value;

        return Task.FromResult<string?>($"""
            Analyse the sentiment of the following text and answer in JSON:

            TEXT:
            {text}

            Answer ONLY with valid JSON.
            """);
    }
}
```

---

## Creating a Tool for LLM

Tools are functions that the LLM can invoke during its execution:

<!-- snippet: name weather-tool -->
```csharp
namespace MyProject.Tools;

using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

/// <summary>
/// Tool that looks up the weather.
/// </summary>
public class WeatherTool : LlmTool
{
    /// <summary>Unique tool name (public abstract - IMPLEMENT).</summary>
    public override string Name => "get_weather";

    /// <summary>Description for the LLM (public abstract - IMPLEMENT).</summary>
    public override string Description =>
        "Gets the current weather for a given city.";

    /// <summary>
    /// JSON Schema of the parameters (protected abstract - IMPLEMENT).
    /// </summary>
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
        {
            "type": "object",
            "properties": {
                "city": {
                    "type": "string",
                    "description": "City name"
                },
                "units": {
                    "type": "string",
                    "enum": ["celsius", "fahrenheit"],
                    "description": "Temperature units"
                }
            },
            "required": ["city"]
        }
        """);

    /// <summary>
    /// Internal logic of the tool (protected abstract - IMPLEMENT).
    /// The public ExecuteAsync handles observability automatically.
    /// </summary>
    protected override async Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // Deserialize the arguments
        var args = JsonConvert.DeserializeAnonymousType(
            argumentsJson,
            new { city = "", units = "celsius" });

        // Tool logic...
        await Task.Delay(100, cancellationToken);

        return JsonConvert.SerializeObject(new
        {
            args!.city,
            temperature = 22,
            args.units,
            condition = "sunny"
        });
    }
}
```

### Registering Tools in a Step

The model is offered the agent's tools (`agent.Tools`) plus the Step's own, which can be assigned on the Step itself:

<!-- snippet: with sentiment-step weather-tool -->
<!-- snippet: context
using MyProject.Steps;
using MyProject.Tools;
LlmAgent agent = null!;
-->
```csharp
var sentimentStep = new SentimentAnalysisStep(agent)
{
    Tools = [new WeatherTool()]
};
```

---

## Observability Guide

The framework implements **4 observability pillars**, each with its own APIs and destinations:

| Pillar | API | Purpose | Common Destinations |
|--------|-----|---------|---------------------|
| **Logs** | `ILogger` | Debugging, errors | Console, Files, Seq |
| **Traces** | `Activity` (OpenTelemetry) | Distributed tracing | Jaeger, Zipkin, App Insights |
| **Metrics** | `System.Diagnostics.Metrics` (Meter `AITaskAgent.Pipeline`) | Aggregated telemetry | Prometheus, Grafana |
| **Events** | `IEventChannel` | Real-time UI updates | SSE, WebSocket, SignalR |

### Observability Flow of a Step

`Pipeline` executes each Step through a chain of middlewares: first those registered in
`PipelineMiddlewareRegistry` and then the internal `ObservabilityMiddleware` → `TimeoutMiddleware`
→ `RetryMiddleware`:

```
ObservabilityMiddleware.InvokeAsync()
│
├─1. TRACES: StartActivity("Step.{Name}")
│   ├─ SetTag("step.name", Name)
│   ├─ SetTag("step.type", GetType().Name)
│   └─ SetTag("correlation.id", context.CorrelationId)
│
├─2. TRACES HOOK: EnrichActivityBefore(activity, input, context)
│   └─ [Your code] - Adds custom tags before execution
│
├─3. EVENTS: StepStartedEvent (AttemptNumber = 1)
│   ├─ HOOK: EnrichStartedEvent(baseEvent, input, context)
│   └─ context.SendEventAsync() → context.EventChannel
│
├─4. TimeoutMiddleware (step.Timeout or DefaultStepTimeout)
│   └─ RetryMiddleware [RETRY LOOP: MaxRetries attempts in total]
│       ├─ Attempt > 1: waits MillisecondsBetweenRetries (100 ms by default; counts against the timeout;
│       │   not after a fallback switch), then EVENTS: StepStartedEvent { AttemptNumber } (not enriched)
│       │
│       ├─ step.ExecuteAsync(input, context, attempt, lastStepResult) ← YOUR LOGIC
│       │   └─ StepBase: postProcess hook on a result without error
│       │
│       ├─ Exception or error with OriginalException: no retry
│       │   (unless SwitchToNextFallback); FinalizeAsync and end
│       ├─ Error without exception: retry with feedback
│       │
│       ├─ VALIDATION - Structural:
│       │   ├─ result.ValidateAsync(context)
│       │   └─ On failure: EVENTS: StepValidationEvent { ValidationType: "structural" } and retry
│       │
│       ├─ VALIDATION - Semantic (IStep.ValidateAsync → IStepValidator):
│       │   └─ On failure: EVENTS: StepValidationEvent { ValidationType: "semantic" } and retry
│       │
│       ├─ METRICS: aitaskagent.step.retries on every recoverable failure, the last attempt's included
│       └─ Success: FinalizeAsync(result), then the onFinalize hook
│
├─5. TRACES: SetTag("step.duration_ms"), SetTag("step.success"), SetStatus(OK/Error)
│
├─6. TRACES HOOK: EnrichActivityAfter(activity, result, context)
│   └─ [Your code] - Adds custom tags after execution
│
├─7. METRICS: aitaskagent.step.executions, aitaskagent.step.duration
│   └─ aitaskagent.step.errors on error
│
└─8. EVENTS: StepCompletedEvent (incluye StepResult)
    ├─ HOOK: EnrichCompletedEvent(baseEvent, result, context)
    └─ context.SendEventAsync() → context.EventChannel
```

### Observability Flow in BaseLlmStep (Additional)

`BaseLlmStep` adds LLM-specific observability **on top of** that of the Step:

```
BaseLlmStep.ExecuteAsync()
│
├─ [For each LLM iteration, up to MaxToolIterations]
│   ├─ TRACES: StartActivity("LLM.Invoke", ActivityKind.Client)
│   │   └─ SetTag("llm.model", model)
│   │   └─ SetTag("llm.provider", LLM service)
│   │   └─ SetTag("llm.iteration", n) / SetTag("llm.has_tools", ...)
│   │
│   ├─ LOGS: LogDebug("LLM invoke starting (iteration ...)")
│   │
│   ├─ [LLM call] → EVENTS: LlmResponseEvent (per streaming chunk and final response)
│   │
│   ├─ TRACES: SetTag("llm.tokens_used"), prompt/completion/cached/reasoning tokens, "llm.cost_usd",
│   │          "llm.finish_reason"; Error status when the call fails
│   ├─ LOGS: LogInformation("LLM call of step ...") with model, duration, tokens and cost
│   ├─ METRICS: aitaskagent.llm.duration, aitaskagent.llm.requests,
│   │           aitaskagent.llm.tokens, aitaskagent.llm.cost
│   │
│   └─ If there are tool calls:
│       └─ [See the Tools flow below]
│
└─ Tokens and cost in the result (TokensUsed, CostUsd) and in context.Metadata
```

### Observability Flow in Tools

`BaseLlmStep` runs each tool call through `ToolInvoker.InvokeAsync()`, which measures any `ITool`; `LlmTool` adds its hooks
and the events (called directly, without the invoker, an `LlmTool` opens the same span itself):

```
ToolInvoker.InvokeAsync(tool, argumentsJson, context, stepName, logger, cancellationToken)   ← any ITool
│
├─ TRACES: StartActivity("Tool.{Name}")
│   └─ SetTag("tool.name", Name)
│   └─ SetTag("step.name", stepName)
│   └─ SetTag("correlation.id", context.CorrelationId)
│
├─ LOGS: LogInformation("Tool {ToolName} called ..."); arguments and result only at Trace
│
└─ tool.ExecuteAsync(...); on return: Activity.SetStatus(OK/Error), "tool.duration_ms", "tool.success",
   METRICS: aitaskagent.tool.executions, aitaskagent.tool.duration

LlmTool.ExecuteAsync(argumentsJson, context, stepName, logger, cancellationToken)
│
├─ TRACES HOOK: EnrichActivityBefore(activity, argumentsJson, context)
│
├─ EVENTS: ToolStartedEvent (AdditionalData["parameters"])
│   └─ HOOK: EnrichStartedEvent → context.SendEventAsync()
│
├─ InternalExecuteAsync(argumentsJson, context, logger, ct) ← YOUR LOGIC
│
├─ LOGS: LogError (LogWarning for a ToolErrorException) + rethrow on failure
│
├─ TRACES HOOK: EnrichActivityAfter
│
└─ EVENTS: ToolCompletedEvent
    └─ HOOK: EnrichCompletedEvent → context.SendEventAsync()
```

### Observability Flow in Pipeline

The Pipeline handles observability at the level of the full execution:

```
Pipeline.ExecuteAsync(name, steps, input, context, ...)
│
├─ TRACES: StartActivity("Pipeline.{name}")
│   └─ SetTag("pipeline.name", name)
│   └─ SetTag("correlation.id", context.CorrelationId)
│   └─ SetTag("pipeline.step_count", steps.Count)
│   └─ SetTag("pipeline.timeout_ms", timeout)
│
├─ EVENTS: SendEventAsync(PipelineStartedEvent)
├─ METRICS: aitaskagent.pipeline.executions
│
├─ [For each Step]
│   └─ middleware chain ← [See the Step flow above]
│
├─ TRACES: Activity.SetStatus(OK/Error)
├─ METRICS: aitaskagent.pipeline.duration
│
└─ EVENTS: SendEventAsync(PipelineCompletedEvent)
```

---

## System Events

### Event Table and Origin

| Event | Sent from | When | Properties |
|-------|-----------|------|------------|
| `PipelineStartedEvent` | `Pipeline.ExecuteAsync()` | Pipeline start | `PipelineName`, `TotalSteps`, `CorrelationId` |
| `PipelineCompletedEvent` | `Pipeline.ExecuteAsync()` | Pipeline end | `Success`, `Duration`, `ErrorMessage` |
| `StepStartedEvent` | `ObservabilityMiddleware` (attempt 1) and `RetryMiddleware` (retries) | Start of each attempt | `StepName`, `StepPath`, `AttemptNumber`, `AdditionalData`, `Display` |
| `StepValidationEvent` | `RetryMiddleware` | When a validation fails | `IsValid`, `ValidationError`, `ValidationType`, `AttemptNumber` |
| `StepCompletedEvent` | `ObservabilityMiddleware` | End of each step | `Success`, `Duration`, `ErrorMessage`, `AdditionalData`, `StepResult`, `Display` |
| `StepProgressEvent` | Manual (your code) | During execution | `Message`, `CurrentProgress`, `TotalProgress` |
| `LlmResponseEvent` | `BaseLlmStep` | Each streaming chunk and the final response | `Content`, `IsThinking`, `FinishReason`, `TokensUsed`, `CostUsd`, `ToolCalls` |
| `ToolStartedEvent` | `LlmTool.ExecuteAsync()` | Start of tool | `ToolName`, `StepName`, `AdditionalData` (`parameters`: the JSON arguments of the call), `Display` |
| `ToolCompletedEvent` | `LlmTool.ExecuteAsync()` | End of tool | `Success`, `Duration`, `ErrorMessage`, `Display`, `AdditionalData` (`parameters` and, if it goes well, `result`: the returned text, untruncated; the same keys as `McpToolWrapper`) |

`Display` is the optional text a step or tool wants shown for that moment (see [Display text](../docs/guides/event-system.md#display-text)); it is null unless the step or tool declares a template or a registered `IDisplayTextProvider` supplies one.

There are more events in `AITaskAgent.Abstractions/Observability/Events/` (`StepRoutingEvent`, `PipelineSuspendedEvent`/`PipelineResumingEvent`/`PipelineResumedEvent`, `BranchStartedEvent`/`BranchCompletedEvent`, `LoopExhaustedEvent`, `StepTimeoutEvent`) and in `AITaskAgent.Extensions.Llm/Observability/Events/` (`TagStartedEvent`/`TagCompletedEvent`, and `LlmRequestEvent`, which an LLM step sends with the prompts it is about to send, only on the first attempt of a round, not on retries).

### Logging Events

`EventChannel` does not know the concrete events: if `EventLogLevel` is different from `LogLevel.None`, it calls
`evt.WriteLog(logger, level)` for each event, including the `SuppressFromUser` ones. `IProgressEvent.WriteLog` has a
default implementation with the common fields (`EventType`, `StepName`, `CorrelationId`);
`ProgressEventBase` declares it `virtual` and `LlmResponseEvent` overrides it to include `FinishReason`,
`TokensUsed` and the size of the content; its text is written only at `Trace`, where the streamed chunks go too. A custom event can override `WriteLog` to log its own fields.

To create an event of your own, derive a record from `ProgressEventBase` with a unique `EventType` and send it with
`context.SendEventAsync(...)`, copying `context.CorrelationId` into it: subscribers filtered by execution skip events
without it. To add data to the framework's own `step.started` / `step.completed` events instead, use the
`EnrichStarted` / `EnrichCompleted` hooks or the overrides above. See [Custom Events](../docs/extensibility/custom-events.md).

The default level depends on how the channel is created: `EventChannelOptions.EventLogLevel` is `None`, DI registration
(`AddAITaskAgentCore`, which `AddAITaskAgent` calls) uses `ObservabilityOptions.EventLogLevel` (`Debug` by default) and the
`new EventChannel()` constructor uses `Information`.

### Subscribing to Events (System.Threading.Channels)

`EventChannel` uses `System.Threading.Channels` for asynchronous event delivery:

<!-- snippet: context
IServiceProvider serviceProvider = null!;
CancellationToken cancellationToken = default;
-->
```csharp
// Get the channel (registered in DI as IEventChannel, or context.EventChannel)
IEventChannel eventChannel = serviceProvider.GetRequiredService<IEventChannel>();

// Option 1: handler subscription (processed in the background; Dispose to unsubscribe)
using IDisposable handlerSubscription = eventChannel.Subscribe((evt, ct) =>
{
    switch (evt)
    {
        case StepStartedEvent started:
            Console.WriteLine($"Step {started.StepName} started");
            break;

        case StepValidationEvent validation:
            if (!validation.IsValid)
                Console.WriteLine($"Validation failed: {validation.ValidationError}");
            break;

        case StepCompletedEvent completed:
            Console.WriteLine($"Step {completed.StepName} completed in {completed.Duration.TotalMilliseconds}ms");
            break;

        case ToolCompletedEvent tool:
            Console.WriteLine($"Tool {tool.ToolName} executed");
            break;
    }
    return Task.CompletedTask;
});

// Option 2: IEventSubscription (unsubscribes when disposed)
await using IEventSubscription subscription = eventChannel.CreateSubscription(capacity: 100);

await foreach (IProgressEvent evt in subscription.Reader.ReadAllAsync(cancellationToken))
{
    // Process events...
}
// Leaving the using unsubscribes
```

Both accept an optional `correlationId` to receive only the events of one run.

### SSE (Server-Sent Events) Integration

<!-- snippet: in class EventsController(IEventChannel _eventChannel) : Microsoft.AspNetCore.Mvc.ControllerBase -->
<!-- snippet: context
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
-->
```csharp
// In an ASP.NET Core controller
[HttpGet("events")]
public async Task StreamEvents(CancellationToken ct)
{
    Response.ContentType = "text/event-stream";
    
    await using IEventSubscription subscription = _eventChannel.CreateSubscription();
    
    await foreach (IProgressEvent evt in subscription.Reader.ReadAllAsync(ct))
    {
        // StepCompletedEvent.StepResult holds the live result: a router's NextSteps are step instances, and
        // StepBase.Resume points back to the step itself, so Newtonsoft stops with a self-referencing loop. Send it without it.
        IProgressEvent payload = evt is StepCompletedEvent completed ? completed with { StepResult = null } : evt;
        string json = JsonConvert.SerializeObject(payload);
        await Response.WriteAsync($"data: {json}\n\n", ct);
        await Response.Body.FlushAsync(ct);
    }
}
```

---

## Metrics

### Instruments

The framework does not expose a collector of its own: it registers native `System.Diagnostics.Metrics` instruments in the
Meter `AITaskAgent.Pipeline` (version `1.0.0`) and the traces in the `ActivitySource` `AITaskAgent`. They are collected with
any `MeterListener` or with OpenTelemetry (`AddMeter("AITaskAgent.Pipeline")`, `AddSource("AITaskAgent")`). The
instruments are `internal`: to record metrics of your own, create your own `Meter`
([OpenTelemetry - Adding your own metrics](../docs/guides/opentelemetry.md#adding-your-own-metrics)). The tool
instruments are recorded by `ToolInvoker`, which the LLM step's tool loop uses for every `ITool`, so MCP tools
(`McpToolWrapper`) are measured too.

| Instrument | Type | Recorded from | Tags |
|------------|------|---------------|------|
| `aitaskagent.pipeline.executions` | Counter | `Pipeline` | `pipeline.name` |
| `aitaskagent.pipeline.duration` | Histogram (ms) | `Pipeline` | `pipeline.name`, `step.success` |
| `aitaskagent.step.executions` | Counter | `ObservabilityMiddleware` | `step.name`, `step.success` |
| `aitaskagent.step.duration` | Histogram (ms) | `ObservabilityMiddleware` | `step.name` |
| `aitaskagent.step.errors` | Counter | `ObservabilityMiddleware` | `step.name` |
| `aitaskagent.step.retries` | Counter | `RetryMiddleware` | `step.name` |
| `aitaskagent.llm.requests` | Counter | `BaseLlmStep` | `llm.model`, `llm.provider` |
| `aitaskagent.llm.tokens` | Counter | `BaseLlmStep` | `llm.model`, `llm.provider` |
| `aitaskagent.llm.cost` | Counter | `BaseLlmStep` | `llm.model`, `llm.provider` |
| `aitaskagent.llm.duration` | Histogram (ms) | `BaseLlmStep` | `llm.model`, `llm.provider` |
| `aitaskagent.tool.executions` | Counter | `ToolInvoker` | `tool.name`, `step.success` |
| `aitaskagent.tool.duration` | Histogram (ms) | `ToolInvoker` | `tool.name` |

---

## Pipeline Configuration

### Creating and Running a Pipeline

<!-- snippet: with data-validation-step sentiment-step -->
<!-- snippet: context
using MyProject.Steps;
LlmAgent agent = null!;
ILoggerFactory loggerFactory = null!;
IEventChannel myEventChannel = null!;
class SaveResultsStep() : StepBase("SaveResults", typeof(object), typeof(object))
{
    protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        => Task.FromResult(input);
}
-->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Conversation.Context;

// Create the steps (SaveResultsStep: a step of your own). Each step receives the previous result; when the type
// differs, its Value is rewrapped in the input type the step declares (SentimentData fits StepResult<object>).
IReadOnlyList<IStep> steps = [
    new SentimentAnalysisStep(agent),
    new DataValidationStep(),
    new SaveResultsStep()
];

// Create the pipeline (with DI, resolve IPipeline)
var pipeline = new Pipeline(
    defaultPipelineTimeout: TimeSpan.FromMinutes(5),
    defaultStepTimeout: TimeSpan.FromSeconds(30),
    loggerFactory: loggerFactory);

// Configure the context (CorrelationId is generated). The example has an LLM step,
// which requires an LlmPipelineContext; without LLM steps new PipelineContext(...) is enough.
var context = new LlmPipelineContext(myEventChannel);   // optional EventChannel

// Run: the input is wrapped in the input type of the first step
IStepResult result = await pipeline.ExecuteAsync(
    "MyPipeline",
    steps,
    "...",
    context);

if (result.HasError)
{
    Console.WriteLine($"Error: {result.Error?.Message}");
}
```

---

## Type Flow in the Pipeline (CRITICAL)

### Fundamental Principle: End-to-End Typed Pipeline

The pipeline must maintain **type safety** across the whole flow. Each step:
- Receives a **concrete type** as input (not the base `StepResult`)
- Produces a **concrete type** as output
- The next step declares which type it expects to receive

**Common Problem**: Using the base `StepResult` in signatures causes loss of type. When interpolating `$"{previousResult}"` `.ToString()` is called and you get the C# type name instead of the content.

### The IntentionAnalyzer → Router → Route Steps Pattern

```
┌─────────────────────────────────────────────────────────────────────┐
│  UserInput (e.g. StepResult<string>)                                │
└─────────────────────────────────────────────────────────────────────┘
                              │
                              ▼
┌─────────────────────────────────────────────────────────────────────┐
│  IntentionAnalyzerStep<TIn>                                         │
│  ─────────────────────────────                                      │
│  Options: IList<IntentionOption> (Id + Description)                 │
│  Input:  TIn (the user text)                                        │
│  Output: LlmIntentionResult (LlmStepResult<Intention>, IRouterResult)│
│                                                                     │
│  Intention contains:                                                │
│   ├── SelectedOption - Id of the chosen option                      │
│   ├── SelectionReason - Why it was chosen                           │
│   ├── DetailedPrompt - Reworded prompt for the next step            │
│   ├── UserFeedback - Message and clarifying questions for the UI    │
│   └── ExtraInformation - Data extracted from the message            │
│                                                                     │
│  The option catalog (Id: Description) is added to the system prompt │
│  and structural validation rejects a SelectedOption outside it.     │
└─────────────────────────────────────────────────────────────────────┘
                              │
                              ▼
┌─────────────────────────────────────────────────────────────────────┐
│  RouterStep (SwitchStep<IRouterResult>)                             │
│  ────────────────────────────                                       │
│  Routes: Dictionary<string, IStep> + optional defaultRoute          │
│  Input:  IRouterResult (LlmIntentionResult)                         │
│  Output: the SAME input result                                      │
│                                                                     │
│    KEY PRINCIPLE: the Router is TRANSPARENT to the data flow        │
│      - It only decides which route to take from SelectedOption      │
│        (case-insensitive)                                           │
│      - It does NOT transform the data, it passes it as is           │
│      - It is a "switch" that routes, not a transformer              │
└─────────────────────────────────────────────────────────────────────┘
                              │
              ┌───────────────┼───────────────┐
              ▼               ▼               ▼
┌────────────────┐  ┌────────────────┐  ┌────────────────┐
│  Route: LLM    │  │  Route: RAG    │  │  Route: Chat   │
├────────────────┤  ├────────────────┤  ├────────────────┤
│ Input: LlmInt- │  │ Input: LlmInt- │  │ Input: LlmInt- │
│ entionResult   │  │ entionResult   │  │ entionResult   │
│                │  │                │  │                │
│ Uses:          │  │ Uses:          │  │ Uses:          │
│ .Value         │  │ .Value         │  │ .Value         │
│ .Detailed      │  │ .ExtraInfor-   │  │ .UserFeedback  │
│ Prompt         │  │ mation →       │  │ → Format the   │
│                │  │ Search the DB  │  │ response       │
│                │  │ → LLM          │  │                │
└────────────────┘  └────────────────┘  └────────────────┘
```

### Type Flow Rules

1. **IntentionAnalyzerStep<TIn>**
   - **Input**: Free text (any `TIn : IStepResult`)
   - **Output**: `LlmIntentionResult` (`Value` is `Intention`)
   - Uses the `Description` of each `IntentionOption` to present the options to the LLM

2. **RouterStep**
   - **Input**: `IRouterResult` (implemented by `LlmIntentionResult`)
   - **Output**: the same input result (IDENTICAL)
   - The Router does **NOT modify the data**, it only selects the route
   - Each route points to a different step or sub-pipeline

3. **First Step of Each Route**
   - **Input**: `LlmIntentionResult`
   - **Can be any kind of step**, not necessarily LLM:
     - **LLM Step**: Uses `input.Value.DetailedPrompt` for the prompt
     - **RAG Step**: Uses `input.Value.ExtraInformation` to search, enriches context
     - **Action Step**: Uses `input.Value.SelectedOption` to decide the action
     - **Conversion Step**: Formats `input.Value.UserFeedback` for the response

### Example of a Correctly Typed Step

```csharp
// CORRECT: the step declares the exact type it expects
public class StoryWriterStep(LlmAgent agent)
    : BaseLlmStep<LlmIntentionResult, LlmStringStepResult>("StoryWriter", agent, prompt: string.Empty)
{
    protected override Task<string?> BuildUserMessageAsync(
        IStepResult input,
        PipelineContext context)
    {
        // Typed, safe access to the value (BaseLlmStep<TIn, TOut> has already converted the input to TIn)
        Intention? intention = ((LlmIntentionResult)input).Value;

        return Task.FromResult<string?>($"""
            Write a story based on:
            {intention?.DetailedPrompt}

            Style: {intention?.ExtraInformation.GetValueOrDefault("style")}
            """);
    }
}
```

```csharp
// WRONG: a generic result loses the type
public class BadStep(LlmAgent agent)
    : BaseLlmStep<StepResult<object>, LlmStringStepResult>("Bad", agent, prompt: string.Empty)
{
    protected override Task<string?> BuildUserMessageAsync(
        IStepResult input,  // ← the type is lost
        PipelineContext context)
    {
        // input.Value is object?, type safety is lost
        // $"{input.Value}" calls ToString() → the C# type name
        return Task.FromResult<string?>($"{input.Value}"); // ← BUG!
    }
}
```

### Implementation Checklist

- [ ] `IntentionAnalyzerStep<TIn>` receives the text, produces `LlmIntentionResult`
- [ ] `RouterStep` receives and produces the **same result** (transparent)
- [ ] First step of each route declares `LlmIntentionResult` as input
- [ ] Never interpolate `$"{result}"` directly - access `.Value.PropertyName`
- [ ] Non-LLM steps of a route can also receive `LlmIntentionResult` and extract what they need

---

## Best Practices

### Do

- **One public type per file** (except small related records)
- **Prefer `IEnumerable<T>` over `List<T>`** when you only iterate
- **Use hooks for observability** instead of inline code
- **Validate results** with `ValidateAsync()` or `IStepValidator` validators (`AddValidator`)
- **Use `class` for Results** that need a setter for Value
- **Document all public members with XML comments**

### Avoid

- **`sealed` on base classes** - The framework is extensible by inheritance and by extensions (`IExtension`)
- **Creating unnecessary Lists** - Use IEnumerable and lazy evaluation
- **Logic in constructors** - Use appropriate async methods
- **Ignoring CancellationToken** - Always propagate it
- **Swallowing exceptions** - Let the framework handle them

---

## License

MIT
