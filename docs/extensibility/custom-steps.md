# Custom Steps

<!-- snippet-context: step-host
public sealed class PartialWork;
public sealed class ApprovalDecision;

public abstract partial class X : StepBase
{
    protected X() : base("x", typeof(IStepResult), typeof(IStepResult)) { }

    protected IDisposable? _disposableResource;
    protected List<string> _endpoints = [];
    protected int _endpointIndex;
    protected PartialWork? _partialWork;
    protected ApprovalDecision? _approval;
}
-->

## Overview

Create custom steps by extending `StepBase` or `TypedStep<TIn, TOut>`.

## Option 1: TypedStep (Recommended)

Type-safe with automatic result creation:

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Microsoft.Extensions.Logging;

// Result types need a constructor (IStep step, T? value) so CreateResult can build them.
public sealed class DataInput(IStep step, string? value = null) : StepResult<string>(step, value);
public sealed class DataOutput(IStep step, string? value = null) : StepResult<string>(step, value);

public class DataTransformStep : TypedStep<DataInput, DataOutput>
{
    public DataTransformStep() : base("DataTransform")
    {
        MaxRetries = 3;
    }
    
    protected override async Task<DataOutput> ExecuteAsync(
        DataInput input,
        PipelineContext context,
        int attempt,
        DataOutput? lastResult,
        CancellationToken cancellationToken)
    {
        Logger.LogInformation("Transforming data, attempt {Attempt}", attempt);
        
        // Your transformation logic
        var transformed = await TransformAsync(input.Value, cancellationToken);
        
        // Store in metadata for later steps
        context.Metadata["transformedAt"] = DateTime.UtcNow;
        
        return CreateResult(transformed);
    }
    
    protected override Task<(bool IsValid, string? Error)> Validate(
        IStepResult result, 
        PipelineContext context, 
        CancellationToken cancellationToken)
    {
        // Overriding Validate without calling base skips the attached IStepValidators.
        if (result is DataOutput output && output.Value?.Length > 0)
            return base.Validate(result, context, cancellationToken);
        
        return Task.FromResult((false, (string?)"Transformation produced empty result"));
    }

    private static Task<string?> TransformAsync(string? data, CancellationToken cancellationToken)
        => Task.FromResult(data?.Trim());
}
```

## Option 2: StepBase (Full Control)

For non-generic scenarios:

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;

public class DynamicStep : StepBase
{
    public DynamicStep() : base("Dynamic", typeof(IStepResult), typeof(IStepResult))
    {
    }
    
    protected override Task<IStepResult> ExecuteAsync(
        IStepResult input,
        PipelineContext context,
        int attempt,
        IStepResult? lastResult,
        CancellationToken cancellationToken)
    {
        // Handle any input type
        var value = input.Value;
        
        // Create result dynamically
        return Task.FromResult(CreateResult(ProcessValue(value)));
    }

    private static object? ProcessValue(object? value) => value;
}
```

## Declaring a step in YAML

A step becomes available to YAML pipelines (`type: MyStep`) when it is registered in the `IStepRegistry` under a tag. The tag comes from the
`[StepTag]` attribute (assembly `AITaskAgent.Abstractions`, namespace `AITaskAgent.Core.Attributes`); registration is done by an
[extension](custom-extensions.md) with `builder.AddStep<MyStep>()`, or with `registry.Add<MyStep>("OtherTag")` to choose the tag explicitly.

```csharp
using System.ComponentModel;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Attributes;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;

[StepTag("Uppercase")]
[Description("Uppercases the text it receives.")]
public sealed class UppercaseStep : StepBase
{
    public UppercaseStep() : base("Uppercase", typeof(IStepResult), typeof(StepResult<string>)) { }

    // Public writable properties are the step's YAML configuration (camelCase keys: "suffix").
    [Description("Text appended to the result.")]
    public string? Suffix { get; set; }

    protected override Task<IStepResult> ExecuteAsync(
        IStepResult input, PipelineContext context, int attempt,
        IStepResult? lastResult, CancellationToken cancellationToken)
        => Task.FromResult(CreateResult(((input.Value?.ToString() ?? "").ToUpperInvariant()) + Suffix));
}
```

