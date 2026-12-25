# Core Concepts

## Terminology

### Step
A unit of work in the pipeline. Implements `IStep` or `IStep<TIn, TOut>`.

### StepResult
The output of a step. Implements `IStepResult` or `IStepResult<T>`.

### Pipeline
`sealed class Pipeline : PipelineRuntimeBase, IPipeline`. A DI singleton that runs steps
sequentially through a middleware chain. Resolve `IPipeline` — it is not a static class.

### PipelineContext
Shared state across all steps in a pipeline execution:
- Conversation history (`Conversation`), **only in `LlmPipelineContext`** (assembly `AITaskAgent.Extensions.Llm`); the base `PipelineContext` has none
- Step results cache (`StepResults`, keyed by step path)
- Metadata dictionary (`Metadata`)
- Event channel (`EventChannel`, `SendEventAsync`)
- Current position in the execution tree (`CurrentStepPath`)
- Service access (`ServiceProvider`)

Built by `PipelineContextFactory`, which is registered in DI and also arms a static
`PipelineContextFactory.Create()` entry point during `UseAITaskAgent()`. With `AddAITaskAgent()` the factory is the
`LlmPipelineContextFactory`, so the context is an `LlmPipelineContext`; LLM steps require that type
(`IStep.RequiredContext`) and the pipeline refuses to start with a plain `PipelineContext`.

### LlmProfile and LlmAgent
A profile (`LlmProfile`) is which model a step calls and how: provider, model, inference settings, fallbacks. Profiles
live in `LlmEnvironment.Profiles` (configuration key `Profiles`). An agent (`LlmAgent`) is a profile plus what the model
is told and given: system prompt, tools, skills. Every LLM step runs as an agent (`LlmAgent.FromProfile(profile)` when it
only needs a model). The former `LlmRole` is obsolete; see [Configuration](configuration.md#profiles-and-agents).

### Middleware
Wraps step execution to add cross-cutting concerns (observability, retry, timeout). Registered
globally through `PipelineMiddlewareRegistry`.

### Hook
A delegate attached to one named slot of a step (`StepBase.Hooks`, a `StepHooks`; `LlmStepHooks` for LLM steps) that changes or observes
part of its behaviour without subclassing: post-processing a result, finalization, enrichment of activities and events, and in LLM steps the
request, the message and the response. Hooks can be set in C#, or named in YAML (`hooks:`) from a `HookRegistry`. See
[Steps](steps.md#hooks) and [Hooks and validators](hooks-and-validators.md).

### Validator
A check run on each attempt's result. Step validators (`IStepValidator`, `StepBase.AddValidator`, YAML `validators:`) are the semantic layer;
result validators (`IResultValidator`, `StepBase.AddResultValidator`, YAML `resultValidators:`) join the result's own structural
`ValidateAsync`. A failed validation consumes an attempt and feeds the error back; a validator that throws ends the step without retry
(one bound by name, from YAML or a registry, reports it as a `StepHookException`).

### Extension point
The places where an application adds behaviour without changing the framework: custom steps, middlewares, hooks and validators, events, tools,
LLM providers, extensions and plugins, and run-level hooks (`IPipelineRunHook`). The [extensibility](../extensibility/custom-steps.md) guides cover
each one.

### Extension and plugin

`IExtension` is the unit that adds services and steps to an application (`Register`, plus optional
configuration members). `Info()` declares what the extension is going to register (empty by default);
a host that loads it as a plugin compares it with what `Register` really registered. See
[Custom extensions](../extensibility/custom-extensions.md) and [Plugins](../extensibility/plugins.md).

## Step Lifecycle

See [Middlewares](middlewares.md) for the full chain, the two validation layers, and the four
ways out of the retry loop.

`FinalizeAsync` runs once, after the last attempt — success, final failure or suspension — never per
attempt. The one exception: a cancellation during the wait between two attempts leaves the retry loop
without calling it.
The retry loop happens inside Observability's single call, so only the first attempt's
`StepStartedEvent` comes from the middleware; the rest are emitted by `RetryMiddleware` itself.

## Interfaces vs Classes

| Interface | Base Class | Purpose |
|-----------|------------|---------|
| `IStep` | `StepBase` | Minimal contract |
| `IStep<TIn, TOut>` | `TypedStep<TIn, TOut>` | Type-safe steps |
| `IStepResult` | `StepResult` / `StepResult<T>` | Result contract |
| `ILlmService` | *(none — implement directly)* | LLM providers |
| `ITool` | `LlmTool` | LLM tools |
| `ITools` | `AvailableTools` | Tool registry |
| `IStepValidator` | *(none)* | Pluggable semantic validation |
| `IResultValidator` | *(none)* | Validation of the result itself (`StepBase.AddResultValidator`) |
| `IResume` | `StepBase` | Resuming after a suspension |
| `IDisplayable` | `StepBase` | Display text (`DisplayStart` / `DisplayEnd`) |
| `IEnrichable` | `StepBase` | Observability enrichment (composition via `StepBase.Enrichable`) |
| `IFallbackable` | `StepBase` / `BaseLlmStep` | Provider fallback |
| `ITemplateRendered` | `TinyTemplateRendered` | Prompt rendering |
| `ITemplateProvider` | `FileTemplateProvider` | Named template lookup |

## StepResult Properties

```csharp
public interface IStepResult
{
    bool HasError => Error != null;  // Error occurred
    IStepError? Error { get; set; }  // Error details (Message + OriginalException)
    string StepName { get; }         // Name of the producer step
    string StepType { get; }         // Type name of the producer step
    object? Value { get; }           // Result value
    List<IStep> NextSteps { get; }   // Dynamic routing
    object? SuspendInfo { get; set; }// Set when execution pauses for external input

    Task<(bool IsValid, string? Error)> ValidateAsync(PipelineContext context);
}
```

The presence of `Error.OriginalException` is what separates a fatal failure from a recoverable one:
see [Resilience](resilience.md).

## PipelineContext Usage

<!-- snippet: context
PipelineContext context = null!;
CancellationToken ct = default;
sealed record MyEvent : ProgressEventBase
{
    public override string EventType => "my.event";
}
-->
```csharp
// Access conversation (LlmPipelineContext only; inside a step use context.AsLlmContext(Name).Conversation)
((LlmPipelineContext)context).Conversation.AddUserMessage("Hello");

// Store metadata (reachable from TemplateLlmStep / YAML prompts as {{ context.userid }})
context.Metadata["userId"] = "123";

// Get a previous step result. The key is the step's full path:
// just "AnalyzeText" at the top level, "Parent/Child" when nested,
// "MyLoop/Iter_2/Inner" inside a LoopStep.
var prev = context.StepResults["AnalyzeText"];

// Send event
await context.SendEventAsync(new MyEvent { /* ... */ }, ct);

// Resolve a service from inside a step
var storage = context.ServiceProvider.GetRequiredService<IConversationStorage>();
```
