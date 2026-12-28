# Hooks and Validators

<!-- snippet-context: steps
class MyStep() : TypedStep<StepResult<string>, StepResult<string>>("My")
{
    protected override Task<StepResult<string>> ExecuteAsync(
        StepResult<string> input, PipelineContext context, int attempt, StepResult<string>? lastStepResult, CancellationToken cancellationToken)
        => throw new NotImplementedException();
}
class MyLongStep(string name) : TypedStep<StepResult<string>, StepResult<string>>(name)
{
    public void RequestStop() { }
    protected override Task<StepResult<string>> ExecuteAsync(
        StepResult<string> input, PipelineContext context, int attempt, StepResult<string>? lastStepResult, CancellationToken cancellationToken)
        => throw new NotImplementedException();
}
-->
<!-- snippet-context: services
IServiceCollection services = null!;
-->
## Overview

A **hook** is a delegate a step calls at a fixed point of its lifecycle (a *slot*: `postProcess`, `buildUserMessage`,
`enrichCompleted`...). A **validator** decides whether the result of one attempt is acceptable. Both let you change the
behaviour of a step **without subclassing it**, and both can be attached from C# or by name from YAML (C# or JavaScript).

This guide is the reference for every hook point of the framework:

| Mechanism | Where it lives | Scope |
|-----------|----------------|-------|
| `StepHooks` | `AITaskAgent.Core.Hooks` | Slots every `StepBase` accepts |
| `LlmStepHooks : StepHooks` | `AITaskAgent.LLM.Steps` | Extra slots of `BaseLlmStep` and its subclasses |
| `IStepValidator` / `IResultValidator` | `AITaskAgent.Core.Abstractions` / `AITaskAgent.Core.Hooks` | Semantic and structural validation of each attempt |
| `IHookRegistry` / `HookRegistry` | `AITaskAgent.Core.Hooks` | Named hooks and validators a YAML step references |
| `IHookFactory` / `IValidatorFactory` | `AITaskAgent.Core.Hooks` | Names with a prefix (`js:`) built on demand |
| `IPipelineRunHook` | `AITaskAgent.Core.Abstractions` | Once-per-run preparation for a kind of step |

Use a hook when you need to adjust **one value** of an existing step (the user message, the request, the parsed result,
the telemetry of the step). Use a validator when you need to **reject** an attempt so the step retries. Write a custom
step when the work itself is different.

