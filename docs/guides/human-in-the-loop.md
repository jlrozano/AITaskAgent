# Human-in-the-Loop: suspending and resuming a pipeline

Some steps cannot finish on their own. A step may need a person to approve a draft, choose between
options, or supply a value the model could not infer; or the flow is called by another system that
has to answer a question before it can go on. Rather than blocking a thread until that happens —
which does not survive a restart, a deploy, or a caller who answers tomorrow — a step can
**suspend** the pipeline. The run stops, its state is captured, and a later call resumes it,
skipping everything that already succeeded.

## The shape of it

![Two runs of the same steps: the first suspends, the second skips what already succeeded](../assets/images/suspend-resume-fastforward.png)

<!-- Source: docs/assets/diagrams/suspend-resume-fastforward.excalidraw -->

The fast-forward is not an optimisation detail — it is the point. Steps that already called an LLM
or wrote to a database must not run twice because someone took an hour to click a button.

What makes it correct is the caching rule: a result is written **only after the step and all of its
`NextSteps` have succeeded**. `StepA` and `StepB` are genuinely finished and are served from the
cache. The one exception is the suspending step itself: `StepC`'s *suspended* result is stored under
its key, and finding it there with `SuspendInfo` set is what makes the resume restore `StepC`'s
state and run it again instead of serving it.

## In YAML: `SuspendStep`

A declarative pipeline asks for more information with `type: SuspendStep`. It does not care whether
a person or another system answers: it suspends, and when the run is resumed it returns the
response as its own result, so the next step reads it with `{{input...}}`.

```yaml
name: approval
steps:
  - id: draft
    type: LlmStep
    outputSchema: Draft
    userPrompt: "Draft the order {{input.orderId}}"
  - id: ask
    type: SuspendStep
    dependsOn: [draft]
    message: "Approve order {{input.orderId}}?"   # template text over { input, context }
    dataToReview: input                            # a path keeps its JSON value; default: the whole input
    marker: awaiting-approval                      # SuspendInfo; default awaiting-input
    outputSchema: Approval                         # optional: the response must match it
  - id: apply
    type: LlmStep
    dependsOn: [ask]
    userPrompt: "Approved: {{input.approved}}. Comment: {{input.comment}}"
```

| Key | Meaning |
|---|---|
| `message` | Question or reason shown to whoever resumes. Template text over `{ input, context }`; text without `{{` is literal |
| `dataToReview` | What to look at. A path (`input.order`, `context.draft`, also as `{{ input.order }}`) keeps the JSON value it reaches; any other template text is rendered to a string. Not set: the whole input value |
| `marker` | The result's `SuspendInfo`. Default `awaiting-input`; an empty value fails when the pipeline is built |
| `outputSchema` | Optional schema the response must match (`inputSchema` is accepted and ignored by the step; when the `SuspendStep` is the pipeline's first step, `YamlPipeline` still checks a new run's input against it) |

The first run returns an `AwaitingInputResult` (a `SuspendStepResult`): `SuspendInfo` is the
marker, `Message` (also its `Value`) the rendered message, `DataToReview` the value to review.
Resuming takes the pipeline input as the response: a `JToken` or an object stays JSON, a string is
text (`{{input}}`). A response that does not match `outputSchema` does not fail the run: the step
suspends again with the validation errors in `RejectionReason`, and the caller can answer again.

<!-- snippet: context
IServiceProvider provider = null!;
YamlPipeline yamlPipeline = null!;
-->
```csharp
using Newtonsoft.Json.Linq;

// yamlPipeline: the YamlPipeline built from the definition above
var context = provider.GetRequiredService<PipelineContextFactory>().NewContext();
var first = await yamlPipeline.ExecuteAsync(new JObject { ["orderId"] = 7 }, context);

if (first is AwaitingInputResult waiting)                // or first.SuspendInfo != null
{
    // waiting.Message, waiting.DataToReview, PipelineResume.GetSuspendedStepPath(context) == "ask"
    var resumed = await yamlPipeline.ExecuteAsync(
        new JObject { ["approved"] = true, ["comment"] = "ok" }, context);
}
```