The registry creates the step with the dependency injection container (constructor arguments are resolved from `IServiceProvider`; parameters with
defaults may be left out) and then populates its public writable properties from the YAML mapping. Only concrete, non-generic `IStep` types can be
registered; an open generic such as `TemplateLlmStep<,>` cannot, which is why the typed LLM steps are built in code and `LlmStep` is the only
LLM step YAML knows.

The tag is optional for `Add`: `registry.Add<MyStep>()` (and `builder.AddStep<MyStep>()`) uses the explicit tag if one is passed, else the
`[StepTag]` of the class, else the **class name** (`Type.Name`, without namespace). Only the assembly scan, `AddFromAssembly` /
`builder.AddStepsFromAssembly`, skips classes without `[StepTag]`. Registering the same type under the same tag twice does nothing; a tag already
taken by another type throws `InvalidOperationException`. The factory sets the step's `Name` to its YAML `id`. A property whose type is `List<IStep>` or `Dictionary<string, List<IStep>>` is a
container property: its YAML value is built recursively into steps (this is how `GroupStep.Steps` or `ParallelStep.Branches` work). The full
configuration contract is in [YAML pipelines](../guides/yaml-pipelines.md).

## Steps that need a specific context

A step whose logic needs more than the base `PipelineContext` (the LLM steps need the conversation) declares it by overriding `RequiredContext`:

<!-- snippet: with step-host -->
<!-- snippet: in abstract partial class X : StepBase -->
<!-- snippet: context
record MyDomainContext : PipelineContext;
-->
```csharp
public override Type? RequiredContext => typeof(MyDomainContext);   // MyDomainContext : PipelineContext
```

`Pipeline.ExecuteAsync` walks the step tree (Group, Parallel and Loop included, and every case and the default of a declarative Switch) before running anything and throws `InvalidOperationException` if the
context it was given is not assignable to that type; a step reached later through `NextSteps` or a programmatic `SwitchStep<TIn>` selector is checked just before it executes and returns an
error result with the same message. Inside the step, cast with a helper that fails with a clear message, as the extension method `context.AsLlmContext(Name)` does for
`LlmPipelineContext`. A wrapper step that calls an LLM step internally does not get the early check unless it declares `RequiredContext` itself.

## Enriching observability

`IEnrichableStep` no longer exists. Enrichment is `IEnrichable`, and it is **composition, not
inheritance**: `StepBase` already implements `IEnrichable` and exposes the hooks as
`protected virtual` methods, so a step just overrides what it needs.

Each default implementation first calls the attached `Enrichable` and then the matching hook slot (`StepHooks.EnrichActivityBefore`, …).
An override that does not call `base` silently disables both, so the example below calls `base` first.

```csharp
using System.Diagnostics;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.Observability.Events;

public class ObservableStep : TypedStep<StepResult<string>, StepResult<string>>
{
    public ObservableStep() : base("Observable") { }

    protected override Task<StepResult<string>> ExecuteAsync(
        StepResult<string> input, PipelineContext context, int attempt,
        StepResult<string>? lastResult, CancellationToken cancellationToken)
        => Task.FromResult(CreateResult(input.Value));
    
    // protected internal in StepBase; outside the framework assembly the override is plain protected
    protected override void EnrichActivityBefore(
        Activity? activity, 
        IStepResult input, 
        PipelineContext context)
    {
        base.EnrichActivityBefore(activity, input, context);   // keeps Enrichable and hooks working
        activity?.SetTag("custom.input_size", input.Value?.ToString()?.Length);
    }
    
    protected override void EnrichActivityAfter(
        Activity? activity, 
        IStepResult result, 
        PipelineContext context)
    {
        base.EnrichActivityAfter(activity, result, context);
        activity?.SetTag("custom.success", !result.HasError);
    }
    
    protected override IStepCompletedEvent EnrichCompletedEvent(
        IStepCompletedEvent baseEvent, 
        IStepResult result, 
        PipelineContext context)
    {
        baseEvent = base.EnrichCompletedEvent(baseEvent, result, context);
        return baseEvent is StepCompletedEvent completed
            ? completed with
              {
                  // Copy what base (Enrichable and hooks) added, then add your own entry.
                  AdditionalData = new Dictionary<string, object?>(completed.AdditionalData)
                  {
                      ["customMetric"] = CalculateMetric(result)
                  }
              }
            : baseEvent;
    }

    private static int CalculateMetric(IStepResult result) => result.Value?.ToString()?.Length ?? 0;
}
```