> [!NOTE]
> Hooks are not the only way to enrich telemetry. Overriding the `Enrich*` methods of `StepBase` and attaching an
> `IEnrichable` do the same for the four `enrich*` slots; how the three combine is explained in
> [Event System - Enriching events](event-system.md#enriching-events).

---

## Quick example

<!-- snippet: with steps -->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Observability.Events;

var step = new MyStep();   // any class that derives from StepBase

step.Hooks = new StepHooks
{
    // After each successful attempt, before validation: may replace the result (the "after" form).
    PostProcess = HookForms.After<PostProcessArgs, IStepResult>(args =>
    {
        if (!args.IsSuspended)
        {
            args.Context.Metadata["lastAttempt"] = args.Attempt;
        }

        return Task.CompletedTask;
    }),

    // Once, with the final result (success or error).
    OnFinalize = args =>
    {
        Console.WriteLine($"{args.Step.Name} finished, error: {args.Result.HasError}");
        return Task.CompletedTask;
    },

    // Adds data to the step.completed event a UI receives.
    EnrichCompleted = args => args.BaseEvent is StepCompletedEvent completed
        ? completed with
        {
            AdditionalData = new Dictionary<string, object?>(completed.AdditionalData) { ["tenant"] = "acme" }
        }
        : args.BaseEvent,
};

step.AddValidator(new DelegateValidator("HasValue", step, args =>
    Task.FromResult<(bool IsValid, string? Error)>(args.Result.Value is null
        ? (false, "The step returned no value.")
        : (true, null))));
```

The same in YAML, with the hooks registered under a name (see [Registering hooks](#registering-hooks-and-validators)):

```yaml
- id: order
  type: LlmStep
  hooks:
    postProcess: OrderHooks.Stamp          # C# method registered in the host or an extension
    buildUserMessage: js:orders.message    # JavaScript function exported by the library "orders"
  validators: [OrderHooks.TotalMatches, js:orders.checkTotal]
  resultValidators: ["schema:Order"]
```

The name **is** the choice of language: `Class.Method` is a C# hook from the registry, `js:<library>.<function>` is a
JavaScript function.

---

## The two forms of a hook

Most slots have one delegate type. Four slots are *around* slots, typed `HookAround<TArgs, T>`:
`postProcess`, `buildUserMessage`, `buildSystemMessage` and `parseResponse`. They accept two forms:

| Form | Delegate | How it works |
|------|----------|--------------|
| **Around** | `HookAround<TArgs, T>` = `Task<T> (TArgs args, Func<Task<T>> next)` | `next()` is the step's built-in behaviour. Not calling it replaces it; calling it lets you wrap it. |
| **After** | `Func<TArgs, Task>` | The step computes its own value first and stores it in a writable member of `args` (`args.Result`, `args.Message`, `args.Error`); the hook changes that member or leaves it. There is no `next`. |

In C# you assign the around delegate directly, or convert an after-form delegate with `HookForms.After<TArgs, T>(...)`:

```csharp
var hooks = new LlmStepHooks
{
    // Around: wraps the built-in parsing.
    ParseResponse = async (args, next) =>
    {
        var (result, error) = await next();
        return result is null && error is null ? (null, "Empty answer") : (result, error);
    },

    // After: the built-in message is already in args.Message.
    BuildUserMessage = HookForms.After<BuildMessageArgs, string?>(args =>
    {
        args.Message += "\n\nAnswer in English.";
        return Task.CompletedTask;
    }),
};
```

From YAML the binder accepts a registered hook of **either** form for an around slot: a method `Task M(PostProcessArgs args)`
is adapted with `HookForms.AfterAsAround`. The after form must return exactly `Task`; a method returning `Task<T>` is
refused, because its value would be silently ignored. JavaScript hooks always use the after form.

---

## Slots of every step (`StepHooks`)

| Slot (YAML) | Property and delegate | Called | May change | If it throws |
|-------------|-----------------------|--------|------------|--------------|
| `postProcess` | `PostProcess`: `HookAround<PostProcessArgs, IStepResult>` (or after form) | After `ExecuteAsync` of **every attempt** that returned no error and did not suspend, before validation | The result (`args.Result`) | `StepHookException`: fatal, no retry |
| `onFinalize` | `OnFinalize`: `Func<FinalizeArgs, Task>` | **Once**, after the last attempt, with the final result (success, error or suspension), after the step's own `FinalizeAsync`. Also when the run is cancelled during the wait between attempts or while validating (see [Lifecycle](#lifecycle-where-each-hook-runs)) | Nothing (notification) | `StepHookException` escapes the retry loop: the step ends in error (see [Errors](#what-happens-when-something-throws)) |
| `enrichActivityBefore` | `EnrichActivityBefore`: `Action<EnrichActivityArgs>` | Before the first attempt, on the `Step.<name>` span | Span tags and display name | Logged as a warning and ignored |
| `enrichStarted` | `EnrichStarted`: `Func<EnrichStartedArgs, StepStartedEvent>` | Before the first `step.started` event is sent | The event (return it) | Logged and ignored; the event before the hook is sent |
| `enrichActivityAfter` | `EnrichActivityAfter`: `Action<EnrichActivityArgs>` | After the retry loop, when it returned a result | Span tags and display name | Logged and ignored |
| `enrichCompleted` | `EnrichCompleted`: `Func<EnrichCompletedArgs, IStepCompletedEvent>` | Before the `step.completed` event is sent | The event (return it) | Logged and ignored; the event before the hook is sent |

Arguments (all records in `AITaskAgent.Core.Hooks`):

| Args | Members |
|------|---------|
| `PostProcessArgs` | `Step`, `Input`, `Result` (settable), `Context`, `Attempt`, `CancellationToken`, `IsSuspended` |
| `FinalizeArgs` | `Step`, `Result` (the final result), `Context`, `CancellationToken` |
| `EnrichActivityArgs` | `Step`, `Activity` (null when nobody listens or tracing is off), `Input` (before) or `Result` (after), `Context` |
| `EnrichStartedArgs` | `Step`, `BaseEvent`, `Input`, `Context` |
| `EnrichCompletedArgs` | `Step`, `BaseEvent`, `Result`, `Context` |

Notes per slot:

- **`postProcess`** runs inside the explicit `IStep.ExecuteAsync` of `StepBase`, so it sees every successful attempt. A
  replaced result must be assignable to the step's `OutputType`; otherwise the step fails with a `StepHookException`.
  After it, the step stamps its result validators on the result.
- **`onFinalize`** is dispatched from the call site, not from the virtual `FinalizeAsync`, so no override can skip it. In
  a `BaseLlmStep` it runs after the conversation has been compacted.
- **`enrichStarted` / `enrichCompleted`** return the event to publish. Events are immutable records: build a new one with
  `with`. `StepStartedEvent.AdditionalData` may be null; copy it before adding keys:

  <!-- snippet: context
  StepBase step = null!;
  -->
  ```csharp
  step.Hooks = new StepHooks
  {
      EnrichStarted = args => args.BaseEvent with
      {
          AdditionalData = new Dictionary<string, object>(args.BaseEvent.AdditionalData ?? []) { ["tenant"] = "acme" }
      },
  };
  ```

  Returning `null` keeps the incoming event. The display text (`Display`) is rendered **after** the enrichment, so the
  template's `data` sees what you added.

### The timeout hook (`OnTimeout`)

`StepHooks` has one more slot, **set from C# only**: `OnTimeout`, a `Func<TimeoutArgs, Task<bool>>`. It is not a `hooks:`
key in YAML, it does not appear in the designer and a JavaScript hook cannot fill it (the property is marked
`[HookCodeOnly]`, which keeps it out of `HookSlots.For`).

`TimeoutMiddleware` calls it when the step's own time limit expires, **before** cancelling the step: the step is still
running and its token is alive. `TimeoutArgs` carries `Step`, `Context`, `Timeout` (the limit that expired) and
`CancellationToken`, which is the run's token, not the step's.

| It returns | Effect |
|------------|--------|
| `false` | The step is cancelled when the hook returns and reported as timed out (`StepTimeoutEvent`, error with a `TimeoutException`) |
| `true` | The step is **not** cancelled: it is expected to end by itself, and whatever it returns (a success, an error, a suspension) is its result. Nothing else bounds it but the run's token |

<!-- snippet: with steps -->
```csharp
var step = new MyLongStep("Import")
{
    Timeout = TimeSpan.FromMinutes(5),
    Hooks = new StepHooks
    {
        // Ask the step to wind down and let it return what it has.
        OnTimeout = args =>
        {
            ((MyLongStep)args.Step).RequestStop();
            return Task.FromResult(true);
        }
    }
};
```

- It is called once per expiry, not per attempt, and never for the pipeline's timeout. The step's limit is put off while
  it runs; the run's is not.
- Answer `true` only when the step really ends by itself: nothing cancels it afterwards except the run's token.
- If it throws, the middleware logs a warning and cancels the step as if there were no hook.
- A step can also override the virtual `OnTimeoutAsync(context, timeout, cancellationToken)` of `StepBase`, whose default
  dispatches this hook; an override that does not call `base` replaces it (`AgentCoordinatorStep` does).

The full contract of the middleware is in
[Middlewares - TimeoutMiddleware](middlewares.md#telling-the-step-before-cancelling-it-itimeoutaware).

---

## Slots of LLM steps (`LlmStepHooks`)

`BaseLlmStep` declares `[HooksType(typeof(LlmStepHooks))]`, so an LLM step (and `LlmStep` in YAML) accepts these slots
besides the generic ones. Assign an `LlmStepHooks` (not a plain `StepHooks`) to `Hooks` to use them from C#.

| Slot (YAML) | Property and delegate | Called | May change | If it throws |
|-------------|-----------------------|--------|------------|--------------|
| `selectConversation` | `Func<SelectConversationArgs, Task>` | First attempt of each round, right after `GetConversationContext` | `args.UseHistory`: `true` = the context's shared conversation, `false` = a fresh empty one | Fatal, no retry, no fallback |
| `onConversationCreated` | `Func<ConversationCreatedArgs, Task>` | First attempt of each round, after the conversation is chosen | Nothing (notification; receives the `ConversationContext`) | Fatal |
| `buildUserMessage` | `HookAround<BuildMessageArgs, string?>` (or after form) | First attempt of each round | `args.Message` (null or empty: an empty user message is sent and the turn is not recorded in the conversation) | Fatal |
| `buildSystemMessage` | `HookAround<BuildMessageArgs, string?>` (or after form) | First attempt of each round, while building the request | `args.Message` | Fatal |
| `configureRequest` | `Func<ConfigureRequestArgs, LlmRequest>` | First attempt of each round, after the request is built and before the JSON response format is applied | The request (return it; `null` keeps the original) | Fatal |
| `onToolLimit` | `Func<ToolLimitArgs, Task<ToolLimitDecision>>` | Each attempt whose tool loop ended without an answer | `ToolLimitDecision.Fail` or `ToolLimitDecision.FinalAnswer(prompt)` | Fatal |
| `parseResponse` | `HookAround<ParseResponseArgs, (IStepResult? Result, string? Error)>` (or after form) | Each attempt, on the model's final response | `args.Result`, `args.Error` | Fatal |

A *round* starts at attempt 1 of an invocation and again when a provider fallback resets the attempt counter. Retries
inside a round reuse the request and only add the error feedback to the conversation, so the message builders and
`configureRequest` do not run again on a retry. `selectConversation` and `onConversationCreated` must be idempotent:
they run again after a fallback. A turn resumed after a suspension is not a new round: `selectConversation`,
`onConversationCreated` and `buildUserMessage` do not run again (nor is `LlmRequestEvent` sent); `buildSystemMessage`
and `configureRequest` do, to rebuild the request. What `onConversationCreated` adds to the conversation is dropped
when the turn ends. It may also clear it (`History.Clear()`): the turn then starts from what the hook leaves, and what
it adds after clearing stays. To use an empty conversation without touching the shared one, use `selectConversation`.

- **`parseResponse`**: an `Error` with text, or a null `Result`, turns the attempt into a recoverable error and the step
  **retries** with that text as feedback, like a failed validator. An exception is fatal.
- **`onToolLimit`**: `ToolLimitArgs.Reason` is `IterationLimit` (`MaxToolIterations` reached) or `LoopCut` (the repeat
  detector or a tool stopped the loop). `FinalAnswer(prompt)` adds the prompt as a user message and calls the model once
  more, in the same attempt, with `tool_choice: none`.
- **`selectConversation`** is dispatched at the call site, after the virtual `GetConversationContext`, so overrides of that
  virtual cannot skip it. Its default (`UseHistory`) is what the virtual chose.

<!-- snippet: context
BaseLlmStep llmStep = null!;
-->
```csharp
using AITaskAgent.Core.Hooks;
using AITaskAgent.LLM.Steps;

llmStep.Hooks = new LlmStepHooks
{
    ConfigureRequest = args => args.Request with { Temperature = 0.1f },

    OnToolLimit = args => Task.FromResult(args.Reason == ToolLimitReason.IterationLimit
        ? ToolLimitDecision.FinalAnswer("Answer with what you have found so far.")
        : ToolLimitDecision.Fail),

    SelectConversation = args =>
    {
        args.UseHistory = false;   // this step always starts from an empty conversation
        return Task.CompletedTask;
    },

    // Generic slots are available too.
    OnFinalize = args => Task.CompletedTask,
};
```

---

## Validators

Validators are not slots: each step keeps two ordered lists.

| | Step validator | Result validator |
|-|----------------|------------------|
| Interface | `IStepValidator` | `IResultValidator` |
| YAML key | `validators:` | `resultValidators:` |
| C# | `step.AddValidator(...)` | `step.AddResultValidator(...)` |
| Delegate form | `Func<ValidateArgs, Task<(bool IsValid, string? Error)>>` | `Func<ResultValidateArgs, Task<(bool IsValid, string? Error)>>` |
| Delegate wrapper | `DelegateValidator(id, step, validate)` | `DelegateResultValidator(id, stepName, validate)` |
| Runs in | Semantic validation (`IStep.ValidateAsync` → `StepBase.Validate`) | Structural validation (`IStepResult.ValidateAsync`) |
| Rejection | `StepValidationEvent` with `ValidationType = "semantic"`, retry | `StepValidationEvent` with `ValidationType = "structural"`, retry |

Both run on every attempt that produced a result without error and did not suspend, after `postProcess`: first the structural validation
(the result's own `ValidateAsync`; the base implementation in `StepResult` runs the attached result validators), then the
semantic one. Within each list the validators run in order and the first rejection wins. A rejection discards the attempt
and the step retries with the error text as feedback while attempts remain (`MaxRetries` is the total number of attempts).
On an `ExecStep` or a `ScriptStep` a retry repeats the whole work; consider `maxRetries: 1` there.

`ValidateArgs` has `Step`, `Result`, `Context`, `CancellationToken` and `As<T>()`; `ResultValidateArgs` has `Result`,
`Value`, `Context`, `CancellationToken` and `As<T>()` (no step: a result validator looks only at the value).

> **Limitation.** A result validator's `CancellationToken` is always `CancellationToken.None`: `IStepResult.ValidateAsync(context)`,
> which runs them, takes no token, so cancelling the run does not reach a result validator that is still working. Keep result
> validators short (they look at a value already produced); a check that does I/O or may take long belongs in a step
> validator, which receives the step's token.

```csharp
using AITaskAgent.Core.Hooks;
using Newtonsoft.Json.Linq;

public static class OrderHooks
{
    [Validator(Description = "The total matches the lines")]
    public static Task<(bool IsValid, string? Error)> TotalMatches(ValidateArgs args)
    {
        JObject? order = args.As<JObject>();
        decimal sum = order?["lines"]?.Sum(l => l.Value<decimal>("amount")) ?? 0;
        return Task.FromResult<(bool, string?)>(sum == order?.Value<decimal>("total")
            ? (true, null)
            : (false, $"The total does not match: the lines add up to {sum}."));
    }

    [ResultValidator(Description = "There is at least one line")]
    public static Task<(bool IsValid, string? Error)> HasLines(ResultValidateArgs args)
        => Task.FromResult<(bool, string?)>(args.As<JObject>()?["lines"] is JArray { Count: > 0 }
            ? (true, null)
            : (false, "The order has no lines."));
}
```

In YAML, `resultValidators` also accepts the built-in `schema:<Name>`: the value must satisfy a schema registered in the
pipeline's `SchemaRegistry` (`SchemaResultValidator`). Repeating the step's own `outputSchema` logs a warning.

---

## Lifecycle: where each hook runs

One invocation of a step goes through the middleware chain
(`your middlewares → ObservabilityMiddleware → TimeoutMiddleware → RetryMiddleware`, see [Middlewares](middlewares.md)):

```
ObservabilityMiddleware (once per step)
├─ span Step.<name>
├─ EnrichActivityBefore      override → Enrichable → hook enrichActivityBefore
├─ EnrichStartedEvent        override → Enrichable → hook enrichStarted → Display → send step.started (attempt 1)
├─ TimeoutMiddleware
│   ├─ the step's limit expires: OnTimeoutAsync (virtual) → hook OnTimeout, then the step is cancelled unless it answered true
│   └─ RetryMiddleware (attempt loop)
│       ├─ attempt > 1: wait, send step.started (NOT enriched)
│       ├─ IStep.ExecuteAsync
│       │   ├─ ExecuteAsync (your step)
│       │   │   └─ LLM step, first attempt of a round:
│       │   │        selectConversation → onConversationCreated → buildUserMessage
│       │   │        → buildSystemMessage → configureRequest
│       │   │      every attempt: tool loop → onToolLimit → parseResponse
│       │   └─ no error and not suspended: postProcess → output type check → stamp result validators
│       ├─ exception / error with an exception: fatal (fallback asked first) → finalize
│       ├─ error without exception: retry
│       ├─ structural validation: result.ValidateAsync → resultValidators
│       ├─ semantic validation: Validate → validators
│       └─ success or last attempt: FinalizeAsync (virtual) → hook onFinalize
├─ span tags step.duration_ms, step.success
├─ EnrichActivityAfter       override → Enrichable → hook enrichActivityAfter
├─ metrics
└─ EnrichCompletedEvent      override → Enrichable → hook enrichCompleted → Display → send step.completed
```

Consequences worth knowing:

- `onFinalize` runs **before** `enrichActivityAfter` and `enrichCompleted`: `FinalizeAsync` happens inside the retry
  loop, the completion enrichment after it returns.
- `FinalizeAsync` and `onFinalize` also run when the token is cancelled outside the step: during the wait between
  attempts (`MillisecondsBetweenRetries`) or while a validator runs. The step is finalized once with an error result
  that carries the `OperationCanceledException`, as when the step itself is cancelled.
- The enrichment covers **only the first attempt**: the `step.started` event of each retry is built by `RetryMiddleware`
  and goes through no enrichment.
- When an exception escapes the retry loop, `enrichActivityAfter` and `enrichCompleted` are **not** called; the failed
  `step.completed` event is built without enrichment.
- In each `Enrich*` method of `StepBase` the attached `Enrichable` runs first and the hook receives what it returned.

---

## What happens when something throws

| Who throws | Effect |
|------------|--------|
| An `enrich*` **hook** (C# or JavaScript) | Logged as a warning (`Enrichment hook '...' of step ... failed and was ignored`) and ignored |
| An `Enrichable` or an override of `EnrichActivityBefore` / `EnrichStartedEvent` | Not caught: the step does not run and no `step.completed` event is sent; the pipeline turns the exception into an error result |
| An `Enrichable` or an override of `EnrichActivityAfter` / `EnrichCompletedEvent` | Not caught: a successful step is reported as a failed `step.completed` event and the pipeline stops with an error result |
| `postProcess` and every LLM slot | `StepHookException` (names the hook and the step): fatal, no retry; the step is finalized with the error. `BaseLlmStep` only switches provider for an `LlmProviderException`, so no fallback either |
| A validator bound from YAML or wrapped in `DelegateValidator` / `DelegateResultValidator` | `StepHookException`: the step is finalized and ends in error without retry |
| Any other validator (`IStepValidator`, `IResultValidator`, an override of `ValidateAsync`) | The exception is kept as the error's `OriginalException`; the step is finalized and ends in error without retry |
| `onFinalize` | `StepHookException` escapes `RetryMiddleware`; `ObservabilityMiddleware` sends a failed `step.completed` and the pipeline turns it into an error result |
| `OnTimeout` (or an override of `OnTimeoutAsync`) | Logged as a warning by `TimeoutMiddleware` and handled as `false`: the step is cancelled and reported as timed out |
| A validator returns `(false, error)` / `parseResponse` sets `Error` | Not an exception: the attempt is retried while attempts remain |

`OperationCanceledException` is never wrapped: `HookDispatch` lets it through.

> [!NOTE]
> A validator that throws ends the step: it is not retried. Return `(false, error)` when the model should get another
> attempt with the error as feedback. An `OperationCanceledException` thrown by a validator is not a validator failure: if the run's token is
> cancelled it is handled as a cancellation (the step is finalized with it), otherwise it propagates.

---

## Registering hooks and validators

### From C# code

Assign the record and add validators on the step instance, as in the [quick example](#quick-example). `Hooks` is
replaced as a whole, never mutated; `StepHooks` and `LlmStepHooks` are records, so `with` gives you a copy with one
slot changed:

<!-- snippet: context
BaseLlmStep llmStep = null!;
-->
```csharp
llmStep.Hooks = (llmStep.Hooks as LlmStepHooks ?? new LlmStepHooks()) with
{
    OnToolLimit = args => Task.FromResult(ToolLimitDecision.Fail)
};
```

### By name, for YAML

A YAML step references hooks by name. The binder resolves each name in this order:

| YAML key | Resolution order |
|----------|------------------|
| `hooks:` (slot → name) | 1. an `IHookFactory` whose `Prefix` starts the name (`js:`); 2. `IHookRegistry`, kind `Hook`, of either form |
| `validators:` | 1. an `IValidatorFactory` by prefix; 2. an `IStepValidator` registered in DI whose `Id` equals the name; 3. `IHookRegistry`, kind `StepValidator` |
| `resultValidators:` | 1. `schema:<Name>`; 2. an `IValidatorFactory` by prefix; 3. an `IResultValidator` in DI by `Id`; 4. `IHookRegistry`, kind `ResultValidator` |

Every problem is a build error that names the step: unknown slot (the valid ones are listed), unknown name (the registered
ones are listed), a name of another kind, a wrong signature (both are shown), or a validator name defined both in DI and in
the registry. Names are unique across kinds in the registry: registering one twice throws.

**1. Registry, directly.** `GetOrAddHookRegistry()` (namespace `AITaskAgent.Configuration`) returns the collection's
`HookRegistry`, creating it on first use, and the YAML registration keeps it:

<!-- snippet: with order-hooks -->
```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Hooks;

services.GetOrAddHookRegistry()
    .Add("OrderHooks.Stamp", HookKind.Hook, (Func<PostProcessArgs, Task>)OrderHooks.Stamp, "Stamps the total")
    .Add("OrderHooks.TotalMatches", HookKind.StepValidator,
        (Func<ValidateArgs, Task<(bool IsValid, string? Error)>>)OrderHooks.TotalMatches);
```

**2. Attributes, from an extension.** Mark `public static` methods of a public class with `[Hook]`, `[Validator]` or
`[ResultValidator]` and register the assembly from an `IExtension`. The name is `[Hook(Name = ...)]` or `Class.Method`
(nested classes as `Outer.Inner.Method`, no namespace); validators are always `Class.Method`.

<!-- snippet: name order-hooks -->
<!-- snippet: with services -->
```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;

public static class OrderHooks
{
    [Hook(Description = "Stamps the total of the order")]
    public static Task Stamp(PostProcessArgs args)
    {
        args.Context.Metadata["order.stampedAt"] = DateTimeOffset.UtcNow;
        return Task.CompletedTask;
    }

    [Validator]
    public static Task<(bool IsValid, string? Error)> TotalMatches(ValidateArgs args)
        => Task.FromResult<(bool IsValid, string? Error)>((true, null));
}

public sealed class OrderExtension : IExtension
{
    public string Name => "Orders";

    public void Register(IExtensionBuilder builder)
        => builder.AddHooksFromAssembly(typeof(OrderHooks).Assembly);
}

services.AddExtension<OrderExtension>();
```

`AddAllFromAssembly` (in `AITaskAgent.Extensions.Llm`) registers hooks together with steps, tools and templates. Hooks
registered this way have source `di` in `IHookRegistry.List()`.

> [!NOTE]
> `AddResponseTypesFromAssembly` / `[ResponseType]` only add a `RegisteredResponseType` service; in a plain host nothing
> reads it into the YAML `SchemaRegistry`, so `schema:<Name>` does not see those types unless the host registers the
> schema itself.

**3. DI services, for validators.** Register an `IStepValidator` or `IResultValidator` and use its `Id` in YAML:

<!-- snippet: with services -->
<!-- snippet: context
sealed class NoDuplicatesValidator : IStepValidator
{
    public string Id => "Findings.NoDuplicates";
    public Task<(bool IsValid, string? Error)> ValidateAsync(IStepResult result, PipelineContext context, CancellationToken cancellationToken)
        => Task.FromResult<(bool IsValid, string? Error)>((true, null));
}
-->
```csharp
services.AddSingleton<IStepValidator, NoDuplicatesValidator>();   // Id => "Findings.NoDuplicates"
```

### From JavaScript

With `services.AddScriptExtension()` (package `AITaskAgent.Extensions.Script`) the YAML accepts `js:<library>.<function>`
for hooks and validators; the library must be registered with `services.AddScriptLibrary(new ScriptLibrary(name, source))`
when the pipeline is built.

```yaml
- id: order
  type: LlmStep
  hooks:
    postProcess: js:orders.stamp
    onToolLimit: js:orders.finalAnswer
    enrichCompleted: js:orders.audit
  validators: [js:orders.checkTotal]
```

```javascript
exports.stamp = function (args) {                 // hooks return nothing
  args.result.total = args.result.lines.reduce(function (s, l) { return s + l.amount; }, 0);
};
exports.finalAnswer = function (args) {
  if (args.reason === 'IterationLimit') args.finalAnswerPrompt = 'Answer with what you have.';
};
exports.audit = function (args) {
  var data = args.additionalData || {};
  data.lines = args.result ? args.result.lines.length : 0;
  args.additionalData = data;
};
exports.checkTotal = function (args) {           // validators return true, false, an error text or { isValid, error }
  var sum = args.result.lines.reduce(function (s, l) { return s + l.amount; }, 0);
  return sum === args.result.total ? true : 'total does not match ' + sum;
};
```

What a JavaScript function receives is the **data view** of the slot's arguments (`IHookData`): plain JSON members, some
writable, plus `args.vars` (the JSON pipeline variables, read/write). Objects with behaviour (the step, the activity, the
cancellation token, the services) are never exposed; the step appears as `args.step.name`. Writing a read-only member
throws a `TypeError`; returning a value (a `Promise` included) from a hook is an error. Writable members per slot:

| Slot | Writable members |
|------|------------------|
| `postProcess` | `result` |
| `enrichActivityBefore/After` | `displayName`, `tags` (applied to the real span) |
| `enrichStarted` / `enrichCompleted` | `additionalData`, `suppressFromUser` (an `enrichCompleted` write fails when the event is not a `StepCompletedEvent`) |
| `buildUserMessage` / `buildSystemMessage` | `message` |
| `configureRequest` | `options`, `model`, `systemPrompt`, `temperature`, `topP`, `maxTokens` (applied in this order) |
| `parseResponse` | `result`, `error` |
| `selectConversation` | `useHistory` |
| `onToolLimit` | `finalAnswerPrompt` (left null: `ToolLimitDecision.Fail`) |

The functions run in the run's script worker, with the limits of `JsValidatorOptions` per call. The synchronous slots
(`enrich*`, `configureRequest`) wait for the worker at most `TimeoutMs` + 12 s; when that expires the hook fails with
the rule of its slot. `onConversationCreated` is C#-only (its argument is the conversation object);
`JsHookSlots.Unsupported(slot)` tells why a slot cannot take JavaScript. Details: the
[Script extension README](../../AITaskAgent.Extensions.Script/README.md#javascript-hooks).

---

## Writing your own reusable hook

**A named C# hook.** The most reusable form is a `public static` method with `[Hook]` in a class library, registered by
an extension (above). Write it in the after form (`Task M(TArgs args)`) when the slot has one: it is simpler and cannot
forget to call `next`. Keep it **re-entrant**: one step instance serves concurrent runs and parallel branches, so keep
per-run state in `args.Context` (`Metadata`), never in static or instance fields.

**A reusable enricher.** For telemetry shared by many steps, implement `IEnrichable` and attach it with
`step.Enrichable = new MyEnricher()`; see [Event System - Enriching events](event-system.md#enriching-events).

**A family of hooks behind a prefix.** An `IHookFactory` (or `IValidatorFactory`) builds the delegate from the name when
the pipeline is built, which is how `js:` works. It must return a delegate of one of `slot.AcceptedTypes`:

<!-- snippet: with services -->
```csharp
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.Steps;

public sealed class LabelHookFactory : IHookFactory
{
    public string Prefix => "label:";

    public Delegate CreateHook(string name, StepBase step, HookSlot slot)
    {
        if (slot.Name != "enrichActivityBefore")
        {
            throw new InvalidOperationException("label: hooks only fit the enrichActivityBefore slot.");
        }

        string label = name[Prefix.Length..];
        return (Action<EnrichActivityArgs>)(args => args.Activity?.SetTag("app.label", label));
    }
}

services.AddSingleton<IHookFactory, LabelHookFactory>();
// YAML: hooks: { enrichActivityBefore: "label:billing" }
```

An `InvalidOperationException` thrown by the factory becomes a build error naming the step.

**New slots on your own step.** Derive a record from `StepHooks`, declare it with `[HooksType]` on the step and dispatch
it from a virtual method through `HookDispatch` (which wraps exceptions in `StepHookException`):

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using System.ComponentModel;

public sealed record ShapeArgs(StepBase Step, IStepResult Input, PipelineContext Context) : IHookOutcome<string>
{
    public string Text { get; set; } = "";
    string IHookOutcome<string>.Outcome { get => Text; set => Text = value; }
}

public record ReportHooks : StepHooks
{
    [Description("Shapes the report text: args.Text holds the step's own one.")]
    [HookVirtual(nameof(ReportStep.ShapeAsync))]
    public HookAround<ShapeArgs, string>? Shape { get; init; }
}

[HooksType(typeof(ReportHooks))]
public class ReportStep(string name) : TypedStep<StepResult<string>, StepResult<string>>(name)
{
    protected internal virtual Task<string> ShapeAsync(IStepResult input, PipelineContext context, string text)
        => (Hooks as ReportHooks)?.Shape is { } hook
            ? HookDispatch.AroundAsync(nameof(ReportHooks.Shape), Name, hook, new ShapeArgs(this, input, context), () => Task.FromResult(text))
            : Task.FromResult(text);

    protected override async Task<StepResult<string>> ExecuteAsync(
        StepResult<string> input, PipelineContext context, int attempt, StepResult<string>? lastStepResult, CancellationToken cancellationToken)
    {
        string text = await ShapeAsync(input, context, $"Report for {input.Value}");
        return new StepResult<string>(this, text);
    }
}
```

`HookSlots.For(typeof(ReportStep))` now lists `shape` (camelCase) next to the generic slots, and YAML accepts
`hooks: { shape: ... }`. Because `ShapeArgs` implements `IHookOutcome<string>`, the slot also binds the after form
`Func<ShapeArgs, Task>`. To make it available to JavaScript, the arguments record must also implement `IHookData<ShapeArgs>`
(its `DataMembers` are the JSON view) and expose a `Context` property.

---

## Once-per-run preparation: `IPipelineRunHook`

`IPipelineRunHook` is not a step slot: it lets a **kind of step** prepare something once per pipeline run (open a
connection, compile scripts, start a worker) and release it when the run ends.

```csharp
public interface IPipelineRunHook
{
    Task<IAsyncDisposable?> RunStartingAsync(
        IReadOnlyList<KeyValuePair<string, IStep>> steps, PipelineContext context, CancellationToken cancellationToken);
}

public interface IPipelineRunHookProvider
{
    IPipelineRunHook RunHook { get; }
}
```

- A step names its hook by implementing `IPipelineRunHookProvider`. A validator, a result validator or the target object of
  a hook delegate of a `StepBase` can name one too (that is how JavaScript validators and hooks share the run's worker).
- The pipeline calls each distinct hook instance **once per run**, from `IPipeline.ExecuteAsync`, before
  `PipelineStartedEvent` and before any step runs. `steps` pairs every step that named it with its path
  (`"group/loop/totals"`), in tree order. A resumed run is a new run.
- Only steps whose place is known before the run are passed: top-level steps and the children of `GroupStep`,
  `ParallelStep`, `LoopStep` and `DeclarativeSwitchStep`. Steps added at run time (`NextSteps`, the target of a
  programmatic switch) are not, and must work without the preparation.
- The returned `IAsyncDisposable` is disposed when the run ends, whatever the outcome (success, error, cancellation or
  suspension), in reverse order; a failure to dispose is logged.
- If `RunStartingAsync` throws, what earlier hooks prepared is released and the exception propagates out of
  `ExecuteAsync` before any step runs.

<!-- snippet: context
sealed class LookupCache : IAsyncDisposable
{
    public static Task<LookupCache> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new LookupCache());
    public string Find(string key) => key;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
-->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;

public sealed class LookupRunHook : IPipelineRunHook
{
    public static readonly LookupRunHook Instance = new();

    public async Task<IAsyncDisposable?> RunStartingAsync(
        IReadOnlyList<KeyValuePair<string, IStep>> steps, PipelineContext context, CancellationToken cancellationToken)
    {
        LookupCache cache = await LookupCache.LoadAsync(cancellationToken);   // your own IAsyncDisposable type
        context.Metadata["lookup.cache"] = cache;
        return cache;                                                         // disposed when the run ends
    }
}

public class LookupStep(string name) : TypedStep<StepResult<string>, StepResult<string>>(name), IPipelineRunHookProvider
{
    public IPipelineRunHook RunHook => LookupRunHook.Instance;

    protected override Task<StepResult<string>> ExecuteAsync(
        StepResult<string> input, PipelineContext context, int attempt, StepResult<string>? lastStepResult, CancellationToken cancellationToken)
    {
        // A step added at run time gets no preparation: cope with the missing entry.
        string value = context.Metadata.TryGetValue("lookup.cache", out object? cache) && cache is LookupCache lookup
            ? lookup.Find(input.Value ?? "")
            : "";
        return Task.FromResult(new StepResult<string>(this, value));
    }
}
```

---

## Pitfalls

- **One hook per slot.** A slot is a single delegate; there is no chaining. Compose inside your own delegate if you need
  two behaviours.
- **YAML replaces `Hooks` as a whole.** When a YAML step declares `hooks:`, the binder assigns a new record built from
  the YAML; hooks a constructor had set on that instance are gone.
- **Overrides that skip `base` disable the hook.** A hook is the default implementation of its virtual method
  (`PostProcessAsync`, `BuildUserMessageAsync`, `ConfigureLlmRequest`, `ParseLlmResponseAsync`, `Enrich*`...). An override
  that does not call `base` silently skips the hook (and `Enrichable` for the `Enrich*` methods). The YAML binder logs a
  warning when a bound slot is dispatched by a method overridden outside the framework assemblies. `onFinalize`,
  `selectConversation`, `onConversationCreated` and `onToolLimit` are dispatched at the call site and cannot be skipped.
- **Enrichment sees only the first attempt**, and nothing when an exception escapes the retry loop (see
  [Lifecycle](#lifecycle-where-each-hook-runs)).
- **Validators on expensive steps repeat the work**: every rejection re-runs the whole step.
- **Result validators get `CancellationToken.None`**: `StepResult.ValidateAsync` passes no token.

## See Also

- [Steps](steps.md) and [LLM Steps](llm-steps.md) - the steps that expose these slots
- [YAML Pipelines - Hooks and validators on any step](yaml-pipelines.md#hooks-and-validators-on-any-step)
- [Event System](event-system.md) - events, enrichment and subscribers
- [OpenTelemetry](opentelemetry.md) - spans, metrics and logs
- [Middlewares](middlewares.md) - the chain that runs the lifecycle above
- [Custom Steps](../extensibility/custom-steps.md) and [Custom Extensions](../extensibility/custom-extensions.md)
- [Tools - Advanced Guide](tools-advanced.md#enrichment-hooks) - the enrichment methods of `LlmTool`
