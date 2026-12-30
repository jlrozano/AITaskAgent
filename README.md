# AITaskAgent Framework

<!-- snippet-context: stubs
abstract class StubStep(string name) : StepBase(name, typeof(IStepResult), typeof(IStepResult))
{
    protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken) => throw new NotImplementedException();
}

class ParseCsvStep() : StubStep("ParseCsv");
class ParseJsonStep() : StubStep("ParseJson");
class ValidateRowsStep() : StubStep("ValidateRows");
class UnknownFileStep() : StubStep("UnknownFile");
class SaveImportStep() : StubStep("SaveImport");
class NormaliseStep() : StubStep("Normalise");
class FetchUsersStep() : StubStep("FetchUsers");
class FetchOrdersStep() : StubStep("FetchOrders");

class MetricsMiddleware : IPipelineMiddleware
{
    public Task<IStepResult> InvokeAsync(IStep step, IStepResult input, PipelineContext context, Func<CancellationToken, Task<IStepResult>> next, CancellationToken cancellationToken) => next(cancellationToken);
}
-->

> [!NOTE]
> The framework is under active development and is not yet production-ready. APIs and behaviour may change without notice.

AITaskAgent is a .NET 10 framework for LLM-driven pipelines. A pipeline is an ordered graph of steps: C# classes, YAML
declarations, JavaScript or C# snippets, or external processes. Steps run through a middleware chain that adds timeouts,
retries and observability, and a step can return more steps at run time, so the graph can be shaped while it executes.
An LLM step never names a model or endpoint: it runs as an **agent** on a **profile**, and a profile names a **provider**. Switching vendor or
model is configuration, not code.

Every run is observable through one in-process event channel, OpenTelemetry traces and metrics, and `ILogger`.

## Contents