`YamlPipeline.ExecuteAsync` recognises the resume (`PipelineResume.IsSuspended(context)`) and does
not check the response against the first step's `inputSchema`. The step keeps nothing in its fields
(the response reaches it through the context), so one pipeline instance can serve concurrent runs.

It works at the root and inside `GroupStep`, `LoopStep` and `SwitchStep`. The cache path of the
suspended step, which `PipelineResume.GetSuspendedStepPath(context)` returns and the
`PipelineSuspendedEvent` carries as `TargetStepPath`, is the step id prefixed by its containers:
`ask`, `grp/ask`, `loop/Iter_2/ask` (the iteration that suspended), `route/route[a]/ask` (switch
`route`, case `a`). Not inside a `ParallelStep` branch: see [Known limitations](#known-limitations).

## Suspending from code

A step suspends by returning a result whose `SuspendInfo` is set. `SuspendStepResult` is the
ready-made one:

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;

public sealed class ApprovalStep() : StepBase("Approval", typeof(IStepResult), typeof(StepResult<string>))
{
    private string? _draft = "Draft to approve";

    protected override Task<IStepResult> ExecuteAsync(
        IStepResult input, PipelineContext context, int attempt,
        IStepResult? lastStepResult, CancellationToken cancellationToken)
    {
        if (!PipelineResume.TryGetResumeResponse(context, out var response))
        {
            return Task.FromResult<IStepResult>(new SuspendStepResult(this, state: _draft)
            {
                SuspendInfo = "awaiting-approval",   // any non-null marker
                DataToReview = _draft                // what the person should look at
            });
        }

        return Task.FromResult<IStepResult>(new StepResult<string>(this, response!.Value as string));
    }
}
```

`DataToReview` is what you show the person. The `state` constructor argument is only the result's
`Value`; what the step gets back on resume is whatever its `IResume.SaveStateAsync` returns, which
the pipeline calls at suspension time. `PipelineResume.TryGetResumeResponse` is true only while the
pipeline re-runs the step it is resuming, and gives the input the resumed run was started with.
A suspended result is not the step's output: the `postProcess` hook, the result validators and the
step's validators do not run on it (they would reject an `AwaitingInputResult` of an LLM step).

## Saving and restoring step state

`StepBase` implements `IResume` against itself, so a step overrides two hooks:

<!-- snippet: context
abstract class ApprovalBase() : StepBase("Approval", typeof(IStepResult), typeof(IStepResult))
{
    protected string? _draft;
    protected string? _answer;
    protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        => throw new NotImplementedException();
}
-->
<!-- snippet: in abstract class ApprovalDemo : ApprovalBase -->
```csharp
// Members of a StepBase subclass such as ApprovalStep above (with a `string? _answer` field as well).
protected override Task<object?> SaveStateAsync()
    => Task.FromResult<object?>(_draft);

protected override Task RestoreStateAsync(object? state, object? hitlResponse)
{
    _draft  = state as string;
    _answer = hitlResponse as string;   // what the human supplied
    return Task.CompletedTask;
}
```

These hooks get no `PipelineContext`, so whatever they keep lives in the step's fields; prefer
`PipelineResume.TryGetResumeResponse` for the response when one instance serves several runs. The
saved state is kept in `Metadata`, so with a persistent storage it must be data that survives JSON
(see [Persisting a suspended run](#persisting-a-suspended-run)).

LLM steps do not use these hooks: they keep a suspended turn in the context (see
[LLM steps cooperate](#llm-steps-cooperate)).

## Asking from anywhere: suspension requests

A step is not the only code that may need an answer. A tool the model calls, a tag handler, a hook:
none of them returns the step's result, so none of them can return a `SuspendStepResult`. They ask
instead, through the context:

<!-- snippet: context
PipelineContext context = null!;
List<string> options = [];
string schemaJson = "{}";
-->
```csharp
bool accepted = PipelineSuspension.Request(context, new SuspensionRequest
{
    Message      = "Which module should I analyse first?",
    DataToReview = options,                 // what to show; JSON-friendly (it is persisted)
    Marker       = "user-input",            // the SuspendInfo; default awaiting-input
    ResponseSchema = schemaJson,            // optional JSON Schema text the answer must match
    RequestedBy  = "my_tool"                // informative
});
```

The request is not a suspension yet: the pipeline turns it into one when the step that is running
returns. Only one request can be pending per run: the first wins, and a later `Request` returns
false and logs a warning. `PipelineSuspension.TryGetPendingRequest` shows the pending one. Like the
rest of the resume state it lives in `Metadata` under a key scoped by `CorrelationId`, so it must
be data that survives JSON (`DataToReview` comes back as a `JToken` after a restore).

What happens next depends on the step, and the run ends suspended either way, with an
`AwaitingInputResult` (`SuspendInfo` = the marker, `Message`, `DataToReview`, `ResponseSchema`,
`RequestedBy`), `PipelineResume.IsSuspended(context)` true, a `PipelineSuspendedEvent` and the
context saved in the `IPipelineContextStorage`, exactly as with `SuspendStep`:

- **The step cooperates.** It sees the request (`PipelineSuspension.ShouldSuspend`), takes it
  (`TryTakeRequest`) and returns the suspended result itself. This is the ordinary path above: on
  resume the pipeline runs *that step* again, with the answer through
  `PipelineResume.TryGetResumeResponse`. LLM steps do this.
- **The step knows nothing about it** and returns a normal result. The pipeline caches that result
  as completed (with its `NextSteps` done) and pauses *before the next step*.
  `PipelineResume.GetSuspendedStepPath` is the path of the step after which the run stopped. On
  resume, every finished step comes from the cache and the run carries on with the next one, which
  gets the input it would have had (the cached result). The answer is visible to it, and to every
  later step, through `PipelineSuspension.TryGetResponse(context, out var answer)` until the run
  suspends again. If the request carried a `ResponseSchema` and the answer does not match, the
  resume runs nothing and ends suspended again with the errors in `RejectionReason`.

If the step that left the request was the last one, the run pauses after it all the same; resuming
then runs nothing, returns the last step's cached result and completes, and the answer is left for
the caller to read with `TryGetResponse`. If the step fails instead, its pending request is
discarded with a warning, so it cannot suspend whatever runs next on the context.

A request is cleared when it becomes a suspension, and nothing suspends if nobody asks.

### LLM steps cooperate

`BaseLlmStep` (and every LLM step derived from it) checks for a request after the tags of each
response have run, streamed or not, and after each batch of tool calls. When there is one it ends
the tool loop and returns the `AwaitingInputResult`; the conversation is **not** rewound and
compacted as it is when a turn ends. The turn is saved as plain JSON in `Metadata` (keyed by
correlation id and step path, never in fields of the step, so one instance serves concurrent runs
and the turn survives a persistent storage): where the turn started in the conversation, the turn's
messages (the whole conversation when the step uses one of its own, as `StatelessTemplateLlmStep`
does; conversation metadata that is not JSON is left out), the user message of the turn, the
fallback engine in use and the request.

When the pipeline resumes the step, the step rebuilds the turn, adds the answer as a **user
message** (text as is; JSON as JSON text) after the tool results, and goes on with the loop. When
the turn finally ends, the usual compaction writes the canonical user/assistant pair. An answer that
does not match the request's `ResponseSchema` makes the step suspend again with `RejectionReason`,
like `SuspendStep`.

### Asking from the model: `request_user_input`

`AITaskAgent.Extensions.Llm` has the pieces for a model to ask; none is registered by default:

- `SuspendTool`, an abstract `LlmTool`: the subclass builds the `SuspensionRequest` from the
  arguments (or returns an error text the model can correct), the base sends it and answers the
  model with a fixed text saying the request is sent, the run pauses and it should write nothing else.
- `RequestUserInputTool` (`request_user_input`) and `RequestUserInputTagHandler`
  (`<request_user_input>`, for providers that do not run the framework's tools) take the same JSON
  body: `question` (required), `kind` (`choice` | `approval` | `clarification`), `header`,
  `multiSelect`, `options`, and `questions` (up to 4, each with `question`, `header`, `multiSelect`
  and `options` of `label`, `description`, `recommended`). The request has the question as
  `Message`, the body as `DataToReview` and the marker `user-input`, so a host can draw the card
  from `DataToReview`.
- A tag whose body is not a valid request (not JSON, no question) is not lost: the run suspends with
  the raw text as `Message` and the marker `user-input-raw`, and a warning is logged.

<!-- snippet: context
BaseLlmStep step = null!;
IPipeline pipeline = null!;
IReadOnlyList<IStep> steps = [];
StepResult<string> input = null!;
PipelineContext context = null!;
-->
```csharp
step.Tools = [.. step.Tools, new RequestUserInputTool()];

var first = await pipeline.ExecuteAsync("chat", steps, input, context);
if (first is AwaitingInputResult { SuspendInfo: "user-input" } ask)
{
    // ask.Message is the question, ask.DataToReview the JSON body
    var result = await pipeline.ExecuteAsync("chat", steps,
        new StepResult<string>(new EmptyStep("User"), "Billing"), context);
}
```

## What the pipeline does

On suspension it calls `step.Resume.SaveStateAsync`, stores the returned state and the step's cache
path in `Metadata` under keys scoped by `CorrelationId` (`PipelineResume` reads them), emits a
`PipelineSuspendedEvent` carrying `TargetStepPath`, `IsBranchSuspension` and `BranchName`, caches
the suspended result under the step's path, and returns it up the chain. A container that runs its
children itself (`LoopStep`) and hands back a suspension one of them already registered is not
registered again: it stays uncached and re-runs on resume, which takes it back to the child. A step
whose `Resume` is null (one that implements `IStep` directly) makes it throw
`InvalidOperationException`.

Crucially, results are cached **only after a step and all its `NextSteps` have succeeded**. That is
what makes the fast-forward correct: anything in the cache is genuinely finished, and anything
half-done runs again.

## Resuming

When a run ends suspended, the pipeline itself saves the context in the registered
`IPipelineContextStorage`, keyed by `CorrelationId`, before it returns (if the save fails the exception
propagates out of `ExecuteAsync`; with no storage registered it only logs a warning), and deletes it when a
resumed run completes without error (a failed resume keeps it). Resuming is then two calls:

<!-- snippet: context
IPipelineContextStorage storage = null!;
string correlationId = "";
CancellationToken ct = default;
YamlPipeline yamlPipeline = null!;
-->
```csharp
using Newtonsoft.Json.Linq;

// 1. Later — in this process or another one — load it back by the same id.
var resumed = await storage.LoadAsync(correlationId, ct)      // or PipelineContextFactory.CreateFromId(correlationId)
              ?? throw new KeyNotFoundException(correlationId);

// 2. Run the same steps again, passing the answer as the input.
var result = await yamlPipeline.ExecuteAsync(new JObject { ["approved"] = true }, resumed);
// code pipelines: pipeline.ExecuteAsync("Approval", steps, new StepResult<string>(new EmptyStep("Human"), "approved"), resumed)
```

The pipeline recognises a resume by the saved state already present in the context; the input
must then be an `IStepResult` (`YamlPipeline` wraps any other value in a `JsonStepResult`). It
replays the completed steps from cache, reaches the suspended one, calls its `RestoreStateAsync`
with the saved state and your input's `Value`, runs it again (with the input visible through
`PipelineResume.TryGetResumeResponse`) and carries on.

## Persisting a suspended run

Which storage `IPipelineContextStorage` resolves to is configuration
(`AITaskAgent:Storage:Context`, see [Configuration](configuration.md#storage-aitaskagentstorage)):

| `Type` | Implementation | Survives a restart |
|---|---|---|
| `memory` (default) | `InMemoryPipelineContextStorage`: keeps the live object | No |
| `file` | `FilePipelineContextStorage`: one JSON file per `CorrelationId` in `Directory` | Yes |

`FilePipelineContextStorage` writes atomically (temporary file in the same folder, then replace),
names files `ctx-<id>.json` with every character outside `[a-z0-9_]` escaped (no `..`, separators,
reserved names or case collisions; long ids are hashed), and checks on load that the file holds the
requested id. Loading builds a fresh context with the process's `PipelineContextFactory` — so it
has that process's event channel and services — and writes the stored data onto it.

The format is `PipelineContextSerializer`'s, and a storage of your own (database, Redis) can reuse
it with `Serialize(context)` / `Deserialize(json, freshContext)`. What it keeps is what the
pipeline needs to resume with fast-forward:

- `CorrelationId` and the context's type (an `LlmPipelineContext` can only be restored into one).
- `Metadata`, including the saved step state and the suspended path, the request a paused run
  waits on and the turn a suspended LLM step saved.
- `StepResults`: the cached results and the suspended one. A result must derive from `StepResult`
  and have a constructor taking the step plus optional parameters; it is rebuilt with its value,
  `SuspendInfo`, error message, `StepName`, `StepType` and every property that has a setter. The
  framework's results qualify: `StepResult<T>`, `JsonStepResult`, `SuspendStepResult`,
  `AwaitingInputResult`, `BreakStepResult`, `ParallelResult` (with its branches),
  `LlmStringStepResult` and `LlmJsonStepResult`.
- For an `LlmPipelineContext`, the conversation: id, maximum tokens, messages, metadata and timestamps.

Every value is stored with its runtime type and read back as that type with Newtonsoft.Json
(no `TypeNameHandling`). JSON (`JToken`), strings, numbers, booleans, dates, enums and plain data
objects and collections work. **A value that cannot be stored fails the save** with
`NotSupportedException` naming the entry (`Metadata['x']`, `StepResults['a/b'].Value`), and the
previous file of that id is left untouched: the serializer reads each value back and refuses one
that comes back different (get-only or private-setter properties, a constructor that drops data, a
reference loop), as well as live objects (delegates, steps, services, streams, tasks, contexts).

Not kept, by design: the event channel, service provider and runtime (the resuming process supplies
them); the exception behind a result's error (only its message); properties of type `JsonSchema` (a
`JsonStepResult`'s schema: cached results are not validated again); the `NextSteps` of cached
results; conversation bookmarks and the LLM steps' per-invocation `StepState`. JSON dates come back
as ISO strings. The documents name .NET types, so only load what your application wrote.

### Persisting a context of your own

A derived `PipelineContext` that carries data in its own properties (not in `Metadata`) loses that data on save unless it implements
`IPersistableContextState` (namespace `AITaskAgent.Core.Execution`). The serializer writes what `SaveExtensionState()` returns under the document's
`extension` key, and on load calls `RestoreExtensionState(state)` on the fresh context and uses the context it returns. This is how
`LlmPipelineContext` keeps its conversation.

```csharp
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Observability;
using Newtonsoft.Json.Linq;

public record TicketContext : PipelineContext, IPersistableContextState
{
    public TicketContext(IEventChannel? eventChannel, IServiceProvider serviceProvider) : base(eventChannel, serviceProvider) { }

    public string? TicketId { get; init; }

    public JToken? SaveExtensionState()
        => TicketId is null ? null : new JObject { ["ticketId"] = TicketId };

    public PipelineContext RestoreExtensionState(JToken state)
        => this with { TicketId = state.Value<string>("ticketId") };   // records: return a copy
}

// The factory both the running and the resuming process register (services.AddSingleton<PipelineContextFactory, TicketContextFactory>()).
public sealed class TicketContextFactory(IEventChannel? eventChannel, IServiceProvider services, IPipelineContextStorage storage)
    : PipelineContextFactory(eventChannel, services, storage)
{
    protected override PipelineContext CreateContext(IEventChannel? eventChannel) => new TicketContext(eventChannel, ServiceProvider);
}
```

Rules that follow from the implementation:

- **The resuming process must build the same context type.** Loading starts from a fresh context made by the process's `PipelineContextFactory`
  (with `file` storage) or from the `target` you pass to `Deserialize`; a document saved from `TicketContext` restored into a plain
  `PipelineContext` throws `InvalidOperationException`. Register a derived `PipelineContextFactory` that creates your type in both processes.
- **Return `null`** from `SaveExtensionState` when there is nothing worth keeping; no `extension` key is written.
- **A document with extension state cannot be loaded into a context that does not implement the interface**: `FromJson` throws.
- Keep the state to plain JSON; live objects (services, channels) come from the fresh context, as `LlmPipelineContext` does with its token counter
  and logger.
- `LlmPipelineContext` implements the interface explicitly. A record derived from it that implements `IPersistableContextState` again replaces
  that implementation, so it must save and restore the conversation as well, or keep its own data in `Metadata` instead.

### A storage of your own

`IPipelineContextStorage` has four methods: `SaveAsync(correlationId, context, ct)`, `LoadAsync(correlationId, ct)` (null when not found),
`DeleteAsync` and `ClearAsync`. A durable implementation reuses the serializer. It uses the static `PipelineContextFactory.Create()` (the factory
registered in the process) instead of injecting the factory, because the factory itself depends on `IPipelineContextStorage`:

```csharp
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;

// Your own store (a database table, Redis...): any type with these four operations.
public interface IMyKeyValueStore
{
    Task PutAsync(string key, string value, CancellationToken ct);
    Task<string?> GetAsync(string key, CancellationToken ct);
    Task DeleteAsync(string key, CancellationToken ct);
    Task ClearAsync(CancellationToken ct);
}

public sealed class KeyValueContextStorage(IMyKeyValueStore store) : IPipelineContextStorage
{
    public Task SaveAsync(string correlationId, PipelineContext context, CancellationToken ct)
        => store.PutAsync(correlationId, PipelineContextSerializer.Serialize(context), ct);

    public async Task<PipelineContext?> LoadAsync(string correlationId, CancellationToken ct)
        => await store.GetAsync(correlationId, ct) is { } json
            ? PipelineContextSerializer.Deserialize(json, PipelineContextFactory.Create())   // fresh context: this process's channel and services
            : null;

    public Task DeleteAsync(string correlationId, CancellationToken ct) => store.DeleteAsync(correlationId, ct);
    public Task ClearAsync(CancellationToken ct) => store.ClearAsync(ct);
}
```

## Starting from an existing conversation

A run can start on a context built beforehand, with metadata and the conversation of a previous
session:

<!-- snippet: context
IServiceProvider provider = null!;
string conversationId = "";
YamlPipeline yamlPipeline = null!;
object input = null!;
-->
```csharp
var context = await LlmPipelineContextFactory.CreateForConversationAsync(provider, conversationId);
context.Metadata["customer"] = "ACME";                    // {{context.customer}} in prompts
var result = await yamlPipeline.ExecuteAsync(input, context);
await provider.GetRequiredService<IConversationStorage>().SaveConversationAsync(context.Conversation);
```

It loads the conversation from the registered `IConversationStorage` (or starts an empty one with
that id) and the LLM steps see its messages as history. See [Conversation Storage](conversation-storage.md).

## Observing it

| Event | When |
|---|---|
| `PipelineSuspendedEvent` | a step asked for input; carries the step path and, for parallel work, the branch |
| `PipelineResumingEvent` | a resumed run starts, right after `PipelineStartedEvent`; `StepPath` is where it was suspended |
| `PipelineResumedEvent` | the answer is handed over: the suspended step gets its input and runs again (`TargetStepPath` = that step), or a pause accepts the answer (`TargetStepPath` = null). Not emitted when a pause rejects the answer and suspends again |

A step served from the cache sends no event: a cache hit only shows up in the debug log.

Subscribing with the run's `CorrelationId` gives you just that run's events, which is usually what a
UI wants.

## Suspending inside branches and loops

`GroupStep` and `SwitchStep` schedule their children as `NextSteps`, so a suspension inside them
returns up the chain without caching the container, and the resume re-runs the container (cheap)
and fast-forwards to the suspended child. `LoopStep` keys its cache per iteration
(`loop/Iter_n/...`), so resuming replays the finished iterations from cache and re-enters the one
that suspended rather than restarting the loop; a later iteration can suspend again under its own path.

A suspension request behaves the same way: the pause happens after the child that left it
(`grp/A`, `loop/Iter_1/A`), and the resume re-runs the container and carries on with the next child.

Parallel branches share the run's `CorrelationId` and `Metadata` (only the path, the conversation of
an `LlmPipelineContext` and the LLM steps' per-invocation state are per branch), so a request made in
a branch is the run's request. Nothing inside a branch turns it into a suspension:
`ShouldSuspend`/`TryTakeRequest` refuse there, so an LLM step in a branch does not stop its turn, and
the pipeline does not pause between the branch's steps. The request waits until the `ParallelStep`
has finished, every branch included, and the run pauses after it (path: the parallel step). On resume
the parallel step comes from the cache and the next step reads the answer with `TryGetResponse`.

The pipeline marks a suspension raised inside a `ParallelStep` branch (`IsBranchSuspension`,
`BranchName`), and each branch runs with its own conversation and step path, so one branch waiting
for a person does not disturb the others. But `ParallelStep` does not carry the branch's
`SuspendInfo` into its `ParallelResult`, so the pipeline does **not** stop there: it logs a warning,
keeps no resume state for the branch and continues after the parallel step as if the branch had
finished.

## Known limitations

Worth knowing before you build on this:

- **A suspended `ParallelStep` branch is lost.** `ParallelStep` only copies branch errors into its
  `ParallelResult` and never sets `SuspendInfo`, so the pipeline treats the parallel step as
  finished, runs the next step and caches it as completed. The pipeline logs a warning, sends the
  `PipelineSuspendedEvent` (`IsBranchSuspension`) and saves no resume state for the branch, so the
  context is not left looking suspended once the run ends; the branch's `RestoreStateAsync` is never
  called. Do not suspend (`SuspendStep` included) inside a `ParallelStep` branch.
  A suspension *request* made in a branch is not lost: it pauses the run after the parallel step
  (see [Suspending inside branches and loops](#suspending-inside-branches-and-loops)), but the branch
  itself has already finished, so an LLM step there cannot continue its turn with the answer.
- **A request is answered after the step, not inside it, unless the step cooperates.** A step that
  does not cooperate keeps running after the request until it returns. If that step schedules
  `NextSteps` (a custom container), the pause comes after its first child, the step itself is not
  cached, and the resume runs it again; raise requests from leaf steps, tools or tags.
- **A resumed LLM turn restarts its per-turn counters.** `MaxToolIterations` and the repeat
  detector count again from zero after the answer. A response that both asks for input (a tag) and
  calls tools suspends without running those calls, and they are dropped from the history with a
  warning.
- **A resumed turn does not choose its conversation again.** The step rebuilds the conversation it
  saved: `GetConversationContext`, the `selectConversation` hook and `onConversationCreated` do not
  run on resume, and a subclass that keeps per-run state in its override (or puts a live object in
  the conversation's `Metadata`, which is not saved) does not get it back. Conversation metadata
  comes back as JSON values (primitives as themselves).
- **A typed direct call cannot suspend.** `IStep<TIn,TOut>.ExecuteAsync` on an LLM step whose turn
  suspends throws `InvalidOperationException` (an `AwaitingInputResult` is not a `TOut`); suspend
  and resume through `IPipeline.ExecuteAsync`.
- **Storage lifecycle belongs to the pipeline.** `Pipeline.ExecuteAsync`, after the step loop, saves a run that
  ends suspended and deletes the saved context when a resumed run completes without error. A run that fails
  keeps its saved context; deleting it then is up to the host.
- **`ResumeRequest` is not wired up.** The type exists and describes the right shape
  (`TargetStepPath`, `UserInput`, `Metadata`), but no code path consumes it. Resuming today means
  passing the answer as the pipeline input, as shown above.
- **The resumed step's input is the cached one, not the original.** If the suspending step is the
  very first step of the pipeline, there is nothing cached before it and on resume it receives the
  response as its input (`SuspendStep` then renders `message`/`dataToReview` from it if it suspends again).
- **The factory does not take a correlation id.** `PipelineContextFactory.Create` always mints a
  new `Guid`. `PipelineContext` is a record with an `init` `CorrelationId`, so to key a run off a
  business id use `PipelineContextFactory.Create() with { CorrelationId = orderId }` or build the
  context with `new PipelineContext(...) { CorrelationId = orderId }` (`new LlmPipelineContext(...)` if the
  pipeline has LLM steps).

## See also

- [Event System](event-system.md) — subscribing by correlation id
- [Steps](steps.md) — `LoopStep`, `BreakStep`, and the step lifecycle
- [YAML pipelines](yaml-pipelines.md) — `SuspendStep` among the declarative steps
- [Configuration](configuration.md#storage-aitaskagentstorage) — choosing the storages