Alternatively, attach an external enricher without touching the step's class:

<!-- snippet: context
StepBase step = null!;

class MyEnricher : IEnrichable
{
    public StepStartedEvent EnrichStartedEvent(StepStartedEvent baseEvent, IStepResult input, PipelineContext context) => baseEvent;

    public IStepCompletedEvent EnrichCompletedEvent(IStepCompletedEvent baseEvent, IStepResult result, PipelineContext context) => baseEvent;
}
-->
```csharp
step.Enrichable = new MyEnricher();   // StepBase's default hooks delegate to it
```

An exception thrown by an `enrich*` hook slot is logged and ignored. An exception thrown by the attached `Enrichable` (or by your own override) is
not caught by `StepBase`: it propagates out of the middlewares, and the pipeline ends the run with an error result. Unlike an exception
of `ExecuteAsync`, no fallback is tried; thrown before the step runs (`EnrichActivityBefore`, `EnrichStartedEvent`), neither
`FinalizeAsync` runs nor `step.completed` is emitted. See
[Event system](../guides/event-system.md#enriching-events) for the events and [OpenTelemetry](../guides/opentelemetry.md) for
the activity tags.

## Hooks

Besides overriding the `protected virtual` methods, a step carries `StepBase.Hooks` (a `StepHooks`, replaced as a whole, never mutated) whose
slots a host or the YAML/JavaScript layer can set without subclassing: `PostProcess`, `OnFinalize`, `OnTimeout`, `EnrichActivityBefore`,
`EnrichActivityAfter`, `EnrichStarted` and `EnrichCompleted` (`AITaskAgent.Core/Hooks/StepHooks.cs`). `OnTimeout` is set from code only
(`[HookCodeOnly]`: it is not a YAML `hooks:` key). The default of each virtual method (`PostProcessAsync`, `OnTimeoutAsync`, the `Enrich*`
methods) dispatches its slot, so an override that does not call `base` replaces the hook. `OnFinalize` is the exception: it is dispatched
after `FinalizeAsync`, at the call site, so no override can bypass it.

In C#, `PostProcess` is a `HookAround<PostProcessArgs, IStepResult>`: it receives its arguments and `next`, the built-in behaviour
(`Func<Task<T>>`); not calling `next` replaces it, calling it before or after wraps it. The "after" form (a function that receives
`args` and changes its writable members, such as `args.Result`, instead of calling `next`) is what JavaScript and YAML hooks use (see the
[ScriptStep README](../../AITaskAgent.Extensions.Script/README.md)); in C# it is available too, adapted to the around slot with
`HookForms.After<PostProcessArgs, IStepResult>(args => ...)` (`AITaskAgent.Core.Hooks`).

<!-- snippet: context
sealed class MyStep() : StepBase("My", typeof(IStepResult), typeof(IStepResult))
{
    protected override Task<IStepResult> ExecuteAsync(
        IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        => Task.FromResult(input);
}
-->
```csharp
var step = new MyStep { Hooks = new StepHooks
{
    PostProcess = async (args, next) =>
    {
        IStepResult result = await next();      // the step's own value, unchanged
        return result;                          // or a replacement
    }
} };
```

`PostProcessAsync` runs after each successful attempt and before validation, and only for results without error or suspension. A step can also declare the
text its start and completion events carry with `DisplayStart` and `DisplayEnd` (YAML: `display: { start, end }`), see
[Custom events](custom-events.md#display-text).

The slots, their order, the exception rules, registration by name for YAML and declaring hook slots of your own with `[HooksType]` are
covered in [Hooks and validators](../guides/hooks-and-validators.md).

## Choosing how steps are constructed

`StepRegistry` creates steps through an `IStepActivator` (`object Create(Type stepType, IServiceProvider? serviceProvider)`). The default resolves
constructor arguments from DI. To use another activator, register your own registry **as an instance** before anything asks for it, so that
`AddAITaskAgentCore()` and `AddExtension(...)` reuse it (`GetOrAddStepRegistry` throws if `IStepRegistry` was registered by type or factory):

<!-- snippet: context
IServiceCollection services = null!;

class MyActivator : IStepActivator
{
    public object Create(Type stepType, IServiceProvider? serviceProvider) => throw new NotImplementedException();
}
-->
```csharp
services.AddSingleton<IStepRegistry>(new StepRegistry(new MyActivator()));
services.AddAITaskAgentCore();
```

A registry created this way does not contain the core's tagged steps (`GetOrAddStepRegistry` only adds them when it creates the registry itself);
add them with `registry.AddFromAssembly(typeof(StepRegistry).Assembly)`.

## Once-per-run preparation

A kind of step that needs something prepared once per pipeline run (the JavaScript steps compile all their scripts and start one worker process)
implements `IPipelineRunHookProvider` and returns a shared `IPipelineRunHook`:

<!-- snippet: context
sealed class MyRunResources : IAsyncDisposable
{
    public static Task<MyRunResources> StartAsync(IReadOnlyList<KeyValuePair<string, IStep>> steps, CancellationToken cancellationToken) =>
        Task.FromResult(new MyRunResources());

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
-->
```csharp
// Sketch: MyRunResources stands for your own IAsyncDisposable.
public sealed class MyRunHook : IPipelineRunHook
{
    public static readonly MyRunHook Instance = new();

    public async Task<IAsyncDisposable?> RunStartingAsync(
        IReadOnlyList<KeyValuePair<string, IStep>> steps, PipelineContext context, CancellationToken cancellationToken)
    {
        // steps: "path/of/step" -> step, in tree order, only the steps that named this hook
        MyRunResources resources = await MyRunResources.StartAsync(steps, cancellationToken);
        return resources;            // disposed when the run ends (success, error, cancellation or suspension)
    }
}

public sealed class MyStep() : StepBase("My", typeof(IStepResult), typeof(IStepResult)), IPipelineRunHookProvider
{
    public IPipelineRunHook RunHook => MyRunHook.Instance;

    protected override Task<IStepResult> ExecuteAsync(
        IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        => Task.FromResult(input);
}
```

`IPipeline.ExecuteAsync` calls each distinct hook once, before any step runs; an exception fails the run before the first step. A resumed run is a new
run and prepares again. Validators, result validators and hook targets of a `StepBase` can name a run hook too. Only steps whose place is known before
the run are passed (top level and children of Group, Parallel, Loop and declarative Switch): a step reached through `NextSteps` or a programmatic
switch is not, and must work without the preparation.

## Making a step configurable by a designer

A designer or any host that does not know your step can still list and configure it, because everything it needs comes from the registry:
`IStepRegistry.Describe(tag)` returns a `StepDescription` with the class `[Description]` and a JSON Schema of the public settable properties.
What the step author has to do (public setters, `[Description]`, nullable optional settings, `[JsonIgnore]`) is explained in
[Plugins](plugins.md#making-a-step-configurable-by-a-designer-that-does-not-know-it).

## Custom StepResult

Step results are classes, not records, and their constructor takes the `IStep` that produced them —
that is where `StepName` and `StepType` come from.

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;

public class MyStepResult(IStep step, string? value = null) : StepResult<string>(step, value)
{
    public int ItemCount { get; init; }
    public TimeSpan ProcessingTime { get; init; }

    // base.ValidateAsync runs the result validators the step attached (YAML resultValidators); skipping it skips them.
    public override Task<(bool IsValid, string? Error)> ValidateAsync(PipelineContext context)
        => ItemCount > 0 ? base.ValidateAsync(context) : Task.FromResult((false, (string?)"No items produced"));
}
```

`ValidateAsync` on the result is the **structural** check; `IStep.ValidateAsync` (via
`StepBase.Validate`) is the **semantic** one. `RetryMiddleware` runs both, and a failure in either
consumes an attempt and feeds the error message back to the step's next attempt.

## Finalization Hook

Cleanup after all retries complete:

<!-- snippet: with step-host -->
<!-- snippet: in abstract partial class X : StepBase -->
```csharp
protected override Task FinalizeAsync(
    IStepResult result, 
    PipelineContext context, 
    CancellationToken cancellationToken)
{
    Logger.LogInformation("Step finalized with success: {Success}", !result.HasError);
    
    // Cleanup resources
    _disposableResource?.Dispose();
    
    return Task.CompletedTask;
}
```

## Attachable Validators

Instead of overriding `Validate`, semantic checks can be attached as `IStepValidator` instances.
`StepBase.Validate` runs them in order and short-circuits on the first failure.

<!-- snippet: context
StepBase step = null!;
-->
```csharp
public sealed class NonEmptyValidator : IStepValidator
{
    public string Id => "non-empty";

    public Task<(bool IsValid, string? Error)> ValidateAsync(
        IStepResult result, PipelineContext context, CancellationToken cancellationToken)
        => Task.FromResult(string.IsNullOrWhiteSpace(result.Value?.ToString())
            ? (false, "Result is empty")
            : (true, (string?)null));
}

step.AddValidator(new NonEmptyValidator());
```

## Fallbacks

Override `SwitchToNextFallback` (`StepBase` implements `IFallbackable`) to give a step a second chance with a different backing
resource. `RetryMiddleware` calls it only for **fatal** failures: when `ExecuteAsync` throws (except a requested cancellation), or when it returns an error result whose
`Error.OriginalException` is set. It is not called for a recoverable error (an error without exception, which is simply retried) nor for a failed
validation. Returning `true` resets the attempt counter to 1 and runs again; returning `false` finalizes the step with the error.
`BaseLlmStep` uses this to walk the fallbacks of its profile (`LlmProfile.Fallbacks`), and only for a provider failure (`LlmProviderException`).

<!-- snippet: with step-host -->
<!-- snippet: in abstract partial class X : StepBase -->
```csharp
protected override bool SwitchToNextFallback(IStepResult error, PipelineContext context, int attempt)
{
    if (_endpointIndex + 1 >= _endpoints.Count) return false;
    _endpointIndex++;
    return true;
}
```

## Suspension

`IStep.Resume` is what makes a step suspendable. `StepBase` returns itself, so overriding
`SaveStateAsync` / `RestoreStateAsync` is enough:

<!-- snippet: with step-host -->
<!-- snippet: in abstract partial class X : StepBase -->
```csharp
protected override Task<object?> SaveStateAsync() => Task.FromResult<object?>(_partialWork);

protected override Task RestoreStateAsync(object? state, object? hitlResponse)
{
    _partialWork = state as PartialWork;
    _approval = hitlResponse as ApprovalDecision;
    return Task.CompletedTask;
}
```

Returning a result with `SuspendInfo` set while `Resume` is `null` throws.

Persisting the suspended run is the pipeline's job, not the host's. When `Pipeline.ExecuteAsync` ends suspended it saves the context in the
registered `IPipelineContextStorage` under its `CorrelationId` (`PersistSuspendedAsync`), before emitting `PipelineCompletedEvent`; with no
storage registered it only logs a warning, and if `SaveAsync` fails the exception propagates. When a resumed run completes without error it
deletes that saved context (`DeleteCompletedAsync`); a run that fails keeps it. The full flow is in
[Human in the loop](../guides/human-in-the-loop.md).