1. [How it fits together](#how-it-fits-together)
2. [Features](#features)
3. [Monitoring and observability](#monitoring-and-observability)
4. [Extensibility](#extensibility)
5. [Providers](#providers)
6. [Utilities](#utilities)
7. [Resilience](#resilience)
8. [Samples](#samples)
9. [Quick start](#quick-start)
10. [Documentation map](#documentation-map)
11. [Requirements, dependencies and license](#requirements-dependencies-and-license)

---

## How it fits together

The assemblies have one-way dependencies. The engine knows nothing about LLMs; LLM support, JavaScript, C# steps, file tools
and MCP are extensions that register steps and services through `IExtension`. YAML support registers its services directly
(`AddAITaskAgentYaml()`).

| Project | Contents |
|---------|----------|
| `AITaskAgent.Abstractions` | Contracts: `IStep`, `IStepResult`, `IStepRegistry`, `IExtension`, `IEventChannel`, `IStepValidator`, `IPipelineRunHook`, `HookRegistry`, base `PipelineContext` and base events |
| `AITaskAgent.Core` | Engine: `Pipeline`, `StepBase`, flow-control steps, `ExecStep`, `SuspendStep`, middlewares, resilience primitives, observability |
| `AITaskAgent.Extensions.Llm` | `LlmExtension`: LLM steps, profiles and providers configuration, conversation, tools, tag handlers, `LlmPipelineContext` (`AddAITaskAgent()`) |
| `AITaskAgent.Extensions.Agents` | Agent coordination: `AgentCoordinatorStep` runs a principal LLM step that launches sub-agents in the background, plans their steps (`run_plan`) and answers what the user types (`AddAgentCoordination()`) |
| `AITaskAgent.Yaml` | Declarative pipelines: `YamlPipelineFactory`, `SchemaRegistry` (`AddAITaskAgentYaml()`) |
| `AITaskAgent.Extensions.Script` | `ScriptStep`: JavaScript on V8, one worker process per run (`AddScriptExtension()`); V8 lives in `AITaskAgent.Extensions.Script.Worker` |
| `AITaskAgent.Extensions.CSharp` | `CSharpStep`: C# compiled with Roslyn, run in the host process (`AddCSharpExtension()`) |
| `AITaskAgent.NugetLoader` | Resolves NuGet packages and loads plugins; references only `AITaskAgent.Abstractions` |
| `FileTools`, `McpIntegration` | Tool extensions (`AddFileTools()`, `AddMcpToolProvider()`) |
| `AITaskAgent.Extensions.Llm.AspNetCore` | HTTP endpoints that read, validate and save the `AITaskAgent:LlmProviders` section (`AddLlmConfigEndpoints()`, `MapLlmConfigEndpoints()`) |
| `OpenAILLmService`, `OllamaLlmService`, `GeminiLlmService`, `ClaudeCodeLlmService`, `CopilotCliLlmService` | LLM providers (see [Providers](#providers)) |

![The two axes of the framework: how work is defined, and how a prompt reaches a model](docs/assets/images/framework-map.png)

Architecture decisions and the v1-to-v2 migration are in [Architecture v2](https://github.com/jlrozano/AITaskAgent/blob/master/docs/ARCHITECTURE-v2.md).

---

## Features

### Pipelines and steps

`IPipeline.ExecuteAsync(name, steps, input, context?, pipelineTimeout?, ct, subscribers?)` runs the steps in order
through the middleware chain and returns the last result. `Pipeline` is a DI singleton. Steps share a `PipelineContext`
(metadata, cached results, event channel, services). Each result exposes `Value`, and `Error` on failure. A step has a
retry budget (`MaxRetries`, default 3), an optional `Timeout`, validators, display templates and hooks.

| Step | YAML `type` | Purpose |
|------|-------------|---------|
| `GroupStep` | `GroupStep` | Sequential sub-workflow in the same context; nestable |
| `ParallelStep` | `ParallelStep` | Concurrent branches, each with its own conversation and step path |
| `LoopStep` | `LoopStep` | Repeat until a `BreakStep` exits or `maxIterations` |
| `BreakStep` | `BreakStep` | Leave the enclosing loop, optionally conditional (`when`) |
| `SwitchStep<TIn>` | `SwitchStep` (`DeclarativeSwitchStep`) | Route on the input; `cases` and `default` in YAML |
| `RouterStep` | none (code) | Route on the option an LLM selected |
| `SuspendStep` | `SuspendStep` | Pause and ask for input; resume with the answer |
| `ExecStep` | `ExecStep` | Run an executable or batch file, no shell |
| `ScriptStep` | `ScriptStep` | JavaScript in an isolated worker |
| `CSharpStep` | `CSharpStep` | C# in the host process |
| `YamlLlmStep` | `LlmStep` | LLM step declared in YAML |
| `BaseLlmStep`, `TemplateLlmStep`, `StatelessTemplateLlmStep`, `IntentionAnalyzerStep` | none (code) | LLM steps in code |
| `ActionStep`, `DelegatedStep`, `TypedStep` | none (code) | Custom steps in code |

→ details: [Steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/steps.md), [Core concepts](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/core-concepts.md)

### Flow control

A step can add steps to its own result (`result.NextSteps.Add(step)`); the pipeline runs them before the next configured
one. Group, switch and router steps work this way, so the graph is built while it runs. Nothing prevents cycles.

`ParallelStep` runs each branch on `CloneForBranch()` (own conversation and step path; shared metadata and results).
`MaxDegreeOfParallelism` caps concurrency. `FailFast` (default `true`) fails the step when any branch fails; with `false`
each branch keeps its own error. A failing branch never cancels the others. The step returns a `ParallelResult` whose `Value`
maps each branch's step name to its result (`GetResult(name)`, `GetResult<T>(name)`). `LoopStep` leaves when an iteration ends
in a `BreakStep` that broke (the steps after it in that iteration do not run); `LoopExhaustedEvent` means the loop never converged.

![Group, Switch and Router push onto result.NextSteps; Loop and Parallel run their children themselves](docs/assets/images/flow-control-nextsteps.png)

→ details: [Steps, flow control](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/steps.md), [Architecture, non-linear flows](https://github.com/jlrozano/AITaskAgent/blob/master/docs/getting-started/architecture.md#non-linear-flows)

### Dynamic flows

The shape of a run does not have to be known up front. A step decides at run time what runs next, from data the pipeline
only sees while it runs, and what it chooses need not appear in the pipeline at all. In this example each file type has
its own branch, a `GroupStep` kept in a dictionary keyed by extension. `SwitchStep<TIn>` picks the branch that can handle
the incoming file and, once the branch is done, the run continues at a common step. An unknown extension goes to an
error branch instead, and since a pipeline stops at the first error result, that run ends there:

<!-- snippet: with stubs -->
<!-- snippet: context
IPipeline pipeline = null!;
-->
```csharp
// Branches that are not part of the pipeline: one GroupStep per file extension.
var branches = new Dictionary<string, IStep>(StringComparer.OrdinalIgnoreCase)
{
    [".csv"]  = new GroupStep("Csv",  [new ParseCsvStep(),  new ValidateRowsStep()]),
    [".json"] = new GroupStep("Json", [new ParseJsonStep(), new ValidateRowsStep()]),
};
IStep unknownFile = new UnknownFileStep();   // error branch: returns CreateErrorResult("Unknown file type ...")

var route = new SwitchStep<StepResult<string>>("RouteByExtension", (input, context) =>
{
    IStep branch = branches.TryGetValue(Path.GetExtension(input.Value), out IStep? found) ? found : unknownFile;
    return (branch, input);                   // the chosen branch runs next, with the same input
});

// route -> Csv | Json -> SaveImportStep      (UnknownFile ends the run with its error)
await pipeline.ExecuteAsync("ImportFile", [route, new SaveImportStep()],
    new StepResult<string>(new EmptyStep("Seed"), "orders.csv"));
```

The possible routes are the keys of the dictionary, so a new file type is one more entry, without touching the pipeline.
Each decision emits a `StepRoutingEvent` with the selected route. Both steps work through `NextSteps`: the switch adds
the chosen branch to its result, the group adds its own steps, and the pipeline runs them before going on to
`SaveImportStep`. Any step can do the same: add steps to `result.NextSteps` and they run next.

The dictionary can grow while the process runs. Here a NuGet package brings handlers for more file types: `PluginLoader`
installs it, registers its steps in the step registry, and the host adds each handler to the dictionary. The next file
of that type is routed to it, with no change to the pipeline and no restart:

<!-- snippet: context
IServiceProvider services = null!;
PluginLoaderOptions loaderOptions = null!;
ITrustPolicy trustPolicy = null!;
var branches = new Dictionary<string, IStep>();
-->
```csharp
// Convention of this example: the package tags its handlers "handler:<extension>", e.g. [StepTag("handler:.xml")].
IStepRegistry registry = services.GetRequiredService<IStepRegistry>();
var plugins = new PluginLoader(loaderOptions, registry, trustPolicy);            // sources, cache, install folder
LoadReport report = await plugins.InstallAsync("Acme.FileHandlers", "1.0.0");

foreach (RegisteredStep step in report.Registered.Where(s => s.Tag.StartsWith("handler:")))
    branches[step.Tag["handler:".Length..]] = registry.Create(step.Tag);        // ".xml" now has a branch
```

Nothing of the package runs before the trust policy approves it, and a step tag that collides with one already registered
rejects the whole package. Adding is live; removing or updating a plugin needs a restart.

→ details: [Steps, SwitchStep](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/steps.md#switchstep), [Steps, GroupStep](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/steps.md#groupstep), [Steps, NextSteps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/steps.md#nextsteps-dynamic-routing), [NuGet loader](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.NugetLoader/README.md#using-it-from-any-application)

### LLM steps, profiles and providers

`BaseLlmStep` runs as an `LlmAgent` and sends its prompt through the provider of the agent's profile, runs the tool loop, parses the response and retries
with the conversation rewound to a bookmark, so a bad answer is corrected without polluting the history. Typed results use
native structured output when the provider supports it, or the JSON schema injected into the system prompt otherwise.

Configuration is a matrix. A **provider** says where to connect (`BaseUrl`, `ApiKey`, priced models). A **profile** says which
model a step calls and how (provider, model, inference, fallbacks). Several profiles can share a provider. What the model
is told and given (system prompt, tools, skills) is the agent's (`LlmAgent`, or an agent definition `.md`) or the step's.

```json
{
  "AITaskAgent": { "LlmProviders": {
    "Providers": {
      "Gemini":     { "ServiceType": "gemini", "ApiKey": "${GEMINI_API_KEY}", "ApiVersion": "v1beta" },
      "OpenRouter": { "ServiceType": "openrouter", "BaseUrl": "https://openrouter.ai/api/v1/", "ApiKey": "${OPENROUTER_API_KEY}" }
    },
    "DefaultProfile": "default",
    "Profiles": {
      "default": { "Provider": "Gemini", "Model": "gemini-2.5-flash", "Inference": { "Temperature": 0.7, "UseStreaming": true } },
      "cheap":   { "Provider": "OpenRouter", "Model": "openai/gpt-4o-mini",
                   "Fallbacks": [ { "Provider": "Gemini", "Model": "gemini-2.5-flash" } ] }
    } } }
}
```

`ServiceType` is matched against the `Name` of a registered `ILlmService`. Configuration is validated when
`IOptions<LlmEnvironment>` is first resolved (not by `AddAITaskAgent()` or `UseAITaskAgent()`; resolve it at startup to fail
early): an unknown provider in a profile, a missing model or a missing required key throws. `ProfileDefaults` sets inference
defaults for every profile; the former keys `Roles`, `DefaultRole` and `RoleDefaults` are read until 1.0 with a warning
([Profiles (formerly Roles)](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md#profiles-formerly-roles)); vendor parameters go in `Inference.Options` and pass through verbatim.

The schema of a typed result comes from its `Value` type. A property marked `[ExcludeFromLlmSchema]` (code fills it after the
call) is left out of that schema but stays visible to prompt templates, which `[JsonIgnore]` would hide too. Without native
schema support (`Inference.JsonSupport = false`) the schema goes into the system prompt through `LlmPromptTemplates`.

**Attachments.** A user message can carry images and PDFs: `conversation.AddUserMessage(text, [MessageAttachment.FromBytes(
AttachmentKind.Image, "image/png", bytes)])`. Images work with the OpenAI-compatible, Responses, Gemini and Ollama services;
PDFs only with the Responses services and Gemini (chat completions and Ollama return a non-retriable failure that wraps a
`NotSupportedException`);
`claude-code` saves them as temporary files the model opens with its `Read` tool (`Attachments: Files`, the default). An
attachment weighs in the token budget with a fixed estimate (1000 tokens per image, 1500 per estimated PDF page) and its
base64 never reaches a log.

→ details: [LLM steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md), [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md),
[LLM steps, JSON response parsing](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md#json-response-parsing), [Schema prompt templates](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Llm/Configuration/LlmPromptTemplates.md),
[MessageAttachment](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Llm/Models/MessageAttachment.cs)

### Conversation

`ConversationContext` keeps the message history of an LLM run: bookmarks (create and restore), a sliding window (the first N
messages plus the most recent ones that fit the token budget, keeping tool-call and tool-result pairs together) and
per-branch cloning. It exists only in `LlmPipelineContext`; a pipeline with LLM steps refuses to start with a plain
`PipelineContext`. Conversations persist through `IConversationStorage` and reload with
`LlmPipelineContextFactory.CreateForConversationAsync`.

→ details: [Conversation](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/conversation.md), [Conversation storage](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/conversation-storage.md)

### Tools

Tools are functions the model calls. Extend `LlmTool` (template method: implement `Name`, `Description`,
`ParametersSchema`, `InternalExecuteAsync`); the framework adds the trace, events, metrics and error handling. `ITool` gives
full control: the tool loop still wraps every call in the `Tool.<name>` span and the tool metrics (`ToolInvoker`), but a
directly implemented tool sends no `tool.started`/`tool.completed` events.

The tool loop ends on a final answer, on `MaxToolIterations` (default 5), on a repetition guard (read-only tools may repeat
more than mutating ones), or when a tool throws `ToolLoopStopRequestedException`. Duplicate calls in one batch are dropped.
`UsageGuidelines` go into the system prompt. Tools are registered in DI and reached by name through `ITools`; YAML steps
declare them as `tools: [...]`. A `ToolAlias` service gives a tool another name for that list (for instance
`FileTools:write_to_file`): the model still sees `ITool.Name`, and a bare name wins over an alias. Tools that need arguments
or dependencies can come from an `IToolSource` (`builder.AddToolSource(...)`) in a host that loads plugins, which calls its
`Create` with the plugin's `PluginContext` (folder and configuration section), as the workflow designer does. The library only
registers the source: a plain host registers its tools as `ITool` instead.

![The tool loop and its exits: final answer, iteration cap, repetition cut, tool stop request and suspension for input](docs/assets/images/tool-invocation-loop.png)

→ details: [Tools](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/tools.md), [Tools advanced](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/tools-advanced.md), [Custom tools](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-tools.md)

### Commands and skills

A line `/name arguments` is either a command or a skill, in one shared name space (`ISlashCatalog`, ready for a `/` menu).
A command (`ICommand`: `DelegateCommand` for code, `StepCommand` for any step, an LLM step included) is run by the host
through `ICommandRegistry`; the model never sees it. A skill is text for the model in the Agent Skills format (a folder with
a `SKILL.md`): as in Claude Code, skills are indexed in the system prompt of the steps whose agent has them and loaded
with a single `load_skill` tool; those with `disable-model-invocation: true` cost nothing until the user activates them
for a turn (`context.ActivateSkills(...)`), and `user-invocable: false` keeps one out of the `/` menu. Skills go in the agent (`LlmAgent.Skills`, or `skills:` in an agent definition `.md`) or in the step.

→ details: [Commands and skills](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/commands-and-skills.md)

### Agent coordination

`AITaskAgent.Extensions.Agents` puts a **principal** agent in front of a catalog of **sub-agents** (Markdown files with a
frontmatter, agents created in the conversation, or `LlmAgent`s from code). The principal launches them as background workers
inside one pipeline run; each launch returns at once and the coordinator wakes the principal as they finish. While they work,
the user can keep writing, and a sub-agent can stop to ask a question. When steps depend on each other the principal
plans them with `run_plan` (agent steps in sequence and in parallel, or a YAML workflow by name), each step seeing the results
of the one before. What the user types is read before the principal sees it: `/name` is a command, a skill or an agent,
in that order. Two flags say who may launch an agent: `user-invocable` (the user, from the `/` menu) and
`disable-model-invocation` (the principal); an agent with both closed is launched by nobody.

→ details: [Agent coordinator](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/agent-coordinator.md). Working example: `Samples/KitsDemo`.

### Intention routing

`IntentionAnalyzerStep<TIn>` classifies its input into one of several `IntentionOption`s (`Id` and description) and returns an
`Intention`: the selected option, a reason, user feedback (`NeedMoreInfo`, a message and `Questions` with `ChoiceChips` a UI
can render) and an expanded prompt. The catalogue is always appended to the
system prompt. An option the model invents fails validation; the valid names are fed back and the step retries.
`RouterStep` then routes on the selected `Id` (case-insensitive) and passes its input through unchanged.

→ details: [Intention routing](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/intention-routing.md)

### Open-weight models

Many open-weight models write tool calls into the message text, or reason inside `<think>` tags. The OpenAI-compatible
provider recovers both: `ToolCallXmlParser` recognises five notations, streamed or not, and only matches tool names the step offers, and
`ThinkTagReasoningExtractor` separates reasoning from content in streaming too, where a tag can be split across chunks.
Both stages are pluggable through `OpenAiPluginRegistry`, which is process-wide.

→ details: [Open-weight models](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/open-weight-models.md)

### Human-in-the-loop

A run can stop, wait for a person or another system, and resume later. Finished steps are served from the cache on resume, so
what they did is not repeated; what had not finished runs again (the step that suspended and any container waiting for it). The suspended context is saved in `IPipelineContextStorage` (memory, or one JSON
file per run) and reloaded by correlation id.

Three ways to ask: `SuspendStep` in YAML; a step returning a `SuspendStepResult` in code; `PipelineSuspension.Request(...)`
from a tool, tag handler or hook (an LLM step stops its tool loop, suspends and goes on with its turn on resume; any other step
finishes and the run pauses before the next one). The model itself can ask with
`request_user_input` (`RequestUserInputTool`, `RequestUserInputTagHandler`). That tool derives from `SuspendTool`, the base for
any tool whose call pauses the run: the subclass turns the arguments into a `SuspensionRequest`, or into an error text the
model can correct.

<!-- snippet: context
IPipeline pipeline = null!;
IStep[] steps = [];
IStepResult input = null!;
PipelineContext context = null!;
-->
```csharp
var first = await pipeline.ExecuteAsync("approval", steps, input, context);
if (first is AwaitingInputResult waiting) { /* show waiting.Message; store context */ }

var resumed = await pipeline.ExecuteAsync("approval", steps,
    new StepResult<string>(new EmptyStep("Human"), "approved"), context);
```

**Known limitation:** a suspension inside a `ParallelStep` branch is lost, because the parallel step does not propagate
`SuspendInfo`. Do not suspend inside a branch yet.

→ details: [Human-in-the-loop](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/human-in-the-loop.md)

### Streaming and tag handlers

Streaming is a profile setting (`UseStreaming`). Each chunk is an `LlmResponseEvent`, with `IsThinking` for reasoning. Action
tags written into response text (for example `<write_file>`) are parsed by `StreamingTagParser` and dispatched to
`ITagHandler` implementations (`TagHandlerBase`), with `TagStartedEvent` and `TagCompletedEvent`. Every executed tag counts as
progress for the tool loop's repetition guard; a handler whose tag can repeat without adding anything implements
`ITagProgressAware` so the repeat is still caught. FileTools ships `WriteFileTagHandler` (`<write_file path=...>`), bound to the
same allowed directories as the file tools; register it yourself.

→ details: [Tag handlers](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/tag-handlers.md), [LLM steps, streaming](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md#streaming), [Event system](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/event-system.md)

### Declarative pipelines (YAML)

A pipeline can be YAML. Each step is a map with `id` and `type` (a registry tag); other keys are the step's public
properties, validated by name and type. Containers (`GroupStep`, `ParallelStep`, `LoopStep`, `SwitchStep`) nest children.
`dependsOn` orders top-level steps. Inputs and outputs are validated at run time against JSON Schema files. No C# is
generated.

```yaml
name: DocumentPipeline
steps:
  - id: classify
    type: LlmStep
    inputSchema: DocumentInput
    outputSchema: ClassificationOutput
    profileName: default
    userPrompt: "Document: {{input.content}}. Classify it."
  - id: route
    type: SwitchStep
    dependsOn: [classify]
    on: input.type
    cases:
      invoice: [ { id: extract, type: LlmStep, userPrompt: "Extract the amount and the vendor" } ]
    default: [ { id: other, type: ScriptStep, script: "return { note: 'unhandled' };" } ]
```

<!-- snippet: context
IServiceCollection services = null!;
IStepResult input = null!;
CancellationToken ct = default;
-->
```csharp
services.AddAITaskAgent();
services.AddScriptExtension();      // optional
services.AddAITaskAgentYaml();
var provider = services.BuildServiceProvider();
provider.UseAITaskAgent();
await provider.GetRequiredService<SchemaRegistry>().LoadFromFolderAsync("schemas");
var pipeline = await provider.GetRequiredService<YamlPipelineFactory>().CreateFromFolderAsync("pipelines");
var result = await pipeline.ExecuteAsync(input, cancellationToken: ct);
```

The reader has a fixed budget (64 levels, 200,000 expanded nodes, cyclic aliases rejected). Unknown types, profiles, tools,
schema mismatches and `dependsOn` cycles fail when the pipeline is built.

→ details: [YAML pipelines](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/yaml-pipelines.md), [ARCHITECTURE-v2, YAML v2](https://github.com/jlrozano/AITaskAgent/blob/master/docs/ARCHITECTURE-v2.md#yaml-v2)

### JavaScript steps (ScriptStep)

`ScriptStep` runs the body of `function (input, context)` on V8 and returns its `return` value as JSON. A run compiles all the
scripts it knows in advance into one bundle, in one worker process (`AITaskAgent.Extensions.Script.Worker`); every call
runs in a fresh V8 context, and the host never loads V8. Each call has a time limit (`timeoutMs`, 5000 by default), heap
(`maxHeapMb`, 64, ceiling 128) and stack limits, and the process has an OS memory limit (job object on Windows). A crash or
runaway script becomes an error result. Host functions are default-deny (`allow` in the step and a grant in the host).

What a script may reach is declared: `uses: [name]` opens a host library (`require('name')`, registered with
`AddScriptLibrary`); `allow: [ns.fn]` exposes a host function granted by `ConfigureScriptHost` (built-ins `config.get`,
`file.readText`, `file.exists`; your own with `AddScriptHostFunction`); `AddScriptObject<T>(name)` offers the public methods of a
.NET object as `host.<name>.<method>(args)`. `nextStep({ type, id, ... })` queues steps that come back as `NextSteps`, and
`progress(message, current?, total?)` sends a `StepProgressEvent`. A function a library exports can also be a validator, result
validator or hook of any step (`js:<library>.<function>`, limits in `ConfigureJsValidators`). `ScriptChecks.Check` and
`ScriptSyntax.CheckAsync` check names and syntax without running anything.

Cost: one process per run, about 0.4 s of start-up in the development measurements, then about 1-1.5 ms per call. The
native V8 binary for the platform must be present (`win-x64`, `linux-x64`).

→ details: [ScriptStep in YAML](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/yaml-pipelines.md#scriptstep-javascript-declarable),
[Script extension](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Script/README.md), [Extending a script](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Script/README.md#extending-a-script),
[JavaScript validators](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Script/README.md#javascript-validators), [JavaScript hooks](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Script/README.md#javascript-hooks), [Script objects](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Script/README.md#script-objects)

### C# steps (CSharpStep)

`CSharpStep` (in `AITaskAgent.Extensions.CSharp`) compiles C# declared in a pipeline with Roslyn and runs it in the host
process with the full API. It is not isolated: use it for trusted code only.

The host compiles the bodies of a package, its shared declarations (`csharp/shared.cs`) and one class per schema into one
assembly (`CSharpUnitCompiler.CompileAsync`, registered with `AddCSharpUnit`), cached by the SHA-256 of the sources in memory
and, with `CSharpCompileOptions.CacheDirectory`, on disk. Diagnostics map back to the YAML line. `[Hook]`, `[Validator]` and
`[ResultValidator]` static methods and `[ResponseType]` classes of `shared.cs` register as hooks, validators and response types.
A body writes with `call.Log(...)` and reports with `call.Progress(...)`. An `ICSharpExecutionPolicy` in DI can deny a step,
hook or validator before it runs; `CompleteAsync` gives code completion for an editor.

→ details: [CSharpStep README](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.CSharp/README.md)

### External processes (ExecStep)

`ExecStep` runs an executable or batch file and returns its stdout. It is not a shell: each argument is one rendered value,
so templates cannot inject commands. The environment is minimal unless `inheritEnvironment: all`; timeouts and an output cap
apply; on Windows the process runs in a job object that kills its descendants. Errors are typed (`ExecStepException`,
`TimeoutException`, cancellation), so retries never re-run the command by accident. An `IExecStepPolicy` in DI can deny
commands or confine the working directory. Without a policy everything is allowed, with the host's privileges.

→ details: [ExecStep in YAML](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/yaml-pipelines.md#execstep-running-an-external-executable),
[ARCHITECTURE-v2, ExecStep](https://github.com/jlrozano/AITaskAgent/blob/master/docs/ARCHITECTURE-v2.md#execstep-one-process-per-execution-no-shell)

### Prompt templates

One engine, `TinyTemplateRendered`, renders prompts and display texts over `{ input, context }`: `{{ input.field }}`,
`{{ context.key }}`, `??` defaults, pipes (`json`, `yaml`, `csv`, `upcase`, `downcase`, `capitalize`, `strip`, `date`,
`default`, `size`), includes and comments. `FileTemplateProvider` resolves template names to `.md` files, with an LRU and TTL
cache (5 minutes by default).

→ details: [Template provider guide](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Core/Support/Template/TemplateProviderGuide.md),
[Template examples](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Core/Support/Template/TemplateEngineExamples.md)

### Cost and pricing

Prices are configuration: each provider lists models with `InputPricePerMillion`, `OutputPricePerMillion` and optionally
`CachedInputPricePerMillion`. `LlmProvider.CalculateCost(...)` returns `null` for an unpriced model, never 0 by accident.
The cost is on the step result (`CostUsd`), on `LlmResponseEvent` and in the `aitaskagent.llm.cost` metric: the one the
service reports when it reports one (`claude-code` does), else computed from the configured prices. No price table is
kept in code; OpenRouter's listing API returns prices.

→ details: [Configuration, cost calculation](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md#cost-calculation),
[PRICING](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Llm/Configuration/PRICING.md)

---

## Monitoring and observability

Five independent channels describe a run:

| Channel | API | Use |
|---------|-----|-----|
| Events | `IEventChannel`, `IProgressEvent` | Real-time UI, SSE, WebSocket, per-run subscribers. The whole event reaches subscribers, in process |
| Logs | `ILogger`, event `WriteLog` | Debugging; one log line per event, with the common fields only (type, step, correlation id) unless the event adds its own; every log entry written while a step runs carries `Step`, `Path`, `CorrelationId` in a logging scope |
| Traces | `Activity` on `ActivitySource` `AITaskAgent` | Distributed tracing: OpenTelemetry, Application Insights, Seq, Jaeger |
| Event spans | `EventTelemetryBridge`, `ActivitySource` `AITaskAgent.Events` | Opt-in: the events as spans under the step that raised them, with usage, cost and duration |
| Metrics | `Meter` `AITaskAgent.Pipeline` | Dashboards and alerts through OpenTelemetry |

![Traces and metrics leave through the OpenTelemetry SDK by name; events leave as log lines and, with the bridge, as spans](docs/assets/images/telemetry-fanout.png)

Traces and metrics reach OpenTelemetry by name. Events take two other paths. Each one is written as a log line, so an
OpenTelemetry logging provider (or Serilog, Seq...) exports it, but that line carries the common fields only. And the
[event bridge](#event-spans), once enabled, turns events into spans with their own fields. The whole event, as an object,
goes only to subscribers inside the process.

### Event channel

`IEventChannel` is a DI singleton. Events route by `CorrelationId`: a subscriber with an id sees only that run; a subscriber
with none sees everything. One channel is therefore safe for a server running many pipelines.

<!-- snippet: context
using Newtonsoft.Json;

IServiceProvider provider = null!;
PipelineContext context = null!;
HttpResponse response = null!;
CancellationToken ct = default;
-->
```csharp
var events = provider.GetRequiredService<IEventChannel>();
using IDisposable sub = events.Subscribe(async (evt, ct) =>
{
    if (evt is StepCompletedEvent done)
        Console.WriteLine($"{done.StepName}: {(done.Success ? "OK" : "FAILED")} in {done.Duration.TotalMilliseconds} ms");
}, correlationId: context.CorrelationId);

await using IEventSubscription stream = events.CreateSubscription(capacity: 500, correlationId: context.CorrelationId);
await foreach (IProgressEvent evt in stream.Reader.ReadAllAsync(ct))
    await response.WriteAsync($"data: {JsonConvert.SerializeObject(evt)}\n\n", ct);
```

- **Handler** (`Subscribe`): a bounded buffer and a background loop. Capacity from `AITaskAgent:Observability:EventChannelCapacity` (1000).
- **Reader** (`CreateSubscription`, `IEventSubscription.Reader`): the shape for SSE or WebSockets. Default capacity 100.
- Buffers use `DropOldest`: a slow consumer never blocks the pipeline; the oldest event is dropped, with one warning per episode.
- **Per-run subscribers**: `ExecuteAsync(..., subscribers: [...])` creates a local channel for that run, so concurrent runs never see each other.
- **SSE and WebSockets are not built in.** The framework gives the reader; the endpoint is application code.

→ details: [Event system, subscribing](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/event-system.md#subscribing),
[Custom events](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-events.md)

![One singleton channel filters events by correlation id into per-subscriber bounded buffers](docs/assets/images/event-correlation-routing.png)

### Event catalogue

All events implement `IProgressEvent`. Those below live in `AITaskAgent.Observability.Events` (the agent coordinator's own
events are in `AITaskAgent.Agents.Events`); all but `StepProgressEvent` derive from `ProgressEventBase` (`StepName`, `EventType`, `Timestamp`, `CorrelationId`, `SuppressFromUser`).

| Event | `EventType` | Emitted by | Meaning |
|-------|-------------|------------|---------|
| `PipelineStartedEvent` / `PipelineCompletedEvent` | `pipeline.started` / `pipeline.completed` | `Pipeline` | Run begins and ends. A suspended run completes with `Success = false`, `ErrorMessage = "Suspended awaiting input"` |
| `PipelineSuspendedEvent` | `pipeline.suspended` | `Pipeline` | Run waits for input; carries `TargetStepPath` and branch info |
| `PipelineResumingEvent` / `PipelineResumedEvent` | `pipeline.resuming` / `pipeline.resumed` | `Pipeline` | Resumed run starts; the answer is handed over |
| `StepStartedEvent` | `step.started` | `ObservabilityMiddleware` (attempt 1), `RetryMiddleware` | Each attempt. May repeat for one step |
| `StepCompletedEvent` | `step.completed` | `ObservabilityMiddleware` | Once per step, after all retries: `Success`, `Duration`, `ErrorMessage`, `AdditionalData`, `Display` |
| `StepValidationEvent` | `step.validation` | `RetryMiddleware` | Structural or semantic validation failed (`ValidationType`) |
| `StepTimeoutEvent` | `step.timeout` | `TimeoutMiddleware` | Step exceeded its limit |
| `StepRoutingEvent` | `step.routing` | `SwitchStep<TIn>`, `RouterStep` | Route chosen; the declarative `SwitchStep` emits it too, through the `SwitchStep<TIn>` it runs |
| `BranchStartedEvent` / `BranchCompletedEvent` | `branch.started` / `branch.completed` | `ParallelStep` | Branch lifecycle |
| `LoopExhaustedEvent` | `loop.exhausted` | `LoopStep` | `maxIterations` reached without a break |
| `LlmRequestEvent` | `llm.request` | `BaseLlmStep`, once before the first call | What is sent: model, system prompt and user message (cut at 16,384 characters), tool names, history size |
| `LlmResponseEvent` | `llm.response` | `BaseLlmStep` | Each streamed chunk and the final response: `Content`, `IsThinking`, `TokensUsed`, `CostUsd`, `ToolCalls` |
| `ToolStartedEvent` / `ToolCompletedEvent` | `tool.started` / `tool.completed` | `LlmTool`, `McpToolWrapper` | Tool lifecycle; `AdditionalData` holds `parameters` and `result`; `Display` |
| `TagStartedEvent` / `TagCompletedEvent` | `tag.started` / `tag.completed` | `StreamingTagParser`, `TagHandlerBase` | Action tag recognised; its handler finished or the tag was never closed |
| `StepProgressEvent` | set by the sender | FileTools, `ScriptStep`, `CSharpStep` | Free-form progress; `EventType` is chosen by the sender |

A step served from the cache sends no event; it only appears in the debug log.

`step.started` can arrive more than once per step (one per attempt, from two middlewares), while `step.completed` arrives
once. Pairing them one to one leaks.

### Display text

Steps and tools declare `DisplayStart` and `DisplayEnd` templates. The rendered text goes to `Display` on the start and end
events of steps and tools. Templates see `input` or `args`, `context`, `data`, and at the end `output` or `result`,
`success`, `error`, `durationMs`. In YAML: `display: { start: ..., end: ... }`. A host can map names to templates with an
`IDisplayTextProvider`. Rendering never throws and never delays the step; text is cut at 500 characters.

→ details: [Event system, Display text](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/event-system.md#display-text)

### Automatic logging

`EventChannel` writes every event through `WriteLog` when `AITaskAgent:Observability:EventLogLevel` is not `None` (default
`Debug` with DI). Events marked `SuppressFromUser` are logged too. `LlmRequestEvent` logs only sizes, because prompts can
hold customer data. Filter the channel in Serilog with the `AITaskAgent.Observability.EventChannel` source context.

→ details: [Event system, automatic logging](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/event-system.md#automatic-logging)

### OpenTelemetry traces

The framework emits spans on the `ActivitySource` named `AITaskAgent`. Wiring:

<!-- snippet: context
WebApplicationBuilder builder = null!;
-->
```csharp
using AITaskAgent.Core;   // AITaskAgentConstants
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Services.AddAITaskAgent();
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(AITaskAgentConstants.TelemetryTags.ActivitySourceName).AddOtlpExporter())
    .WithMetrics(m => m.AddMeter(AITaskAgentConstants.TelemetryTags.MeterName).AddOtlpExporter());
```

| Span | Kind | Created by |
|------|------|------------|
| `Pipeline.<name>` | Internal | `Pipeline` |
| `Step.<name>` | Internal | `ObservabilityMiddleware`, once per step (not per attempt) |
| `LLM.Invoke` | Client | `BaseLlmStep`, once per model call |
| `Tool.<name>` | Internal | `ToolInvoker`, once per tool call, whatever the `ITool` derives from (MCP tools included) |
| `Agent.<name>` | Internal | The agent coordinator, once per activation of an agent (`Agent.principal` for the principal); an answer continues the same trace, and links say whose results it used |

Main tags: `pipeline.name`, `pipeline.step_count`, `step.name`, `step.type`, `step.success`, `step.duration_ms`,
`correlation.id`, `llm.model`, `llm.provider`, `llm.tokens_used`, `llm.prompt_tokens`, `llm.completion_tokens`, `llm.cost_usd`,
`llm.iteration`, `llm.finish_reason`, `tool.name`, `tool.duration_ms`, `tool.success`, `agent.name`, `agent.outcome`,
`error.type`.

The text of prompts, answers, tool arguments and results is in the spans only with `AITaskAgent:Observability:IncludeContent`
(default `false`, cut at `MaxContentChars`, 8192), and in the logs only at the `Trace` level: it can hold customer data.

`AITaskAgent:Observability:EnableTracing` and `EnableMetrics` (default `true`) switch the framework's own spans and
recordings off process-wide; spans you create on `Telemetry.Source` are unaffected.

**Exporters** are application choices: Application Insights (`Azure.Monitor.OpenTelemetry.Exporter`), Seq (OTLP HTTP
protobuf to port 5341, `/ingest/otlp/v1/traces` and `/metrics`), Jaeger or any OTLP collector.

A pipeline that runs inside an ASP.NET Core request is a child of the request's activity, and with the default
parent-based sampler its spans are dropped when that activity is not sampled (it is not when nobody listens to the ASP.NET
Core source): the logs show a trace id and the backend shows no trace. Use an always-on sampler
(`SetSampler(new AlwaysOnSampler())`, as `Samples/KitsDemo` does) or make sure the request's activity is sampled.

→ details: [OpenTelemetry](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/opentelemetry.md)

### Event spans

The event bridge is an optional extra: a subscriber of the channel that turns events into spans, for a host that wants its own
events (or those of tags, validation or plans) in the trace too, under the span that raised them. It is off by default.
Enable it in configuration or in code, and register its source next to the framework's:

<!-- snippet: context
WebApplicationBuilder builder = null!;
-->
```csharp
using OpenTelemetry.Trace;

builder.Services.AddAITaskAgentEventTelemetry();                  // or AITaskAgent:Observability:EventTelemetry:Enabled = true
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(AITaskAgentConstants.TelemetryTags.ActivitySourceName)
                       .AddSource(AITaskAgentConstants.TelemetryTags.EventsActivitySourceName)   // "AITaskAgent.Events"
                       .AddOtlpExporter());
```

- **Spans**: `Event.<event type>` on the `AITaskAgent.Events` source, one per event, except the start markers
  (`*.started`, `pipeline.resuming`), the streaming chunks of `llm.response` (its final response carries the usage and the cost)
  and `StepProgressEvent`. An event with a `Duration` becomes a span that ends at its timestamp and starts `Duration` earlier:
  a reconstruction, not a measurement.
- **Tags**: `event.type`, `step.name`, `correlation.id`, `event.schema_version`, and the event's own non-sensitive properties
  read by name (`event.success`, `tool.name`, `llm.model`, `llm.tokens_used`, `llm.cost_usd`, `agent.name`...). A custom event
  with those property names is covered without code.
- **Content** (`llm.content`, `llm.system_prompt`, `llm.user_message`, `event.display`, `event.data` with a tool's parameters
  and result, question and answer text) is left out unless `IncludeContent` is true, and is cut at `MaxContentChars` (2048).
- **Limits**: events marked `SuppressFromUser` never reach subscribers, so they never reach the bridge. A run with its own channel
  (`ExecuteAsync(..., subscribers: [...])`) does not feed the singleton channel the bridge listens to. The bridge runs on a
  background loop, and a subscriber that cannot keep up loses its oldest events (`DropOldest`).

→ details: [OpenTelemetry, Bridging events to traces](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/opentelemetry.md#bridging-events-to-traces)

### Metrics

| Instrument | Type | Dimensions |
|------------|------|------------|
| `aitaskagent.pipeline.executions` | counter | `pipeline.name` |
| `aitaskagent.pipeline.duration` | histogram (ms) | `pipeline.name`, `step.success` |
| `aitaskagent.step.executions` | counter | `step.name`, `step.success` |
| `aitaskagent.step.duration` | histogram (ms) | `step.name` |
| `aitaskagent.step.errors` | counter | `step.name` |
| `aitaskagent.step.retries` | counter | `step.name` |
| `aitaskagent.llm.requests` | counter | `llm.model`, `llm.provider` |
| `aitaskagent.llm.tokens` | counter | `llm.model`, `llm.provider` |
| `aitaskagent.llm.cost` | counter (USD) | `llm.model`, `llm.provider` |
| `aitaskagent.llm.duration` | histogram (ms) | `llm.model`, `llm.provider` |
| `aitaskagent.tool.executions` | counter | `tool.name`, `step.success` |
| `aitaskagent.tool.duration` | histogram (ms) | `tool.name` |

Defined in `AITaskAgent.Core/Base/Metrics.cs`; readable with any `MeterListener`.

### Enriching traces and events

Steps override `EnrichActivityBefore/After`, `EnrichStartedEvent` and `EnrichCompletedEvent`, or attach an `IEnrichable`
through `step.Enrichable`; custom fields go into the completed event's `AdditionalData`. `LlmTool` exposes the same four hooks
as `virtual` methods. Its `AdditionalData` already holds `parameters` and `result`; add to it rather than replacing it.
The same slots exist as hooks (`StepHooks`), so enrichment can be attached from outside the class, from YAML or from JavaScript.
Only the first attempt of a step is enriched, and a throwing hook is ignored while a throwing override or `Enrichable`
fails the step.

→ details: [Event system, enriching events](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/event-system.md#enriching-events), [OpenTelemetry](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/opentelemetry.md), [Hooks and validators](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/hooks-and-validators.md)

### Token and cost tracking

Model responses carry `TokensUsed`, `PromptTokens`, `CompletionTokens`, `CachedPromptTokens` and `ReasoningTokens` when the
provider reports them. The step result exposes `TokensUsed` and `CostUsd`. Metrics `aitaskagent.llm.tokens` and
`aitaskagent.llm.cost` aggregate them by model and provider.

### Replay

There is no replay API. A run can be reconstructed from the event log if `EventLogLevel` is enabled and the logs are kept,
filtered by source context and `CorrelationId`. Resuming a suspended run is the replay that matters for correctness.

### Consumers of the events

- **`Web/chat`** consumes the `chat-protocol/1` stream over SSE; a host adapter maps pipeline events to it.
- **PipelineVisualizer** (sample) streams Serilog events through an SSE sink and draws the run in a browser.
- **YamlPipelineDemo** (sample) subscribes to `IEventChannel` to show an LLM's reasoning as it arrives.

---

## Extensibility

### Custom steps

Derive from `TypedStep<TIn, TOut>` and implement `ExecuteAsync(input, context, attempt, lastResult, ct)`, returning
`CreateResult(...)` or `CreateErrorResult(...)`. Derive from `StepBase` for the full lifecycle (`FinalizeAsync` runs once after
the last attempt; `SaveStateAsync` and `RestoreStateAsync` take part in suspension). A step that needs an LLM context declares
`RequiredContext`. A result can override `ValidateAsync` for structural checks.

→ details: [Custom steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-steps.md), [Steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/steps.md)

### Registering steps: extensions

A step that YAML should declare carries `[StepTag("Name")]`; its public properties with setters become the YAML keys. An
extension makes it available. `IExtension` has `Name`, `Register(IExtensionBuilder)` and optional `ConfigurationType` and
`Info()`. `AddExtension` runs `Register` once per name.

<!-- snippet: with stubs -->
<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
public sealed class MyStepsExtension : IExtension
{
    public string Name => "MyCompany.Steps";
    public void Register(IExtensionBuilder builder) => builder.AddStep<NormaliseStep>();
}
services.AddExtension(new MyStepsExtension());
```

`IExtensionBuilder` also registers tool types and instances, hooks from an assembly, response types, script objects and
template sources. The framework loads no assemblies by itself.

→ details: [Custom extensions](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-extensions.md) (in Spanish)

### Plugins loaded from NuGet

`AITaskAgent.NugetLoader` loads plugins at run time. `NugetResolver` resolves packages from NuGet feeds or a local folder of
`.nupkg` files; `PluginLoader` loads a plugin folder or package and registers what its `IExtension` contributes, under an
`ITrustPolicy`. Loading is all or nothing. A host can compare what the extension declares in `Info()` with what it registered.

Each NuGet plugin is pinned by a `nuget.lock.json` (exact versions and hashes); the approved content hash is kept in
`plugins.json`, so a changed package or folder asks for trust again. A folder plugin may carry a `plugin.json` manifest. A plugin
declares its settings with at most one `IPluginConfiguration` (options type, JSON Schema, defaults) and receives its folder and
section as `PluginContext`. A step tag, hook or response type name another owner already has rejects the whole plugin
(`collision`). `LocalNupkgRepository` checks and stores `.nupkg` files added from disk, to be used as an offline source. Adding
is live; removing or updating needs a restart.

→ details: [Plugins](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/plugins.md) (including how a step stays configurable by a designer that does not know it), [NugetLoader README](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.NugetLoader/README.md), [Trust](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.NugetLoader/README.md#trust),
[Local repository](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.NugetLoader/README.md#local-repository-of-nupkg-files), [Limits](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.NugetLoader/README.md#limits), [ExamplePlugin](https://github.com/jlrozano/AITaskAgent/blob/master/Samples/ExamplePlugin/README.md)

### Custom tools

<!-- snippet: name weather-tool -->
```csharp
using AITaskAgent.Core.Models;        // PipelineContext
using AITaskAgent.LLM.Tools.Base;     // LlmTool
using Microsoft.Extensions.Logging;

public sealed class WeatherTool : LlmTool
{
    public override string Name => "get_weather";
    public override string Description => "Gets the current weather for a city";
    public override bool IsReadOnly => true;
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
        { "type": "object", "properties": { "city": { "type": "string" } }, "required": ["city"] }
        """);
    protected override Task<string> InternalExecuteAsync(
        string argumentsJson, PipelineContext context, ILogger logger, CancellationToken ct)
        => Task.FromResult("{\"temperature\": 22}");
}
```

`LlmTool.ExecuteAsync` is non-virtual and wraps `InternalExecuteAsync` with trace, events and metrics. Return an error string
for a recoverable problem; throw for a system failure (the model then receives `Error executing tool: ...`).

→ details: [Custom tools](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-tools.md)

### Custom middlewares

An `IPipelineMiddleware` wraps every step of every run. Registration is global and runs in registration order, outside the
internal middlewares. A middleware is shared by all runs, so keep it stateless.

<!-- snippet: with stubs -->
<!-- snippet: context
IServiceProvider provider = null!;
-->
```csharp
provider.RegisterPipelineMiddleware<MetricsMiddleware>();   // or PipelineMiddlewareRegistry.Register(instance)
```

→ details: [Middlewares](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/middlewares.md), [Custom middlewares](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-middlewares.md)

### Custom events

Derive from `ProgressEventBase`, override `EventType`, and override `WriteLog` for a richer log line. Send with
`context.SendEventAsync(...)`, which never throws and is a no-op without a channel. Set `CorrelationId = context.CorrelationId`
on the event: `SendEventAsync` does not fill it in, and without it a subscriber of one run never receives the event.

→ details: [Custom events](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-events.md)

### Custom LLM providers

Implement `ILlmService`: `Name` (matched to `ServiceType`), `InvokeAsync`, `InvokeStreamingAsync`, `EstimateTokenCount`,
`GetMaxContextTokens`. `Describe()` and `ListModelsAsync()` have defaults. Cost is computed by the framework from configured
prices. Report errors as `LlmResult.Failure(...)` with `IsRetriable`, not by throwing. Register with
`services.AddSingleton<ILlmService, MyService>()`.

→ details: [Custom LLM providers](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-llm-providers.md), [Configuration, service declarations](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md#what-each-service-declares)

### Custom storage

| Interface | Stores | Built-in (`AITaskAgent:Storage:*`) |
|-----------|--------|-------------------------------------|
| `IConversationStorage` | Conversations | `memory`, `file` (JSON), `yaml` |
| `IPipelineContextStorage` | Suspended runs | `memory`, `file` (one JSON per correlation id) |

A storage you register yourself wins over the configured one, before or after `AddAITaskAgent()`. `PipelineContextSerializer`
can be reused by a database-backed storage.

→ details: [Conversation storage](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/conversation-storage.md), [Persisting a suspended run](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/human-in-the-loop.md#persisting-a-suspended-run)

### Hooks and validators

Hooks are named extension points attached without subclassing. In C# they are delegates on `step.Hooks`; in YAML they are
names registered in `IHookRegistry`.

| Slot | Type | Purpose |
|------|------|---------|
| `PostProcess` | `StepHooks` | After each successful attempt, before validation; can change the result |
| `OnFinalize` | `StepHooks` | Once after the last attempt |
| `OnTimeout` | `StepHooks` | When the step's time limit expires, before it is cancelled; returns whether the step ends by itself. Code only, not a YAML `hooks:` key |
| `EnrichActivityBefore/After`, `EnrichStarted`, `EnrichCompleted` | `StepHooks` | Observability enrichment |
| `BuildUserMessage`, `BuildSystemMessage`, `ConfigureRequest`, `ParseResponse` | `LlmStepHooks` | Shape the prompt, request or parsed response |
| `SelectConversation`, `OnConversationCreated`, `OnToolLimit` | `LlmStepHooks` | Choose the conversation; answer when the tool loop ends without one |

Validators: `IStepValidator` (semantic, `AddValidator`) and `IResultValidator` (`AddResultValidator`). A failure emits
`StepValidationEvent` and retries with the error as feedback. `IPipelineRunHook` runs once per run before any step; a step
that needs preparation implements `IPipelineRunHookProvider` (`ScriptStep` compiles its bundle there). The class that drives
this, `PipelineRunHooks`, is internal.

In YAML:

```yaml
- id: Auditor
  type: LlmStep
  outputSchema: Finding
  validators: [Findings.NoDuplicates]
  resultValidators: ["schema:Finding", Findings.Check]
  hooks:
    postProcess: Reports.AttachProvenance   # [Hook]-attributed method
    onFinalize: Notes.End
    buildUserMessage: js:orders.withLanguage  # or a JavaScript function
```

A wrong name, kind or signature is a build error that lists what is available.

→ details: [Hooks and validators](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/hooks-and-validators.md) (every slot, order, errors, registration), [Steps, hooks](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/steps.md#hooks), [LLM steps, hooks](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md#hooks),
[YAML, hooks and validators](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/yaml-pipelines.md#hooks-and-validators-on-any-step),
[Custom steps, validators](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-steps.md#attachable-validators)

### Configuration

Everything lives under the `AITaskAgent` section.

| Section | Keys | Effect |
|---------|------|--------|
| `Observability` | `EventLogLevel`, `EventChannelCapacity`, `EnableTracing`, `EnableMetrics`, `IncludeContent`, `MaxContentChars`, `EventTelemetry` (`Enabled`, `IncludeContent`, `MaxContentChars`) | Logging, buffers, telemetry switches, event spans |
| `Timeouts` | `DefaultPipelineTimeout` (60 min), `DefaultStepTimeout` (10 min), `DefaultToolTimeout` (opt-in) | Default limits; a step can override its own |
| `Conversation` | `MaxTokens`, `UseSlidingWindow`, `SlidingWindowMaxTokens`, `KeepFirstNMessages`, `UseBookmarks`, `ToolResultRetention` (`Discard`, `Summarize`, `Full`) | History size and trimming; what a turn keeps of its tool calls |
| `CircuitBreaker` | `FailureThreshold` (5), `OpenDurationSeconds` (60) | Default per LLM provider; a provider can override |
| `Storage` | `Context:Type` (`memory`, `file`), `Conversation:Type` (`memory`, `file`, `yaml`), and a `Directory` for each | Where suspended runs and conversations live |
| `LlmProviders` | `Providers`, `Profiles`, `DefaultProfile`, `FallbackProviders`, `ProfileDefaults` | Provider and profile matrix |

`AITaskAgentOptions` and `PipelineOptions` are read at startup; change values through configuration sources. `RateLimit` is
bound but not acted on by the framework.

→ details: [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md), [Installation](https://github.com/jlrozano/AITaskAgent/blob/master/docs/getting-started/installation.md#configuration-appsettingsjson)

---

## Providers

Each provider is an `ILlmService`, selected by the `ServiceType` of a configured provider.

| `ServiceType` | Class (project) | Notes |
|---------------|-----------------|-------|
| `openai` | `OpenAILlmService` (`OpenAILLmService`) | Chat Completions over plain HTTP; works with any OpenAI-compatible endpoint. `BaseUrl` defaults to OpenAI: set it for third parties. Lists models |
| `openai-responses` | `OpenAIResponsesLlmService` | OpenAI Responses API |
| `openrouter` | `OpenRouterLlmService` | `BaseUrl` required; the listing returns context windows and prices |
| `azure-openai` / `azure-openai-responses` | `AzureOpenAILlmService` / `AzureOpenAIResponsesLlmService` | Azure; `ApiVersion` required for the first, optional for the second |
| `ollama` | `OllamaLlmService` (`OllamaLlmService`) | Local Ollama server; lists models. A prompt that does not fit the context window fails with `OllamaContextTooSmallException` instead of an empty answer |
| `gemini` | `GeminiLlmService` (`GeminiLlmService`) | Google.GenAI; thinking configuration, context caching, Files API, search grounding |
| `claude-code` | `ClaudeCodeLlmService` (`ClaudeCodeLlmService`) | Runs the Claude Code CLI as the model; tool modes `Native`, `Tags`, `InProcess`; streaming and usage reporting |
| `copilot-cli` | `CopilotCliLlmService` (`CopilotCliLlmService`) | Runs the GitHub Copilot CLI as the model (`copilot -p`); `BaseUrl` is the absolute path of the native executable (required); register with `AddCopilotCliLlmService()` |

**Gemini context caching** stores a large block (at least 1024 tokens) on Google's side for later turns at a lower input
price. `GeminiCacheManager` creates, reads, updates and lists caches; a conversation uses one through its
`Gemini.CachedContentName` metadata key. It is a paid Gemini API feature.

**`claude-code`** is a local process, not an HTTP endpoint: `BaseUrl` is the path of the executable (optional; otherwise `claude`
is looked up in PATH) and the model listing is the fixed aliases `haiku`, `opus`, `sonnet`. It inherits the host's permissions and environment; read its README before using it
in a server.

Its `Inference.Options` also set: `SessionMode: Conversation` (one Claude Code session per conversation, resumed sending only
the new messages), `OnMaxTurns: ResumeForAnswer` (one resume that asks for the answer when `MaxTurns` cuts the call),
`Isolation` (`Auto`, `Safe`, `Restricted`, `None`) with `AllowedCommands`, `WritableDirs` and `DenyReadPaths`, `PromptCache`,
`Attachments`, and a concurrency gate shared per executable (`MaxConcurrentRequests`) that stops on subscription quota
(`QuotaStopUtilization`, `QuotaCooldownSeconds`). From code: `ClaudeCodeHooks` are C# callbacks that deny, rewrite or mask Claude
Code's own tool calls; an `IClaudeCodeActivityObserver` sees each of those calls live (`ClaudeCodeWriteRecorder` lists the files
it wrote); `service.Meter.Snapshot()` returns calls, turns, tokens, list cost and quota utilization; `ClaudeCodeSessions.Forget`
deletes a finished conversation's session; `ToolMcpServer` serves framework `ITool`s to Claude Code as a stdio MCP server.

→ details: [GeminiLlmService README](https://github.com/jlrozano/AITaskAgent/blob/master/GeminiLlmService/README.md), [ClaudeCodeLlmService README](https://github.com/jlrozano/AITaskAgent/blob/master/ClaudeCodeLlmService/README.md),
[OpenAILLmService README](https://github.com/jlrozano/AITaskAgent/blob/master/OpenAILLmService/README.md), [OllamaLlmService README](https://github.com/jlrozano/AITaskAgent/blob/master/OllamaLlmService/README.md), [Attachments](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/attachments.md),
[Configuration, service declarations](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md#what-each-service-declares)

---

## Utilities

- **FileTools** (`AddFileTools()`): `ViewFileTool`, `ViewFileOutlineTool`, `ViewCodeItemTool` (C# outline through Roslyn),
  `ListDirTool`, `FindByNameTool`, `GrepSearchTool`, `WriteToFileTool`, `ReplaceFileContentTool`,
  `MultiReplaceFileContentTool`. Restricted to configured directories; they report progress as `StepProgressEvent`.
  Roots come from `AddFileTools(root, extraDirs...)`, a `FileToolsOptions` delegate or the `AITaskAgent:FileTools` section
  (`RootDirectory`, `AdditionalAllowedDirectories`). Each file is decoded by its BOM, else as UTF-8 when valid, else with
  `FileToolsConfiguration.DefaultEncoding` (Latin-1), and edits write it back in the same encoding (`TextFileEncoding`).
  → details: [FileTools guide](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/file-tools.md), [FileToolsTestApp](https://github.com/jlrozano/AITaskAgent/blob/master/Samples/FileToolsTestApp/README.md)
- **McpIntegration** (`AddMcpToolProvider(...)`): connects to Model Context Protocol servers over stdio, HTTP or SSE and wraps
  each remote tool in `McpToolWrapper` (an `ITool`). `McpServerConfig.TimeoutSeconds` (30 by default) bounds each call.
  → details: [MCP guide](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/mcp.md), [MCP walkthrough](https://github.com/jlrozano/AITaskAgent/blob/master/Samples/McpIntegrationDemo/README_MCP_Walkthrough.md), [McpIntegration source](https://github.com/jlrozano/AITaskAgent/tree/master/McpIntegration)
- **NuGet loader** (`AITaskAgent.NugetLoader`): see [Plugins loaded from NuGet](#plugins-loaded-from-nuget).
- **Web/chat** (`Web/chat`): a reusable React 19 chat that consumes `chat-protocol/1` over SSE (contract:
  `Web/chat/schema/chat-protocol.schema.json`). It provides `ChatClient` (send, cancel, resume with `Last-Event-ID`), a
  reducer and `useChat` hook (text, thinking, tool calls, attachments, proposals, questions, errors, usage), `ChatView` and
  `MessageList` with replaceable renderers and labels, and a `HostAdapter` that the host application supplies. The package
  `@jlrozano/aitaskagent-chat` is MIT-licensed and published to npm; the `0.1.0-preview.1` prerelease is under the `next` dist-tag:
  `npm install @jlrozano/aitaskagent-chat@next`.
  → details: [Web/chat README](https://github.com/jlrozano/AITaskAgent/blob/master/Web/chat/README.md)
- **Web/llm-config** (`Web/llm-config`): a reusable React 19 editor of the LLM configuration (providers, profiles, defaults,
  templates) that consumes `llm-config-protocol/2` over HTTP; `AITaskAgent.Extensions.Llm.AspNetCore` serves it
  (`MapLlmConfigEndpoints`). The package `@jlrozano/aitaskagent-llm-config` is MIT-licensed and published to npm like `Web/chat`:
  `npm install @jlrozano/aitaskagent-llm-config@next`.
  → details: [Web/llm-config README](https://github.com/jlrozano/AITaskAgent/blob/master/Web/llm-config/README.md)

---

## Resilience

| Mechanism | Scope | Behaviour |
|-----------|-------|-----------|
| `RetryMiddleware` | Every step | Up to `MaxRetries` attempts in total, the first included (3 on `StepBase`). Retries results without an exception (invalid output, failed validation) and feeds the error back. Exceptions are fatal. A 100 ms pause between attempts by default (`MillisecondsBetweenRetries` on `IStep`, overridable) |
| `TimeoutMiddleware` | Every step | `step.Timeout`, else `DefaultStepTimeout`. Global across retries. Expiry yields an error result and a `StepTimeoutEvent` |
| Provider fallback | LLM steps | A `LlmProviderException` moves the step to the next `Fallbacks` entry of its profile, or to `FallbackProviders`. The attempt counter resets and the conversation is rewound. Other failures do not switch |
| `CircuitBreaker` | Each LLM provider | Opens after `FailureThreshold` (5) consecutive failures for `OpenDurationSeconds` (60). While open, calls fail at once and the fallback chain takes over. 4xx other than 408/429 do not count |
| `RateLimiter` | Application code | Token bucket (`WaitAsync`, `TryAcquire`). Not registered by `AddAITaskAgent()`; only `GeminiLlmService` accepts one, as an optional constructor argument |
| `RetryPolicy` | OpenAI-compatible, Ollama and Gemini services | Transport-level retries for retriable failures inside the provider |
| Tool timeout | `LlmTool` | `DefaultToolTimeout`, opt-in; expiry returns a `TimeoutException` to the model |

→ details: [Resilience](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/resilience.md), [Middlewares](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/middlewares.md)

---

## Samples

Runnable projects under `Samples/`. Test projects are not listed.

| Sample | Demonstrates |
|--------|--------------|
| `AdvancedLlmPipeline` | LLM pipeline on the configuration model, with tools, conversation context and storage |
| `ExamplePlugin` | Smallest folder plugin: one step and an `IExtension` |
| `FileToolsTestApp` | Interactive console agent working on files inside authorised directories |
| `GeminiTestApp` | Console demo of the Gemini provider through the configuration model |
| `KitsDemo` | Showcase of the framework in the browser: a principal agent coordinating background sub-agents, plans with a live graph, slash commands and skills, and the two React kits (chat and LLM configuration). Its Agents tab runs without a model in simulated mode |
| `McpIntegrationDemo` | Consuming MCP servers as tools, with a written walkthrough |
| `OddAgent` (+ `.Host`, `.Cli`, `.Sim`, `.FakeTool`) | Conversational agent over a repository with per-model roles, permissions, suspended runs and cost caps. Host: minimal HTTP API with SSE; CLI: same services in process; Sim: a file bridge stands in for the model (requests written to files, responses read back) |
| `PipelineVisualizer` | Browser view of a run: Serilog events over SSE, plus a context-snapshot middleware |
| `SimpleChatDemo` | Four providers, vendor options and a fallback chain |
| `TextToTemplateDemo` | Runs offline: a code step produces text, a template step embeds it in a prompt via the production template path |
| `YamlPipelineDemo` | Three-step YAML document pipeline with schemas; LLM reasoning observed through `IEventChannel` |
| `WorkflowDesigner.Core` | Core of a visual designer for YAML v2 workflows: engine, packages, plugin wiring |
| `WorkflowDesigner.Cli` | Validates and runs workflow packages and YAML files from the console |
| `WorkflowDesignerWeb` | Web backend and React SPA of the visual workflow designer |

→ details: [KitsDemo](https://github.com/jlrozano/AITaskAgent/blob/master/Samples/KitsDemo/README.md), [YamlPipelineDemo](https://github.com/jlrozano/AITaskAgent/blob/master/Samples/YamlPipelineDemo/README.md), [WorkflowDesignerWeb](https://github.com/jlrozano/AITaskAgent/blob/master/Samples/WorkflowDesignerWeb/README.md),
[OddAgent.Host](https://github.com/jlrozano/AITaskAgent/blob/master/Samples/OddAgent.Host/README.md)

---

## Quick start

Requires the .NET 10 SDK. The framework ships as NuGet packages named `AITaskAgent.*` (preview versions for now, hence
`--prerelease`):

```bash
dotnet add package AITaskAgent.Extensions.Llm --prerelease      # brings AITaskAgent.Core and AITaskAgent.Abstractions
dotnet add package AITaskAgent.Extensions.Llm.OpenAI --prerelease
```

See [Installation](https://github.com/jlrozano/AITaskAgent/blob/master/docs/getting-started/installation.md) for the package of each project.

<!-- snippet: with stubs -->
<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Microsoft.Extensions.DependencyInjection;

// services must already hold IConfiguration and logging (the generic host registers both;
// on a bare ServiceCollection, call services.AddLogging() and register an IConfiguration).
// Use AddAITaskAgentCore() / UseAITaskAgentCore() when no step calls an LLM.
services.AddAITaskAgent();
var provider = services.BuildServiceProvider();
provider.UseAITaskAgent();

var pipeline = provider.GetRequiredService<IPipeline>();

var upper = new DelegatedStep<StepResult<string>, StepResult<string>>(
    "Upper",
    (self, input, context, attempt, lastResult) =>
        Task.FromResult(new StepResult<string>(self, input.Value!.ToUpperInvariant())));

var result = await pipeline.ExecuteAsync(
    name: "Greeting",
    steps: [upper],
    input: new StepResult<string>(new EmptyStep("Seed"), "hello"));

Console.WriteLine(result.Value);   // HELLO

// Parallel branches: each gets its own conversation and step path
var fetchAll = new ParallelStep("FetchAll", new FetchUsersStep(), new FetchOrdersStep());   // your own steps
```

An LLM step needs a profile from configuration (see [LLM steps, profiles and providers](#llm-steps-profiles-and-providers)):

<!-- snippet: with weather-tool -->
<!-- snippet: context
using Microsoft.Extensions.Options;

IServiceProvider provider = null!;
IPipeline pipeline = null!;
-->
```csharp
// also: using AITaskAgent.LLM.Configuration; using AITaskAgent.LLM.Results; using AITaskAgent.LLM.Steps; using Microsoft.Extensions.Options;
var env = provider.GetRequiredService<IOptions<LlmEnvironment>>().Value;
var analyse = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>(
    name: "AnalyseText",
    agent: env.GetAgent("default"),
    prompt: "Analyse the sentiment of: I love this framework.",   // the user message; the step input is not sent
    systemPrompt: "You are an analyst.")
{
    Tools = [new WeatherTool()],
    MaxToolIterations = 5
};
var llmResult = await pipeline.ExecuteAsync("Sentiment", [analyse], "start");
```

For YAML pipelines see [Declarative pipelines](#declarative-pipelines-yaml). Next: [Starting a new project](https://github.com/jlrozano/AITaskAgent/blob/master/docs/getting-started/new-project.md)
and the [Quick start guide](https://github.com/jlrozano/AITaskAgent/blob/master/docs/getting-started/quick-start.md).

---

## Documentation map

| Folder | Contents |
|--------|----------|
| [`docs/getting-started/`](https://github.com/jlrozano/AITaskAgent/tree/master/docs/getting-started) | Installation, new project, quick start, architecture overview |
| [`docs/guides/`](https://github.com/jlrozano/AITaskAgent/tree/master/docs/guides) | One guide per feature: steps, hooks and validators, LLM, tag handlers, attachments, YAML, human-in-the-loop, open-weight models, tools, commands and skills, agent coordinator, FileTools, MCP, conversation, middlewares, events, OpenTelemetry, resilience, routing, configuration |
| [`docs/extensibility/`](https://github.com/jlrozano/AITaskAgent/tree/master/docs/extensibility) | Custom steps, extensions, plugins, tools, middlewares, events, LLM providers |
| [`docs/api-reference/`](https://github.com/jlrozano/AITaskAgent/tree/master/docs/api-reference) | Namespace reference: interfaces, core, LLM, observability, extensions |
| [`docs/examples/`](https://github.com/jlrozano/AITaskAgent/tree/master/docs/examples) | Basic pipelines, LLM with tools, custom middleware |
| [`docs/ARCHITECTURE-v2.md`](https://github.com/jlrozano/AITaskAgent/blob/master/docs/ARCHITECTURE-v2.md) | Projects, dependency direction, v1-to-v2 migration |
| [`docs/designer/`](https://github.com/jlrozano/AITaskAgent/tree/master/docs/designer) | Design contract of the workflow designer sample (cited by code comments as «architecture §N») |

---

## Requirements, dependencies and license

**Requirements**

- .NET 10.0 (`net10.0`); C# 14 (`LangVersion` 14 in the core projects)
- Native V8 for `ScriptStep` on the target platform (`win-x64`, `linux-x64`)
- The `claude-code` provider needs the Claude Code CLI installed and authenticated
- The `copilot-cli` provider needs the GitHub Copilot CLI installed and authenticated

**Dependencies**

| Package | Version | Used by | Purpose |
|---------|---------|---------|---------|
| Microsoft.Extensions.Logging.Abstractions, DependencyInjection.Abstractions, Options, Http | 10.0.0 (Logging and DependencyInjection abstractions resolve to 11.0.1 in `McpIntegration`, through ModelContextProtocol.Core 2.5.0) | Most projects | Logging, DI, options, HTTP client factory |
| Newtonsoft.Json | 13.0.4 | Abstractions, Core, Llm, Yaml, Worker, `FileTools`, `McpIntegration` | Tolerant JSON for LLM output and results |
| NJsonSchema | 11.6.1 | Abstractions, Core, Llm, Yaml | JSON Schema for tools and for run-time validation of YAML step inputs and outputs |
| YamlDotNet | 18.1.2 | Core, Llm, Yaml | Declarative pipelines and the template engine |
| Microsoft.ClearScript.V8 | 7.5.0 | `AITaskAgent.Extensions.Script.Worker` | JavaScript engine for `ScriptStep` |
| Microsoft.CodeAnalysis.CSharp | 5.0.0 | `AITaskAgent.Extensions.CSharp`, `FileTools` | Roslyn for `CSharpStep` and the C# outline; not referenced by the engine |
| NuGet.Protocol, Packaging, Frameworks, Versioning | 7.3.1 | `AITaskAgent.NugetLoader` | Package resolution |
| Google.GenAI | 0.10.0 | `GeminiLlmService` | Gemini API |
| ModelContextProtocol.Core | 2.5.0 | `McpIntegration` | MCP client |

The OpenAI-compatible provider talks HTTP directly, without a vendor SDK, which lets it work against any compatible endpoint
and pass vendor parameters straight through. The framework does not reference OpenTelemetry packages (the event bridge uses only
`System.Diagnostics`); exporters are added by the application.

**License**: [MIT](https://github.com/jlrozano/AITaskAgent/blob/master/LICENSE) © 2026 Juan Luis Rozano Alba. Built with Claude (Anthropic).
