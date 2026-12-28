# Agent coordinator: a principal LLM step with background sub-agents

`AITaskAgent.Extensions.Agents` adds one step, `AgentCoordinatorStep`. It wraps a **principal** LLM step
and a catalog of **sub-agents** (also LLM steps). The principal launches sub-agents as background
workers inside a single pipeline run; each launch returns at once, the principal ends its turn, and
the coordinator wakes it again as the workers finish. While they work, the user can post messages to
the principal, and a sub-agent can stop to ask a question, either to the user or to the principal. The principal
can ask the user too: its turn ends, the flow waits, and the next user message is the answer.

The coordinator also reads what the user writes before the principal does: a `/name` is a command, which runs aside and
answers the user, or a skill, which enters the principal's next turn (see [What the user types](#what-the-user-types-commands-skills-and-agents)).
With agent creation on, an agent creator joins the catalog and the principal can launch agents created during the
conversation or kept in a library (see [Agents beyond the catalog](#agents-beyond-the-catalog)).

The namespace is `AITaskAgent.Agents` (events in `AITaskAgent.Agents.Events`).

## A minimal example

A principal and two agents. The principal's prompt tells it to launch the agents it needs, end its
turn, and read their results when it is told they finished.

<!-- snippet: context
IServiceCollection services = null!;
IServiceProvider provider = null!;
IEventChannel eventChannel = null!;
-->
```csharp
using AITaskAgent.Agents;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Observability;
using Microsoft.Extensions.DependencyInjection;

// From the host: services (IServiceCollection, before it is built), provider (the IServiceProvider built from it)
// and eventChannel (IEventChannel).
services.AddAgentCoordination();            // optional: AgentFlowRegistry for the host (see "Host integration")

IPipeline pipeline = provider.GetRequiredService<IPipeline>();
// An agent of the configuration (ILlmAgentResolver), as in the LLM steps guide
LlmAgent agent = provider.GetRequiredService<ILlmAgentResolver>().GetAgent("default");

// Prompts must render the input: the coordinator hands every task and every notice over as the step input.
TemplateLlmStep<StepResult<string>, LlmStringStepResult> LlmStep(string name, string system) =>
    new(name, agent, promptTemplateString: "{{ input }}", systemTemplateString: system);

var principal = LlmStep("Principal",
    "You coordinate two agents. Launch the ones the request needs, then end your turn. " +
    "When you are told they finished, read their results with read_agent_results and answer the user.");

var coordinator = new AgentCoordinatorStep(
    "Coordinator",
    principal,
    [
        new AgentCatalogEntry("researcher", "Finds and summarises sources on a topic.", LlmStep("Researcher", "You research topics.")),
        new AgentCatalogEntry("writer", "Drafts text from notes it is given.", LlmStep("Writer", "You write drafts."))
    ],
    new AgentCoordinatorOptions { WakePolicy = AgentWakePolicy.AllCompleted });

var context = new LlmPipelineContext(eventChannel, provider);   // an LlmPipelineContext is required
var result = await pipeline.ExecuteAsync(
    "flow", [coordinator], new StepResult<string>(new EmptyStep(), "Compare topic A and topic B"), context,
    pipelineTimeout: TimeSpan.FromMinutes(30));   // the run's timeout bounds the flow; the step has none of its own

// result.Value is the principal's last answer
```

The constructor takes `(string name, BaseLlmStep principal, IEnumerable<AgentCatalogEntry> agents,
AgentCoordinatorOptions? options = null)`. An `AgentCatalogEntry` is `(name, description, step)`; the
description is what the principal's model reads as the description of the launch tool. It throws
`ArgumentException` for an empty catalog (the agent creator counts: with `Creation.CreatorAgent` set, the host's list may
be empty), two agents whose tool names collide (compared ignoring case), the
principal listed as an agent, or a principal that already belongs to another coordinator. An agent step
may be shared between coordinators; a principal may not. Each numeric limit in the options must be at least 1, and
`UserQuestionTimeout` and `IdleTimeout`, when set, must be positive. The constructor also sets the step's `Timeout` to
`Timeout.InfiniteTimeSpan` (see [Timeouts](#requirements-and-limitations)).

Run the coordinator through `IPipeline.ExecuteAsync`. Called directly, it returns an error result,
because it runs the principal and the workers through the pipeline runtime.

## Agent files and catalogs

An agent can be a file instead of code. An agent file is Markdown: a YAML frontmatter with the agent's settings, and the
body is its system prompt.

```markdown
---
name: writer
description: "Writes a text from the notes and the brief it is given."
mode: subagent
profile: fast
tools: [web_fetch]
skills: [redaccion-concisa]
inference: { Temperature: 0.3 }
---
You are a writing agent working for a coordinator. ...
```

| Field | Required | Meaning |
|---|---|---|
| `name` | yes | Lowercase letters, digits and single hyphens (the `/` name rule). Unique in the folder, ignoring case |
| `description` | yes | What the agent does. The principal reads it to choose the agent |
| body | yes | The system prompt (`LlmAgent.SystemPrompt`) |
| `mode` | no | `subagent` (the default): launched by a principal. `primary`: a principal only, never launched. `all`: either |
| `profile` | no | A profile of the LLM configuration (see [Profiles and agents](configuration.md#profiles-and-agents)) |
| `provider` and `model` | no | Fixes the model instead of a profile. Both or neither; never together with `profile` |
| `inference` | no | A partial map of inference settings, over the profile's, key by key |
| `tools`, `skills` | no | A list of names, or one name; the host resolves them |
| `prompt` | no | Template of the user message: inline text, or the name of a `.md` file beside the agent file |
| `user-invocable` | no | `true` (the default) or `false`: whether the user can launch it with `/name task` and it appears in the `/` menu |
| `disable-model-invocation` | no | `true` or `false` (the default): `true` keeps the principal from launching it (see [Who can launch an agent](#who-can-launch-an-agent)) |
| `created-at` | no | Written by `FileAgentLibrary` |

The two flags take the names of the fields of a Claude Code skill (Claude Code's own agent files, `.claude/agents`, have
neither); a value other than `true` or `false` (any case) throws `AgentFormatException`. Writing an agent file
(`AgentSpecification.ToMarkdown`, what `FileAgentLibrary` stores) adds them only when they differ from the default.

Unknown fields are ignored. Without `profile`, `provider` and `model`, the agent takes the catalog's default profile
(`AgentResolution.DefaultProfile`), else the environment's default. A `.md` file that does not open with a frontmatter is
not an agent, so prompt files can sit beside the agents.

**Reading.** `AgentCatalog.LoadDirectory(directory)` reads each `*.md` of the folder (not its subfolders) that opens with a
frontmatter, in file-name order. A file that does not follow the format throws `AgentFormatException`, which names it. A
`prompt` that names a `.md` file is read from the folder of the agent file. `AgentSpecification.ParseMarkdown` and
`TryParseMarkdown` read one file.

`services.AddAgentsFromDirectory(directory, configure)` registers the `AgentCatalog` of a folder as a singleton, read the
first time it is resolved. `configure` returns the catalog changed, typically with its common tools and skills:

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using AITaskAgent.Agents;

// services: the host's IServiceCollection
services.AddAgentsFromDirectory("agents", catalog => catalog.WithCommon(tools: ["get_current_time"]));
```

`AgentCatalog` (a constructor over `IEnumerable<AgentSpecification>`, names unique):

- `Find(name)`, and `Agents` in order.
- `Without(names)`: the same catalog without some agents, for instance a creator that the host runs itself (see below).
- `WithCommon(tools, skills)`: `CommonTools` and `CommonSkills`, by name. Every sub-agent gets them besides its own; the principal does not.
- `ToAgent(name, resolution, withCommon)` builds the `LlmAgent` of one agent.
- `AgentCatalog.Problems(agent, resolution)` (static) lists what does not resolve: a profile or provider that is not configured, a tool or skill that is not registered, or a tool the coordinator reserves.

`AgentResolution` turns the names into objects: `Environment` (the `LlmEnvironment` that `profile` and `provider`/`model`
refer to), `DefaultProfile`, `ProfileFor` (the host's choice of profile for an agent, over what it names: a test, a
simulated mode), and `Tools` and `Skills` (lookups by name). `AgentResolution.FromServices(services, defaultProfile)` takes
them from the host's services: the environment (`IOptionsMonitor<LlmEnvironment>`), the tools (`ITool`, `ITools`,
`ToolAlias`) and the skills (`ISkillRegistry`). The profile of an agent is the first of: `ProfileFor`, its `profile`, its
`provider` and `model`, `DefaultProfile`, and the environment's default.

**Building the coordinator.** `AgentCoordinatorStep.FromCatalog(name, catalog, principal, resolution, options, configure)`
takes the principal by name; it must have mode `primary` or `all`. Every other agent with mode `subagent` or `all` is a
sub-agent. Each one runs on a `VerbatimInputLlmStep` named as the agent. `configure` runs for every step, the principal's
included, with its `AgentSpecification` (timeouts, hooks, the step's own system prompt). The catalog's common tools and
skills join `Options.SharedTools` and `Options.SharedSkills`. An agent that does not resolve throws
`InvalidOperationException`, with everything that is missing.

<!-- snippet: context
IServiceProvider provider = null!;
-->
```csharp
using AITaskAgent.Agents;
using Microsoft.Extensions.DependencyInjection;

// provider: the host's IServiceProvider
var catalog = provider.GetRequiredService<AgentCatalog>().Without(["creator"]);
var coordinator = AgentCoordinatorStep.FromCatalog(
    "Coordinator", catalog, "principal", AgentResolution.FromServices(provider),
    new AgentCoordinatorOptions { WakePolicy = AgentWakePolicy.AllCompleted },
    (agent, step) => step.Timeout = TimeSpan.FromMinutes(10));
```

The agent creator can come from the same folder: `AgentCreationOptions.CreatorAgent` is an `LlmAgent`, and
`catalog.ToAgent("creator", resolution)` builds it (the demo builds it with `AgentCatalog.Build` on the catalog's
`creator` specification). `Samples/KitsDemo/Agents/Prompts/catalog` has five
examples.

### Who can launch an agent

`mode` says what an agent can be in a coordinator (its principal, a sub-agent, or either); `user-invocable` and
`disable-model-invocation` say who may launch it once it is a sub-agent. A `primary` agent is never launched, so the flags
do not apply to it. They are independent:

- `user-invocable: false`: the agent leaves the `/` menu and `/help`, and `/name task` is refused with
  `command.notUserInvocable` (see [What the user types](#what-the-user-types-commands-skills-and-agents)). Its entry stays
  in the `/` space with `UserInvocable` false, so the name is still taken. The principal still launches it.
- `disable-model-invocation: true`: the principal gets no `agent_<name>` tool for it, `list_agents` leaves it out (of the
  catalog and of the created agents), and `launch_agent` answers `Error: the agent '{name}' cannot be launched by you
  (disable-model-invocation: true); only the user can launch it, with /{name}.` (the last clause only when the agent is
  user-invocable). `run_plan` refuses a plan that names it, with the same reason, and starts nothing. The user still
  launches it with `/name task`.

Together they give four cases:

| `user-invocable` | `disable-model-invocation` | Who launches it |
|------------------|----------------------------|-----------------|
| `true` (default) | `false` (default) | The user (`/name task`) and the principal |
| `false` | `false` | Only the principal, alone or as a step of `run_plan`: an agent for internal use |
| `true` | `true` | Only the user |
| `false` | `true` | Nobody: the principal and `run_plan` refuse it and so does `/name`. Allowed, but almost always a mistake, so a host UI should warn |

`FromCatalog` copies the flags from the agent files; a catalog built in code sets `AgentCatalogEntry.UserInvocable` and
`DisableModelInvocation` (`init`); an agent of the conversation or of the library takes them from its
`AgentSpecification`. `define_agent` does not set them, so a created agent has the defaults.

## How a flow runs

1. **Activation 1.** The principal runs with the step's input on the run's conversation.
2. **Launch tools return at once.** Each catalog agent is a tool of the principal. Calling it starts a worker in
   the background and answers with a JSON object holding the `processId` (`p-1`, `p-2`, ...). The principal may
   launch several and then ends its turn.
3. **Workers.** Each process runs its agent's step on a branch clone of the coordinator's context, with a conversation
   of its own that the coordinator keeps across the process's activations. Every activation goes through the
   pipeline runtime, so middlewares apply, under its own step path.
4. **Completion notice, by reference.** When a worker finishes (completed, failed, or cancelled without the
   principal asking for it), the coordinator wakes the principal with an input that names the process, its agent,
   its status and its task, and tells it to read the result with `read_agent_results`. By default the result
   itself does not enter the principal's conversation (`AgentResultDelivery.Reference`). With
   `AgentResultDelivery.Inline` the result, or the error, travels in the message. If the principal already read that
   result with `read_agent_results` after the process ended (it finished while the principal was busy), the notice
   still comes and says so, so that the principal does not answer the same result twice.
5. **Reading results.** `read_agent_results` takes process ids and returns, per process, its task, status and
   `result` or `error`, and `messagesSent` with the messages the principal sent it afterwards with
   `send_agent_message`, when there are any. Results stay readable for the whole flow, so the principal can read one
   again.
6. **Re-activations.** The principal is activated again with one input that carries everything pending, in this
   order: user messages, the notice of a question of its own that timed out, finished processes, questions from
   agents addressed to the coordinator.
7. **The end.** When a principal turn ends and nothing is running or queued, nobody waits for an answer (no process,
   and the principal has no question to the user open) and nothing is pending for the principal, the principal's last
   result is the step's result. If the principal fails, the step returns that error result and every worker is
   cancelled.

The coordinator is not a `LoopStep` and does not use `NextSteps`. It waits asynchronously on its own state; there
is no polling and no dedicated thread. While the principal has a question to the user open, that wait is all there
is: the flow does not end, even with no process running, queued or waiting, and nothing is suspended, unless
`IdleTimeout` is set and the coordinator closes the flow at rest (see
[Rest, saved state and resuming](#rest-saved-state-and-resuming)). When the step
ends, for any reason, it cancels every worker and awaits it: no worker outlives the step.

## Tools

Added by the `AgentCoordinatorStep` constructor to the `Tools` of the steps. Tools you assign to those steps
afterwards replace them. A tool of your own with the same name as one of these makes the constructor throw.

**Principal** (names in `AgentToolNames`):

| Tool | What it does |
|---|---|
| `agent_<name>` (one per catalog agent but those with `disable-model-invocation: true`, from `AgentToolNames.ForAgent`) | Launches the agent in the background; arguments `task` and, optionally, `inputs` (see [Handing results on](#handing-results-on-inputs-and-present_result)); returns a `processId` at once. Its description names the agent's own tools and skills |
| `read_agent_results` | Reads the result, error or current state of one or several processes, also finished ones of earlier flows of the conversation (see [Results across flows](#results-across-flows-the-result-store)) |
| `list_agents` | Lists the catalog (with each agent's own tools and skills; not the agents with `disable-model-invocation: true`), the shared ones under `everyAgentHas`, every process of the flow with its state, pending question and inputs, and under `earlierProcesses` the finished processes of earlier flows |
| `present_result` (`PresentResultTool`) | Publishes the result of a finished process as the principal's answer, verbatim, after an optional `intro`; ends the turn (see [Handing results on](#handing-results-on-inputs-and-present_result)) |
| `send_agent_message` | Sends a message to a process (see [Messages, re-activation and cancelling](#messages-to-a-running-agent-re-activation-and-cancelling)) |
| `cancel_agent` | Stops a process of the flow that the principal launched, by `processId` or by `agent` name (when that agent has a single live process), with an optional `reason`; the principal is not woken when it stops. A process of the user is refused (the error tells it the user stops it with `/cancel`). See [Messages, re-activation and cancelling](#messages-to-a-running-agent-re-activation-and-cancelling) |
| `answer_agent_question` | Answers a question a process addressed to the coordinator |
| `ask_user` (`CoordinatorAskUserTool`) | Asks the user; arguments `question` and, optionally, `options`; ends the principal's turn (see [Questions from the principal](#questions-from-the-principal)) |
| `run_plan` (`RunPlanTool`) | Runs a plan of agent steps in sequence and in parallel, or a workflow of `WorkflowsDirectory` by name, as one process (`p-N`) whose steps are processes `p-N.M`; it may first ask the user to confirm it (see [Plans and workflows](#plans-and-workflows)) |
| `launch_agent` (`LaunchNamedAgentTool`, only with `Options.Creation`) | Launches an agent by name (`agent`, `task`, optional `inputs`): of the conversation, of the library, or of the catalog; returns a `processId` at once, as `agent_<name>` |

`ask_user` and `present_result` are added only to a principal whose step returns plain text (`IStepResult<string>`), for
the reason given below for the agents (both end the turn with the tool's text as the answer). A principal with a typed
output gets neither: it cannot ask the user this way nor present a result verbatim.

`ForAgent` builds the launch tool name as `agent_` plus the agent name, trimmed and in lower case, with every character
that is not an ASCII letter, an ASCII digit or `_` replaced by `_`, cut to 64 characters.

**Each sub-agent:**

| Tool | What it does |
|---|---|
| Its own tools | Each one is wrapped in `AgentInboxToolDecorator`, which appends messages sent to the process to the tool result |
| `Options.SharedTools` | Added to every sub-agent (catalog, conversation, library) that has no tool of that name, wrapped the same way; never to the principal nor to the agent creator. `Options.SharedSkills` go the same way, as auto skills |
| `ask_user` | Asks the user; arguments `question` and, optionally, `options`; ends the agent's turn (see [Questions from sub-agents](#questions-from-sub-agents)) |
| `ask_coordinator` | Asks the principal; argument `question`; ends the agent's turn. A process of the user (the creator run by `/create-agent`, `AgentProcessInfo.CommandId` set) gets an error text instead: it asks the user. An agent the user launched with `/name task` is a process of the principal and can ask it |

**The agent creator** (only with `Options.Creation.CreatorAgent`) is an agent of the catalog like the others, and also has
`list_models` (what a new agent may have) and `define_agent` (validates and creates it); see
[Agents beyond the catalog](#agents-beyond-the-catalog).

The two question tools are offered only to agents whose step returns plain text (`IStepResult<string>`). An agent with a
typed output (for instance `LlmStepResult<T>`) cannot ask: the step parses its output before the coordinator can see
that the turn stopped on a question, so the question text would fail the parse.

The principal's `ask_user` and the agents' `ask_user` are two tools with one name, each added to a different step. So a
plain-text step cannot be the principal of one coordinator and an agent of another: the second constructor finds the
name taken and throws.

A launch tool refuses, with an error text the model can read, when the limits in the options are reached.
Tool arguments that do not parse also come back as an error text, not as an exception.

## Options

`AgentCoordinatorOptions` is an immutable record. Reaching a limit never fails the step.

| Property | Default | Effect |
|---|---|---|
| `MaxConcurrentAgents` | `4` | Most workers running at once. A launch beyond it is refused (also while re-activations are queued). A re-activation (an answer, a pending message, a message to a completed process) waits for a free slot, in arrival order, in state `Queued` |
| `MaxTotalAgents` | `20` | Most processes the principal launches in one flow; a launch beyond it is refused. The processes the user starts with a command do not count |
| `MaxPrincipalActivations` | `20` | Most activations of the principal in one flow, the first included. When reached: a warning is logged, the principal is no longer woken, what was pending for it is dropped, processes that wait for an answer or in the queue are cancelled, the running workers finish, and the principal's last result is returned |
| `WakePolicy` | `EachCompletion` | `EachCompletion`: every completion wakes the principal. `AllCompleted`: completions are held until no worker is running, then delivered together. User messages and questions to the coordinator always wake it |
| `ResultDelivery` | `Reference` | `Reference`: the notice names the process and the principal reads the result with `read_agent_results`. `Inline`: the result or the error is in the notice |
| `UserQuestionTimeout` | `null` | How long a question to the user may wait, whether a sub-agent or the principal asked it. `null` means no limit of its own; a value must be positive (zero or negative makes the constructor throw `ArgumentOutOfRangeException`) |
| `Creation` | `null` | Agents beyond the catalog (`AgentCreationOptions`, see [Agents beyond the catalog](#agents-beyond-the-catalog)). `null`: off; the principal has only its catalog, and only `/help` and `/cancel` are commands of the coordinator |
| `IdleTimeout` | `null` | How long the flow may stay at rest (only waiting for the user) before the coordinator closes it and ends the run suspended, with the state of the flow saved (see [Rest, saved state and resuming](#rest-saved-state-and-resuming)). `null`: the coordinator never closes by itself. A value must be positive, as for `UserQuestionTimeout` |
| `SharedTools` | empty | Tools every sub-agent gets besides its own (see [Tools](#tools)). Deduplicated by name, ignoring case; a `SuspendTool` or a reserved name makes the constructor throw |
| `SharedSkills` | empty | Skills every sub-agent gets besides its own, as auto skills (indexed in its system prompt and read with `load_skill`); a skill with `disable-model-invocation: true` is left out |
| `MaxInputCharacters` | `60000` | Most characters of results one launch may hand over with `inputs`. Beyond it the launch is refused with the size of each input; results are never cut. `null`: no limit |
| `ResultStore` | `null` | The `IAgentResultStore` of the conversation's processes; `null`: the one of the run's services. Used only when the run has a conversation key (see [Results across flows](#results-across-flows-the-result-store)) |
| `PromptsDirectory` | `null` | A folder of `.md` files that replace, file by file, the texts the coordinator sends to models (see [Prompt templates](#prompt-templates)) |
| `PlanConfirmation` | `MultiStep` | When `run_plan` asks the user to confirm a plan before it runs: `Never`, `MultiStep` (a plan of more than one agent step) or `Always`. A principal that cannot ask (a typed output) never asks (see [Plans and workflows](#plans-and-workflows)) |
| `WorkflowsDirectory` | `null` | A folder of YAML workflows (`*.yaml`, `*.yml`) the principal runs by name with `run_plan`; `null`: none |
| `DisabledCommands` | `null` | Commands the user may not call in this coordinator's flows, by name: built-in ones (`AgentCommandNames`) and the host's (`ICommandRegistry`). They leave the `/` menu and `/help`, and `/name` of one is refused with `command.notUserInvocable` instead of running. `null` or empty: every command is offered |

## Questions from sub-agents

An agent asks with `ask_user` or `ask_coordinator`. The tool records the question and ends the agent's turn,
so the worker does not block while it waits. Only one question per turn is accepted: a second call in the same
turn gets an error text. The agent is left in state `WaitingUser` or `WaitingCoordinator`, and an
`AgentQuestionEvent` is sent. The answer re-activates the same step on the same conversation, with the answer as
the next input message (or the process is queued if no slot is free).

**Options.** `ask_user` takes `question` and, optionally, `options`, with the rules of the principal's tool: an array
of 2 to 4 non-empty strings for a choice between discrete alternatives; left out, `null` or `[]`, the question is
open. Any other shape gets an error text, no question is recorded and the turn goes on. `ask_coordinator` takes only
`question`: its reader is a model, so the alternatives go in the text. The options travel with the question
(`AgentQuestionEvent.Options`, `AgentQuestionInfo.Options` in the snapshot, the saved state of a flow that keeps it)
and are an offer, not a constraint: the answer is free text and is not checked against them.

The turn's answer, which stays in the agent's conversation as its assistant message, is the question and what it
offered, so the agent knows what it proposed when the answer arrives. The `Options:` block is there only when the
question has options, in the form the principal's question uses:

```text
Question q-1a2b3c4d sent to the user: Which tone do you prefer?
Options:
- Formal
- Friendly
This turn ends here; the answer will arrive as the next message.
```

Ids involved:

| Id | Where it comes from |
|---|---|
| Flow id | The run's `PipelineContext.CorrelationId` |
| Process id | `p-1`, `p-2`, ... in launch order, per flow (per conversation with a result store, see [Results across flows](#results-across-flows-the-result-store)); the steps of a plan are `p-N.M` |
| Question id | `q-` plus 8 hex characters, new for each question |

**To the user.** The host answers with `AgentFlowRegistry.AnswerQuestion(flowId, processId, questionId, answer)`
or `AgentSession.AnswerQuestion(processId, questionId, answer)`. It returns `false`, and queues nothing, when the
session is closed, the principal no longer runs (activation limit, pending native suspension), the step's time limit
has expired and the flow is draining, or the process is not waiting for that question. The principal cannot answer a question addressed to the user: `answer_agent_question`
refuses it.

**To the coordinator.** The principal is woken with a `[Questions from agents]` section naming the process and the
question id, and answers with `answer_agent_question(processId, questionId, answer)`. A question the principal has
seen and not answered is offered again when nothing else can wake it (no worker running, no user answer pending);
the activation limit bounds the repetitions.

**Unanswered questions.**
- A question to the user waits as long as the flow is alive, unless `UserQuestionTimeout` is set. When
  it expires, the question is withdrawn, an `AgentQuestionTimedOutEvent` is sent, and the agent is re-activated with
  an input saying that no answer arrived and that it should continue with its best judgement or finish.
- `UserQuestionTimeout` applies to questions to the user only; a question to the coordinator has no timeout of its own.
- If the coordinator stops activating the principal, or the step ends, processes that are still waiting are
  cancelled with a `Cancelled` completion. A flow closed at rest (`IdleTimeout`) is the exception: its waiting
  processes are kept, with their questions, in the saved state.

## Questions from the principal

The principal asks the user with its own `ask_user(question, options?)`. `options` is an array of 2 to 4 non-empty
strings for a choice between discrete alternatives; left out, `null` or `[]`, the question is open. Any other shape,
or a missing `question`, gets an error text and the turn goes on. Only one question per activation is accepted: a
second call gets an error text.

**Asking ends the turn and suspends nothing.** The native suspension (`SuspendTool`, `RequestUserInput`) is not
involved. The tool records the question in the session, sends a `CoordinatorQuestionEvent` and ends the principal's
turn; the rest of that tool batch still runs. The turn's answer, which stays in the principal's conversation as its
assistant message, is the question itself:

```text
[Question q-1a2b3c4d asked to the user with ask_user; the answer arrives as a later user message]
Which format do you prefer?
Options:
- Report
- Summary
```

**The flow waits.** While the question is open the flow does not end, even with no process running, queued or
waiting: the coordinator waits on its state as it does for workers. The session keeps at most one open question of
the principal. A new one replaces it, and the replaced one gets no event of its own: the new
`CoordinatorQuestionEvent` stands for both.

**The next user message is the answer.** There is no answer API for this question: the first message accepted by
`PostUserMessage` while it is open closes it and wakes the principal with the usual `[User message]` section, with no
format of its own. `AnswerQuestion` and `answer_agent_question` are for the questions of processes and do not take it.
A `CoordinatorAnsweredEvent` carries the question id and the text of the message; it is sent when the principal is
re-activated with it.

Everything else wakes the principal as usual and leaves the question open: a finished process, a question from an
agent to the coordinator. The tool's description tells the model to keep managing the agents then, without taking the
question as answered and without asking it again. A question to the coordinator that the principal has seen is not
offered again while the principal's own question is open.

**Timeout.** With `UserQuestionTimeout` set, a question still open at the deadline is withdrawn and the principal is
re-activated with a `[Question to the user timed out]` section that names the question and tells it to continue with
its best judgement or finish with what it has. A `CoordinatorQuestionTimedOutEvent` is sent just before that
activation. Without `UserQuestionTimeout` the question waits as long as the flow is alive; the run's timeout or a
cancellation ends the flow as they always do. With `IdleTimeout`, a flow that only waits for that answer is closed at
rest with the question still open: the message that resumes it is its answer.

**Limits.**
- The answer is not correlated with the question: it is simply the next user message. A message accepted before the
  tool recorded the question is not its answer and leaves it open; the principal still receives that message as a
  `[User message]`, right after the turn that asked, and cannot tell it from an answer.
- The question is open from the moment the tool accepts it. If that turn then ends some other way (a retry of the
  step, an `OnToolLimit` hook that asks for a final answer after the cut), the question is still open, but the
  principal's conversation may not hold its text. Do not answer a `LoopCut` with a final-answer prompt on the principal.
- If the coordinator stops activating the principal (activation limit, a native suspension with sub-agents active),
  the open question is withdrawn without an event, and a closing event not yet sent is not sent.
- The principal needs a plain-text output to get the tool (see [Tools](#tools)).

## What the user types: commands, skills and agents

The coordinator reads every message the **user** writes before the principal sees it, with `SlashInput.TryParse` (see
[Commands and skills](commands-and-skills.md)):

- the step's input, only when it comes from outside the pipeline: the run's own input (a host builds it as
  `new StepResult<string>(new EmptyStep(), text)`, and the pipeline wraps a raw value the same way) or a `UserInput(text)`
  value, which marks a text as written by the user whatever step produced it;
- each `PostUserMessage`;
- the text, or the `UserInput`, a flow is resumed with.

Nothing else is read this way. What a step before the coordinator produced (a summarizer, a router: `[summarizer,
coordinator]`) is text for the principal even if it starts with `/delete-agent`, and so is what reaches the coordinator
from its agents (results, questions, messages, the completion notices). A host whose flow puts a step before the
coordinator and still wants the user's `/` read passes the user's text as `UserInput`.

| The user writes | What happens |
|---|---|
| Text that is not `/name ...` (including `/usr/bin` or `/Help`) | A user message, as always |
| `/name args` of a **command** | The command runs aside and answers the user; the principal is not woken and does not see it |
| `/name rest` of a **skill** | The skill enters the system prompt of the principal's next activation, only that one; `rest` is the user message (when empty, a line saying the user called the skill) |
| `/name task` of an **agent** | The agent is launched with `task` as a process of the flow, without the principal; its end wakes the principal (see below) |
| `/name ...` of a command, a skill or an agent the user may not call (`user-invocable: false`, a command's `UserInvocable` false, or `DisabledCommands`) | Refused: `CommandCompletedEvent` with `Status` `Failed`, code `command.notUserInvocable` and `Message` `/{name} is a {kind} you cannot call: it is not available from the / menu. Nothing ran.`; nothing runs and nothing reaches the principal |
| `/name` with a valid name that is none of them | A `SlashInputUnknownEvent` with the entries the user can call and the nearest name, if one is close; nothing reaches the principal |

The `/` space of a flow is, by precedence: the host's commands (`ICommandRegistry` of the run's services), the commands the
coordinator answers by itself (`AgentCommandNames`), the host's skills (`ISkillRegistry`) and the agents
(`SlashEntryKind.Agent`). A command of the host with a built-in name replaces the built-in one; a command hides a skill of
the same name, and a skill hides an agent: **commands > skills > agents**. The agent stays launchable by the principal
(`agent_<name>`, `launch_agent`); only its `/name` is taken. `AgentCoordinatorStep.GetSlashEntries(services)` lists that
whole `/` space, with the agents of the catalog (not the creator: `/create-agent` is its way in);
`AgentSession.GetSlashEntries()` also lists the agents of the conversation and of the library that can be launched now. Both sort by name, for a `/` menu; an agent's entry has its
description and the usage `/name <task>`.

Both lists, `/help` and the entries and suggestion of `command.unknown` hold only what the user can call. An entry the
user may not call (a skill or agent with `user-invocable: false`, a command whose `UserInvocable` is false, or a command
of `Options.DisabledCommands`) keeps its place in the precedence: it still hides a lower entry of the same name, and
`/name` of it is refused, not routed to that entry. An agent's entry carries in `Group` where it comes from
(`AgentCoordinatorStep.OriginGroup`: `catalog`, `conversation` or `library`), for a menu that groups agents.

**Agents.** `/name task` looks the agent up as `launch_agent` does (the catalog, the conversation, the library; the library
is read at that moment, so an agent another conversation kept there is found even if the session's copy is behind) and
launches it with `task`, verbatim, as its first message; `disable-model-invocation: true` does not stop it. It works for
the agents of the catalog and for created ones of either origin. The process is marked with the command
(`AgentProcessInfo.LaunchCommandId`) but is otherwise one of the
principal's: its end wakes the principal by the usual wake rules, the result goes to the result store, and the principal
reads, presents or integrates it as with the agents it launches. The principal gets a note in its next input saying that
the user launched that agent, as which process and with what task (template `note-agent-launched-by-user`). The command
ends as soon as the process starts: `CommandCompletedEvent` with code `agent.launched` and the process in `ProcessId`.
Past `MaxConcurrentAgents` the process is queued (it is not refused), and it does not count toward the principal's
`MaxTotalAgents`. `/name` without a task is `command.usage` (`/name <task>`), and nothing is launched; an agent that no
longer fits the creation options is `agent.unavailable` with the reason.

**Commands.** Each runs in a task of its own, tracked as a worker is: the flow does not end, rest or close while one runs.
A host command runs on a branch of the coordinator's context with a conversation of its own (`CommandContext.Pipeline`),
with `Caller` = `"user"`, so a `StepCommand` never writes in the principal's conversation. Its outcome goes to the user in a
`CommandCompletedEvent` (`Status`, `Code`, `Args`, `Data`, `Message`), after a `CommandStartedEvent`; a command that throws
is a `Failed` result. A command neither answers the open question of the principal nor wakes it. `PostUserMessage` returns
`true` for a command, a skill and an unknown name alike, and `false` in the same cases as for any message. When the step's
time limit expires (see [Rest, saved state and resuming](#rest-saved-state-and-resuming)) the commands that are running
have their token cancelled: a command that would not end keeps the flow from being closed otherwise. The processes they
started (`/create-agent`) are workers and finish as the others do.

**A flow that is only commands.** When the step's input is a command, an agent launch or an unknown name, the principal is
not activated (after an agent launch, it is when the agent ends).
If nothing else happens the flow ends normally, and its result is the text of the last command's answer. Messages posted
later wake the principal as usual. The input of a run that resumes a native suspension of the principal is not read: it
is the answer of that turn.

**Skills.** The skill is looked up in the `ISkillRegistry` and activated on the coordinator's context for the principal's
step only (`ActivateSkills(skills, principal.Name)`), just before the activation that carries the message: the workers share
the context's metadata, so a worker step with the principal's name could take it. A `SkillActivatedEvent` is sent then. A
skill called while the principal is running waits, with its message, for the next activation.

**Built-in commands** (`AgentCommandNames`):

| Command | When | What it does |
|---|---|---|
| `/help` | Always | Lists the `/` space, the agents with `/name <task>` |
| `/cancel <process id>` | Always | Cancels a process of the flow, whoever launched it (as `AgentSession.CancelProcess`) |
| `/agents` | `Creation` set | Lists the agents of the catalog, of the conversation and of the library (with the ones that are not available and why) |
| `/create-agent <description>` | `Creation.CreatorAgent` set | Runs the agent creator as a process of the user (see below); the agent goes to the library. At most `MaxConversationAgents` (else `MaxTotalAgents`) per flow |
| `/delete-agent <name>` | `Creation` set | Removes an agent from the library |
| `/save-agent <name>` | `Creation` set | Moves an agent of the conversation to the library (checked against the options first) |

`/create-agent`, `/delete-agent` and `/save-agent` leave the principal a note that does not wake it: a `[Notes]` section at the
end of its next input, whatever wakes it. The notes are kept by a close at rest, but a flow that ends before the principal
is activated again ends without delivering them: the principal of a later flow of the conversation sees the agents in
`list_agents`, not the notes.

**The outcome of a command.** `CommandCompletedEvent.Code` says how it ended with a stable key of `AgentCommandCodes`, so a
client writes its own sentence (in its language) from `Args` (the values it names, as text) and draws `Data` (the
structured result) as it likes; `Message` is the same outcome as English text, for a client that does not know the code.
`SlashInputUnknownEvent` carries `Code` = `command.unknown`, `Args` (`name`, and `suggestion` when a name of the `/` space is
close: the longest one it contains or that contains it, else the nearest by edit distance, as `load_skill` suggests a
skill) and `Message` the same way.

| Code | When | `Args` | `Data` |
|---|---|---|---|
| `help` | `/help` | | the `/` entries (`IReadOnlyList<SlashEntry>`) |
| `agents.list` | `/agents` | | `AgentListing`: `Catalog` (`CatalogAgentInfo`: name, description, tool), `Conversation` and `Library` (`CreatedAgentInfo`, with `Available` and the `Unavailable` reason, `UserInvocable` and `DisableModelInvocation`; `Library` is `null` without a library) |
| `creator.created` | the process of `/create-agent` created one agent or more | `name` (the first), `names` (all, in order, joined by `, `), `count`, `processId` | every `CreatedAgentInfo`, in order (`IReadOnlyList<CreatedAgentInfo>`); `Message` is the creator's answer |
| `creator.notCreated` | that process ended without creating one | `processId` | |
| `creator.limit` | `/create-agent` beyond the user's limit of the flow | `limit` | |
| `creator.missing` | no agent creator | | |
| `library.saved` | `/save-agent` kept it | `name` | its `CreatedAgentInfo` |
| `library.removed` | `/delete-agent` removed it | `name` | |
| `library.notFound` / `library.exists` | the library has no agent of that name / already has one | `name` | |
| `library.rejected` | `/save-agent`: it does not fit the options | `name`, `reason` | |
| `library.missing` | no library | | |
| `conversation.notFound` | `/save-agent`: the conversation has no agent of that name | `name` | |
| `process.cancelled` | `/cancel` cancelled it | `processId` | |
| `process.notFound` / `process.finished` | no such process / it had already ended | `processId` (and `status`) | |
| `agent.launched` | `/name task` launched the agent (`ProcessId` of the event is the process) | `name`, `processId`, `status` (`running` or `queued`) | |
| `agent.unavailable` | `/name task`: the agent no longer fits the creation options | `name`, `reason` | |
| `command.usage` | arguments missing or not valid (an agent without a task: also `name`) | `usage` | |
| `command.succeeded` / `command.failed` | a command of the host succeeded / a command failed (or threw) | `processId` when a `/create-agent` failed | the host command's `CommandResult.Value`, as it gave it |
| `command.cancelled` | the command, or the process it ran, was cancelled | `reason` (and `processId`) | |
| `command.closing` | the coordinator is closing | | |
| `command.notUserInvocable` | a `/name` of a command, a skill or an agent the user may not call: `user-invocable: false`, or a command of `DisabledCommands` (see [Who can launch an agent](#who-can-launch-an-agent)) | `name`, `kind` (`command`, `skill` or `agent`) | |
| `command.unknown` | a `/name` that is not a command, a skill or an agent (`SlashInputUnknownEvent`) | `name`, `suggestion` (when one is close) | |

`Data` travels on the event channel as it is: a host that serializes the events to a client serializes it too, so a command
of the host returns a serializable `Value`.

## Agents beyond the catalog

Three levels of agents:

| Level | Lives | Launched with |
|---|---|---|
| Catalog | What the host passes to the constructor (plus the creator) | `agent_<name>` (and `launch_agent`); the user, `/name task` (not the creator) |
| Conversation | The whole conversation: its flows, rests and resumes; no other conversation sees it | `launch_agent`; the user, `/name task` |
| Library | Across conversations (`IAgentLibrary`): every new conversation sees it | `launch_agent`; the user, `/name task` |

`list_agents` adds, with creation on, a `created` list with the origin of each agent and whether it is available.

Off by default. `AgentCoordinatorOptions.Creation` (`AgentCreationOptions`) turns it on and says everything an agent may get:

| Property | Default | Effect |
|---|---|---|
| `CreatorAgent` | `null` | The `LlmAgent` the creator runs as: its profile and its instructions, which come first in its system prompt. `null`: no creator (no `agent_creator`, no `/create-agent`); agents of the conversation and of the library can still be listed and launched |
| `CreatorName` | `"creator"` | Its name in the catalog (tool `agent_creator`); a clash with an agent of the host makes the constructor throw |
| `CreatorInstructions` | `null` | The creator's instructions, after those of `CreatorAgent`; `null` takes the built-in ones (`AgentCreatorPrompt.Default`, or the `creator.md` of `PromptsDirectory`) |
| `Environment` | `null` | The `LlmEnvironment` whose providers new agents use; `null` reads it from the run's services (`IOptionsMonitor`, then `IOptions`) |
| `Profiles` | `null` | The profiles of the environment a new agent may name (`profile`, the usual way to give it a model). `null`: every profile of the environment |
| `Models` | `null` | The models allowed when an agent fixes a provider and a model instead (`AgentModelChoice(provider, model)`, the provider by its key in `Environment.Providers`). `null`: the provider and model of every allowed profile |
| `Tools` | `[]` | The `ITool` instances an agent may get, by name. A `SuspendTool`, or a tool named `ask_user` or `ask_coordinator`, makes the constructor throw |
| `Skills` | `[]` | The skills an agent may get, by name |
| `MaxConversationAgents` | `null` | Most agents a conversation may create; `null` = `MaxTotalAgents` |
| `AgentTimeout` | `null` | `Timeout` of each activation of a created agent and of the creator; `null`: the run's step timeout |
| `AgentMaxToolIterations` | `8` | `MaxToolIterations` of a created agent and of the creator |
| `ConversationAgents` | `null` | Where conversations keep their agents; `null`: the `IConversationAgentRegistry` of the services (`AddAgentCoordination()` registers one in memory), else one of the step |
| `Library` / `LibraryDirectory` | `null` | The library: an instance, or a folder for a `FileAgentLibrary`; `null` for both: the `IAgentLibrary` of the services (`AddAgentLibrary(folder)`), else none |

**The specification.** A created agent is an `AgentSpecification`: name (the `/` name rule: lowercase letters, digits,
single hyphens), description, system prompt, a profile or a provider and a model, inference overrides, user prompt
template, tool and skill names, `UserInvocable` and `DisableModelInvocation` (see
[Who can launch an agent](#who-can-launch-an-agent)), origin and creation date. It carries no key and no endpoint. Its
JSON (`ToJson`, what the saved state of a flow keeps) has format version 3 (`AgentSpecification.FormatVersion`), which
adds `userInvocable` and `disableModelInvocation`; `TryFromJson` still reads versions 1 and 2, with the flags at their
defaults. The coordinator builds its
step (`VerbatimInputLlmStep`, named as the agent) when it is launched or restored, as an `LlmAgent` on the profile it names
(or the provider and model it fixes), with the granted tools and skills as its own (`LlmAgent.Tools`, `LlmAgent.Skills`),
and adds the tools every agent gets (the inbox decorator, `ask_user`,
`ask_coordinator`). The granted skills reach the agent as auto skills unless their `disable-model-invocation` is `true`:
listed in its system prompt and loaded with `load_skill`, also those written with the first format's `invocation: explicit`
(not listed to a step that has them): such a skill waits for someone to activate it,
and nobody activates a skill for a created agent (what the user calls with `/name` goes to the principal). A skill with
`disable-model-invocation: true` is never granted: the creator is not offered it, and an agent whose file names it (or
`SharedSkills`) does not get it. A created agent never gets the creator nor any tool of the principal: only the principal (through the
creator) and the user (with `/create-agent`) create agents.

**The check.** A specification is checked against the options when it is created and again every time it is launched or
restored: the name, the description (at most 1000 characters), the prompt (at most 20000), the model, each tool and each
skill. One that does not fit is refused with a text the model can act on. An agent of the library that no longer fits
(a model, a tool or a skill the host withdrew) is listed as not available, with the reason, in `list_agents`, `/agents` and
the snapshot; a warning is logged when a flow starts, and `launch_agent` answers with an error text. Nothing fails. A file of
the library that cannot be read is skipped with a warning.

**The agent creator.** The principal launches it as any agent (`agent_creator`, with the description as the task). It
calls `list_models`, may ask the user with `ask_user` when the description is ambiguous, and creates the agent with
`define_agent` (name, description, systemPrompt, then a profile or a provider and model, tools, skills). Where the agent goes depends on who
launched the creator:

- **The principal**: the agent lasts the conversation. The creator's result names it, and the principal launches it with
  `launch_agent`.
- **The user, with `/create-agent`**: the agent goes to the library (without a library, to the conversation, and the result
  says so). The creator runs as a **process of the user** (`AgentProcessInfo.CommandId` set): it appears in the snapshot and
  sends the usual agent events, may ask the user, rests and resumes as any process; it is not refused by
  `MaxConcurrentAgents` (it waits for a slot), and it does not count toward the principal's `MaxTotalAgents`. The user can
  start at most `MaxConversationAgents` (else `MaxTotalAgents`) of them per flow; beyond that the command is refused
  (`creator.limit`). Its answer goes to the user in the `CommandCompletedEvent` of the command, sent when the process ends,
  and does not wake the principal. The principal can read it but cannot message or cancel it, and it cannot ask the
  coordinator (`ask_coordinator` answers that the task comes from the user); the user cancels it with `/cancel`.

A name already used by an agent of the catalog, of the conversation or of the library is refused, and so is the name of a
step of the coordinator (the coordinator, its principal, the step of an agent of the catalog, `AgentCreator`, `plan`),
compared ignoring case: the step of a created agent is named as the agent. The creator does not write skills, and its instructions
tell it to say what the new agent cannot do rather than invent a tool.

**The conversation.** The conversation key is chosen by the host: `AgentConversation.SetKey(context, key)` before the
coordinator runs (it travels in the context's metadata). Without one, the conversation is the flow (its correlation id).
The in-memory registry lives as long as the process and forgets a conversation only when the host calls
`IConversationAgentRegistry.RemoveConversation(key)`: call it when a conversation is over for good (deleted, expired), not
between its flows. The saved state of a flow carries the agents of its conversation, so a flow resumed after a restart
puts them back.

**The library.** `IAgentLibrary` lists, reads, adds (`TryAddAsync`, never replacing), replaces (`TryUpdateAsync`, only an
agent it has) and deletes agents. `FileAgentLibrary` writes each file aside, as a hidden `.tmp` file, and moves it into
place; a temporary file a crash left behind is removed by a later add or update once it is an hour old. It writes each agent as an agent file
(`{name}.md`, see [Agent files and catalogs](#agent-files-and-catalogs)) and also reads the JSON files of the first format
(`{name}.json`): the first update of one writes it as `.md` and removes the JSON, and when both exist the `.md` wins.
`FileAgentLibrary.PinModel` (a function from a profile's name to an `AgentModelChoice`, or `null` to keep the profile)
fixes the provider and model of an agent when it is added or updated; set it on the `FileAgentLibrary` the host passes as
`Creation.Library`, or register the library with `AddAgentLibrary(folder, pinModel: true)`, which pins each profile to
the provider and model the `ILlmAgentResolver` gives it (without `pinModel`, agents keep their profile). A file it cannot read (a bad format, a field of another type,
a format version it does not know) is skipped with a warning; the warnings go to
the logger the library was given, and a library given as `LibraryDirectory` is opened by each flow with the logger of the
coordinator. `AgentSpecification` compares by content, its tool and skill lists included.

## Host integration

The package ships **no HTTP endpoints**. The host builds whatever transport it needs over these three pieces.
`Samples/KitsDemo` has a worked example (folder `Agents/`, tab *Agents*): the flow runs in the background, every
POST returns at once, and one SSE stream per session carries what happens. Its README describes the protocol.

**`AddAgentCoordination()`** registers `AgentFlowRegistry`, an `InMemoryConversationAgentRegistry` as the
`IConversationAgentRegistry` and an `InMemoryAgentResultStore` as the `IAgentResultStore`, as singletons (each only if the
host has not registered one), plus the `AgentResultPurgeService` (see
[Results across flows](#results-across-flows-the-result-store)). It is optional: without it the coordinator works the
same and the session is reachable in process. `AddAgentLibrary(folder, pinModel)` registers a `FileAgentLibrary` (one
agent file, `.md`, per agent).

**`AgentFlowRegistry`** finds running coordinators by flow id (the run's `CorrelationId`). A coordinator
registers when it starts and is removed when it returns, so an id that is not there has not started its
coordinator or has finished it.

| Member | Behaviour |
|---|---|
| `ActiveFlowIds` | Flow ids with a running coordinator |
| `TryGetSession(flowId, out session)` | The running `AgentSession` |
| `PostUserMessage(flowId, text)` | `true` if posted. `false` when the flow has no running coordinator, the session is closed, the principal no longer runs, or the step's time limit has expired and the flow is being closed (see [Rest, saved state and resuming](#rest-saved-state-and-resuming)). Once the coordinator has decided the flow ends, the session counts as closed, so a late message is refused rather than accepted and never read. With a question of the principal open, the message is its answer |
| `AnswerQuestion(flowId, processId, questionId, answer)` | As described above; `false` when nobody was waiting for it, and while the flow is being closed because the step's time limit expired |
| `CancelProcess(flowId, processId)` | Cancels a process for the user, whoever launched it: a running one is stopped, a waiting or queued one ends at once; the principal is told as of any finished process. `false` when the flow has no running coordinator, there is no such process, it had already ended or the coordinator is closing |
| `GetSnapshot(flowId)` | An `AgentFlowSnapshot`, or `null` when the flow has no running coordinator |

`AgentFlowSnapshot` holds `FlowId`, `CoordinatorName`, `PrincipalActivations`, `RunningWorkers`, `IsClosed`, the
`Processes` (`AgentProcessInfo`: `ProcessId`, `AgentName`, `Task`, `State`, `Activations`, `StartedAt`, `EndedAt`, `Error`), the
`PendingQuestions` (`AgentQuestionInfo`: flow, process and question ids, agent, `Target`, question text, `AskedAt`,
and `Options`, empty for an open question and for a question to the coordinator) and
`PrincipalQuestion`. `PendingQuestions` are the questions of processes only. `PrincipalQuestion` is the open question
of the principal (`AgentPrincipalQuestionInfo`: `FlowId`, `QuestionId`, `Question`, `Options`, `AskedAt`, and `Plan` when
it asks to confirm a plan), or `null` when it has none. With agent creation on, `CreatedAgents` (`CreatedAgentInfo`: name,
description, origin, provider, model, tools, skills, `CreatedAt`, `Available` and the `Unavailable` reason, `Profile`,
`UserInvocable` and `DisableModelInvocation`) lists the agents of the conversation and of the library as
the flow last read them; `Commands` (`AgentCommandInfo`) lists the commands of the user that run aside. `AgentProcessInfo` also
has `Origin` (`Catalog`, `Conversation`, `Library`), `CommandId` (the `/create-agent` command of the user that launched
it, or `null`), `LaunchCommandId` (the `/name task` command that launched it, or `null`), and `PlanId`, `PlanStepId` and
`Plan` for plans (see [Plans and workflows](#plans-and-workflows)).
`CloseReason` (`AgentCloseReason?`) is `null` while the flow runs and says why the coordinator closed it
keeping its state: `Idle` (it only waited for the user) or `StepTimeout` (the time limit of the step expired).
Process states: `Running`, `Queued`, `WaitingUser`, `WaitingCoordinator`, `Completed`, `Failed`, `Cancelled`.

**`AgentSession.TryGet(context, out session)`** gives the session from the run's context (or the branch context of a
parallel step). It is false before the coordinator starts and after it returns, and for the context of one of its agents:
what runs inside an agent (a tool, a step) must not post messages as the user, answer the user's questions or cancel
processes. `AgentSession` has the same `PostUserMessage`, `AnswerQuestion`, `CancelProcess` and `GetSnapshot`, plus
`FlowId`, `CoordinatorName`, `CoordinatorPath` and `GetSlashEntries()`.

Two coordinators running at the same time in one run share the flow id; only the first is registered in the
registry (the second logs a warning and is reachable only in process).

<!-- snippet: context
IServiceProvider provider = null!;
string flowId = "";
-->
```csharp
using AITaskAgent.Agents;
using Microsoft.Extensions.DependencyInjection;

// provider: the host's IServiceProvider (with AddAgentCoordination()); flowId: the run's CorrelationId
var registry = provider.GetRequiredService<AgentFlowRegistry>();

registry.PostUserMessage(flowId, "Focus on the second topic.");
var snapshot = registry.GetSnapshot(flowId);
foreach (var q in snapshot!.PendingQuestions.Where(q => q.Target == AgentQuestionTarget.User))
{
    registry.AnswerQuestion(flowId, q.ProcessId, q.QuestionId, "Option B");
}
```

## Rest, saved state and resuming

**Rest.** The flow is at rest when it only waits for the user: no worker is running or queued, the principal is not
running and has nothing pending, and there is something to wait for (a question of the principal, or a question of a
process to the user).

**The controlled close.** With `AgentCoordinatorOptions.IdleTimeout` set, a flow that stays at rest for that long is
closed by the coordinator itself. The clock only runs at rest and starts again with anything that happens (a user
message, an answer, a question that times out); it never closes a flow while a worker runs or the principal is
active. The close:

- writes the state of the flow first and only then stops taking input: from then on `PostUserMessage` and `AnswerQuestion`
  return `false`. When the state cannot be written (a value in a conversation that cannot be serialized), the flow is not
  closed: a warning is logged and it goes on waiting, and the next idle period tries again. A close for the step's time
  limit that cannot write the state ends the flow with the principal's last result instead, with a warning, and what was
  waiting is cancelled;
- keeps the processes that wait for an answer as they are (no `Cancelled` completion);
- ends the step with a suspended result: an `AwaitingInputResult` whose `SuspendInfo` is
  `AgentCoordinatorStep.RestSuspendMarker`, whose message is the principal's question to the user (or, when only agents
  are waiting, a text that says how many of their questions are pending, or that the time limit closed the flow) and whose `DataToReview` is
  the `AgentFlowSnapshot` of that moment, as a JSON object, with `CloseReason` = `Idle`. `AgentCoordinatorStep.GetRestSnapshot(result)`
  reads the snapshot, also from the result as a storage gives it back, and returns `null` for any other result.

For the pipeline this is a suspension like any other: it sends `PipelineSuspendedEvent`, saves the context in the
registered `IPipelineContextStorage` under the flow id, and the run ends. Without a registered storage the pipeline
only warns, and the context the host holds is the saved flow. The package adds no event of its own for this.

Without `IdleTimeout` the coordinator never closes a flow at rest by itself. Inside a parallel branch it does not close
either (a suspension is not propagated out of a branch): a warning is logged and the flow keeps waiting.

**The close when the step's time is up.** The same close has a second trigger: a **finite `Timeout` of the coordinator
step**. When it expires the step is not cut: the timeout middleware tells the step first
(see [Middlewares](middlewares.md#telling-the-step-before-cancelling-it-itimeoutaware)), and the coordinator drains the
flow and closes it:

1. **It starts no more work.** The principal is not activated again; a launch tool called by a turn of the principal
   that is still running returns an error telling it to end its turn; no queued re-activation is started.
2. **It waits for what is running**: the activation of the principal in progress and every worker that runs, each
   bounded by the timeout of its own step. Nothing of theirs is cancelled; the commands of the user that run aside are
   (their token is cancelled, and they end with `command.cancelled`).
3. **Nothing is lost.** A re-activation that would start meanwhile (an answer of the principal to a process, a message
   left unread in the inbox of a turn that ends) is held in the queue and saved with the flow, as are the completions
   and questions the principal has not seen and the user messages it has not read.
4. **It closes** with the routine of the close at rest: the same suspended result (`RestSuspendMarker`), with
   `CloseReason` = `StepTimeout` in its snapshot, and the same save by the pipeline, under the same key, in place of any
   earlier save of the flow. When no question is open the message of the result says that the flow reached its time
   limit.

While it drains, `PostUserMessage` and `AnswerQuestion` return `false`, as they do once a flow is closed at rest: nothing
would read the message in this run, so the host keeps it and resumes the flow with it when the run has ended (a host that
gets `false` waits for the run to end and resumes; the response of the resume is never refused). The questions that are
open stay open and their timeouts do not fire during the drain.

A flow with nothing to go on with when the drain is complete (nothing held, no question, nothing pending for the
principal) simply ends with the principal's last result. A flow that was already at rest is closed at once. The
`StepHooks.OnTimeout` hook of a coordinator step is not called: the step overrides `OnTimeoutAsync`.

The drain does not put off the run's limit: if the run's timeout expires, or the run is cancelled, while the flow drains,
the flow is cut as always and that close saves nothing (a save made earlier for a question of the principal stays in the
storage). Inside a parallel branch there is no drain: a warning is logged and the step is cut as any step that runs out of
time. See [Timeouts](#requirements-and-limitations) for how to size the limit.

**What is saved.** The state of the flow travels in the context's metadata as plain JSON, under a key of the
coordinator, with a format version: the processes (id, agent, task, state, result or error, activations, inbox), the
conversation of every process that completed or waits for an answer, the specification of the created agent a process
runs and the command of the user that launched it, the agents of the conversation (and its key), the notes and the skills
pending for the principal, the open questions (the principal's and those of
the processes, with their options and the time each has already waited), what is pending for the principal, the counters that
produce the ids and, when the step's time limit closed the flow, the re-activations that were held in the queue (each
with its input, its conversation and its place). The state also says what closed the flow (`reason`: `rest`, `timeout`,
or `question` for the save made while a question of the principal is open). The format is version 3 (version 2 plus the plans: each plan process with its tree, the plan and step of each process, and the plans confirmed but not started yet); states of versions 1 (written before agent creation) and 2 are still restored, as a flow with none of
the fields they lack. The principal's conversation is the context's own, which `LlmPipelineContext` persists. Both
`InMemoryPipelineContextStorage` and `FilePipelineContextStorage` keep it; a storage of your own keeps it if it keeps
the context's metadata. The step's `SaveStateAsync` returns only the header that names that format, and
`RestoreStateAsync` checks it: those methods receive no context, and one coordinator step may run several flows at once.

**Resuming.** The host resumes the run as it resumes any suspended run: it loads the context and executes the same
steps with it, and the input of that execution is the response:

<!-- snippet: context
IPipeline pipeline = null!;
AgentCoordinatorStep coordinator = null!;
IStepResult input = null!;
PipelineContext context = null!;
TimeSpan runTimeout = TimeSpan.FromMinutes(30);
string flowId = "";
IPipelineContextStorage storage = null!;
CancellationToken cancellationToken = default;
-->
```csharp
// pipeline (IPipeline), coordinator, input, context, runTimeout, flowId (the run's CorrelationId),
// storage (the registered IPipelineContextStorage) and cancellationToken come from the host.
var result = await pipeline.ExecuteAsync("flow", [coordinator], input, context, pipelineTimeout: runTimeout);
if (AgentCoordinatorStep.GetRestSnapshot(result) is { } idle)
{
    // idle.PrincipalQuestion, idle.PendingQuestions: what the flow waits for. The run is over and saved.
}

// Later, when the user writes:
var saved = await storage.LoadAsync(flowId, cancellationToken);
var resumed = await pipeline.ExecuteAsync(
    "flow", [coordinator], new StepResult<string>(new EmptyStep(), "Summary"), saved!, pipelineTimeout: runTimeout);

// Or, to answer the question a sub-agent asked the user:
//   new StepResult<AgentQuestionAnswer>(new EmptyStep(), new AgentQuestionAnswer(processId, questionId, "blue"))
```

| Response (the value of the input) | Effect |
|---|---|
| A text, or a `UserInput` | A user message, as `PostUserMessage`: it answers the open question of the principal, if there is one, and wakes the principal |
| `AgentQuestionAnswer(ProcessId, QuestionId, Answer)` | The answer to a question a process asked the user, as `AnswerQuestion`: the process goes on, on the conversation it had |
| `null`, or an empty text | Nothing is added: the flow goes on as it was saved. What was pending for the principal activates it, and the held re-activations start. This is how a flow closed by the step's time limit is resumed when the user has said nothing |
| Anything else, or an answer nobody waits for | A warning is logged and the flow is left waiting as it was; with `IdleTimeout` it is closed at rest again |

The coordinator builds a new session with the same flow id, process ids and question ids, registers it in
`AgentFlowRegistry` and goes on with its loop; the principal is not run again with the step's input. A process that had
finished is still readable with `read_agent_results`. The timeouts of the open questions start again with what was left
of them: the time the flow was closed does not count. The re-activations saved by a close with the time up are started
again, in the order they had. The resumed execution has the whole time limit of the step again. When the resumed flow
ends without an error, the pipeline deletes the stored context (a resumed run that fails keeps it). The catalog must still have the agents of the saved processes: a process whose agent is gone is left out with
a warning. A process of a created agent is rebuilt from its saved specification, checked against the options of now; one
that no longer fits is left out the same way. The agents of the conversation saved with the flow go back to its registry
(those it already has are left as they are, and so is one the library has now: another flow of the conversation kept it
there while this one rested). A text the flow is resumed with is read as any message of the user: a command runs, a skill
is activated. A flow whose principal never ran (a flow of commands, such as a `/create-agent` whose creator asked the
user) ends, if nothing wakes the principal, with what its last command answered.

While the coordinator runs, messages and answers go to the live session (`AgentFlowRegistry`); once it has closed the
flow, or while it drains it because the step's time is up, they are refused, and the host resumes the run with them
instead.

The pipeline disposes, when a run ends, an event channel that is not the registered `IEventChannel`: give the resumed
run a live channel (the registered one, or a new one with its subscribers).

**Saved while the principal's question is open.** When the principal asks the user, the coordinator also saves the
flow in the registered `IPipelineContextStorage`, under the flow id and in the form the pipeline resumes, without
ending the run. That save is deleted as soon as the question is no longer open (a user message answered it, it timed
out, it was withdrawn) and when the flow ends, and the run's own save replaces it when the flow is closed at rest: the
storage holds the flow only while the question that produced the save is open or the flow is closed at rest. A step
that is cancelled or runs out of time with the question open leaves the save where it is. Without a registered
storage, or if the context cannot be stored, a warning is logged and the flow goes on unsaved.

This save exists for the controlled close and the resume. It is not a crash-recovery mechanism: it holds the flow as
it was when the principal asked and is not refreshed as the flow goes on. The only guarantee for a save taken while
processes worked is that restoring it does not hang the flow: a process saved as running or queued is restored as
`Failed`, with an error saying it was interrupted, and the principal is told as of any finished process; its turn is
not run again.

To write that save the coordinator runs a stand-in step, named as the coordinator, on a copy of the context through
the pipeline runtime, so the pipeline itself registers the copy as suspended. The copy has no event channel, but the
middlewares and the log see that execution (pipeline `"<coordinator> (saved question)"`).

## Events

The coordinator emits these on the run's event channel, with `CorrelationId` = the flow id and `StepName` = the
coordinator. The `Agent*` events share `StepPath`, `ProcessId` and `AgentName`; the `Coordinator*` events, about the
principal's own question, have no process and share `StepPath` (an activation of the principal) and `QuestionId`.
Subscribe by `CorrelationId` as in the [Event System](event-system.md).

| Event (`EventType`) | When | Extra fields |
|---|---|---|
| `AgentStartedEvent` (`agent.started`) | A worker starts an activation of a process | `Task` (as the principal wrote it, without the inputs), `Activation` (1 for the launch, higher for an answer or pending messages), `Inputs` (process ids handed over with the launch), `PlanId` and `PlanStepId` (a step of a plan; null otherwise). A plan's own process starts with `AgentName` = `plan` (`AgentPlanEvents.PlanAgentName`) |
| `AgentPlanStartedEvent` (`agent.plan_started`) | A plan starts (after the `AgentStartedEvent` of its process) | `Plan` (`AgentPlanInfo`: title, workflow, brief, inputs and the tree of steps, each agent step with its `ProcessId`), `Confirmed` (the user confirmed it) |
| `AgentResultPresentedEvent` (`agent.result_presented`) | The principal presented a result with `present_result`; sent from inside that activation, before it ends | `Intro`, `Result`, `Text` (the answer: intro, blank line, result), `FromEarlierFlow` |
| `AgentCompletedEvent` (`agent.completed`) | A process reaches a final state | `Status` (`Completed`, `Failed` or `Cancelled`), `Duration` (waits included), `ErrorMessage` |
| `AgentQuestionEvent` (`agent.question`) | A process asked a question and waits | `QuestionId`, `Question`, `Target`, `Options` (empty for an open question and for a question to the coordinator) |
| `AgentAnsweredEvent` (`agent.answered`) | A question was answered and its process re-activated; sent when that activation starts, so later than the answer if it had to wait for a slot | `QuestionId`, `Answer` (the text given), `Target` |
| `AgentQuestionTimedOutEvent` (`agent.question_timed_out`) | A question to the user timed out; the process continues without it | `QuestionId`, `Timeout` |
| `CoordinatorQuestionEvent` (`coordinator.question`) | The principal asked the user; sent by the tool, before that activation ends | `QuestionId`, `Question`, `Options` (empty for an open question), `Plan` (the plan the question proposes, see [Plans and workflows](#plans-and-workflows); null otherwise) |
| `CoordinatorAnsweredEvent` (`coordinator.answered`) | A user message answered the principal's question; sent just before the activation that carries the message, so later than the message | `QuestionId`, `Answer` (the text of the message) |
| `CoordinatorQuestionTimedOutEvent` (`coordinator.question_timed_out`) | The principal's question timed out; sent just before the activation that carries the notice | `QuestionId`, `Timeout` |
| `CommandStartedEvent` (`command.started`) | A command of the user started | `CommandId` (`c-1`, `c-2`...), `Command`, `Arguments` |
| `CommandCompletedEvent` (`command.completed`) | A command ended; for `/create-agent`, when its process ends | `CommandId`, `Command`, `Status` (`Succeeded`, `Failed`), `Code`, `Args`, `Data` (see [the outcome of a command](#what-the-user-types-commands-skills-and-agents)), `Message` (English text for the user), `ProcessId` |
| `SlashInputUnknownEvent` (`command.unknown`) | The user typed a `/name` that is not a command, a skill or an agent | `Name`, `Entries`, `Code`, `Args` (`name`, `suggestion`), `Message` |
| `SkillActivatedEvent` (`skill.activated`) | Skills the user called enter the principal's next activation; sent just before it | `Skills` |
| `AgentCreatedEvent` (`agent.created`) | The creator created an agent, or `/save-agent` kept one in the library | `AgentName`, `Description`, `Origin`, `Provider`, `Model`, `Profile`, `Tools`, `Skills`, `ProcessId` (the creator's), `CommandId` |

The command, skill and creation events derive from `CoordinatorEventBase` (`StepPath`: the coordinator's path, or the
principal's activation for `SkillActivatedEvent`) and carry no process of the catalog.

With these a client can show the list of sub-agents and their state, the question card with its target, who
answered, and the time each took. **Do not rely on events alone for pending questions.** The standard event channel
drops the oldest events when a subscriber falls behind, so a client that connects late, or is slow, can miss an
`AgentQuestionEvent`. Read `PendingQuestions` from the snapshot when it connects, and refresh it as well; use the
events to update the view between snapshots. The same goes for `CoordinatorQuestionEvent` and `PrincipalQuestion`.
The events of one question of the principal come in order (the question, then its answer or its timeout), and each
carries its `QuestionId`: a closing event may arrive after the `CoordinatorQuestionEvent` of a newer question, so
match by id.

**The LLM and tool events of the workers.** The principal and the workers send their `LlmResponseEvent`,
`ToolStartedEvent` and `ToolCompletedEvent` on the same channel, with the flow id as `CorrelationId`. These events
carry the step name and the `StepPath` of the execution that sent them, not a process id: a host tells the principal
from an agent by the step name, and the process by the path, which starts with the activation path of that process
(the `StepPath` of its `AgentStartedEvent`, `…/{processId}/{activation}`), so two processes of the same agent running at
the same time can be told apart.
`ask_user` and `ask_coordinator` send no tool events; a question shows only as `AgentQuestionEvent`, or as
`CoordinatorQuestionEvent` when the principal asked. Events of
different actors have no guaranteed order: the start of the principal's activation that a completion wakes can
arrive before that `AgentCompletedEvent`.

## Messages to a running agent, re-activation and cancelling

`send_agent_message(processId, message)` depends on the process state:

- **Running or queued.** The message goes to the process's inbox. It reaches the agent appended to the result of its
  next tool call, inside a block delimited as messages from the coordinator. If the agent's turn ends before that, the
  message becomes its next input. A message appended in a tool batch after which the model is not called again is put
  back in the inbox, so it is not lost. Delivery is at least once: with a tool-result retention that keeps tool
  results (`Summarize` or `Full`), the agent may see the same message twice, in the kept result and again as input.
  If the provider falls back to another one in the middle of a turn, a message already appended to a result of the
  failed attempt may be lost.
- **Completed.** The process continues on its own conversation, with the message as new input prefixed by
  `[Message from the coordinator]`. It uses a worker slot (it is queued if none is free), and the principal is told
  when it finishes again.
- **Waiting for an answer.** Refused with an error text: the question has to be answered first.
- **Failed or cancelled.** Refused with an error text.

`cancel_agent(processId | agent, reason?)` cancels a running process (its token is cancelled) or a waiting or queued
one (it ends at once). It is meant for the user who asks the coordinator in words ("stop the writer"): the host's prompt
for the principal should say so. The process is named by `processId` (which wins when both are given) or by `agent`, the
agent's name or its launch tool, ignoring case, resolved among the live processes of this flow the principal launched.
It is the same cancel as `/cancel`: what the process did is kept, its interrupted turn leaves nothing in its
conversation, and it ends `Cancelled` with its `AgentCompletedEvent`; the error is `cancelled by the coordinator`,
followed by `: <reason>` when one was given. The answer, a text for the model:

| Case | Answer |
|---|---|
| Stopped | `Process p-N cancelled.` (it was waiting or queued) or `Process p-N is being cancelled; …` (it was running) |
| Unknown id | `Error: unknown process id 'p-N'.` |
| No process of that agent | `Error: no process of an agent named 'x' in this flow.` followed by the live processes, if any |
| Already finished | `Process p-N already finished (<status>); there is nothing to stop.`, or by name `The agent 'x' has no live process in this flow; …` with its processes |
| Ambiguous | `Error: the agent 'x' has N live processes; stop one by its processId: …` with each candidate (id, agent, state, task) |
| A process of the user | `Error: process p-N was launched by the user with /<command>; …` (by name: `Error: the live processes of the agent 'x' were launched by the user; …`) |

A process cancelled by the principal does not wake it, and the principal cannot cancel a process of the user. It only
sees the processes of its own flow: each flow has its own session.
The user cancels any process with `/cancel <process id>`, and the host with `AgentFlowRegistry.CancelProcess` or
`AgentSession.CancelProcess` (a stop button): the process ends `Cancelled` with the error `cancelled by the user`, and the
principal is told as of any finished process (unless the process was the user's own). Cancelling the run, a timeout, or
any other exit of the coordinator step cancels every process.

User messages reach the principal only between its activations: `PostUserMessage` queues the text, and the next
activation carries it first. That includes the message that answers a question of the principal.

## Handing results on: inputs and present_result

A principal that only delegates loses the deliverable at the end: it summarises the agents' work, or copies it by
hand, and a long document comes out cut or rewritten. Two tools keep the deliverable intact.

**`inputs` on a launch.** `agent_<name>` and `launch_agent` take `inputs`, a list of process ids. The coordinator
renders what the agent receives with the `inputs` template: the task, then each result, verbatim, under a header that
names the process, its agent, its task and whether it comes from an earlier flow (`inputs-item`). The principal does not copy results into the
task, and the agent sees them whole. A process that does not exist, has not finished, or ended without a result
refuses the launch with an error text the model can read; nothing is launched. So does a set of inputs whose results
add up to more than `MaxInputCharacters`: the error gives the size of each one, and the principal passes fewer or puts
what matters in the task. The results are never truncated, because an agent working from half a document does not know
the rest is missing. The process keeps its inputs (`Inputs` in `agent.started`, in `list_agents` and in the store).

**`present_result(processId, intro?)`.** Publishes the result of a finished process, of this flow or of an earlier one,
as the principal's answer: the intro (if any), a blank line and the result, verbatim. The tool ends the turn the way
`ask_user` does (`ToolLoopStopRequestedException`): no further LLM call, the step's result is that text, and the
principal's conversation keeps it as its answer, so the model never rewrites it. Before the turn ends it sends
`AgentResultPresentedEvent` with the text: a host that streams the principal's `LlmResponseEvent` deltas has to show
this one too, since no delta carries it. One `present_result` per turn, and not in a turn that asked the user; an
unknown id, a process still working or one with no result is an error text. The tool sends no tool events.

## Plans and workflows

When the steps of a request depend on each other (research, then write from the research, then review the text),
launching them all at once makes the writer start without the research. Planning is the principal's job: it decides
the steps, and `run_plan` has the coordinator run them in that order, each one with what the steps before produced.

**The shape of a plan** is that of a YAML workflow of the framework, restricted to three step types:

```json
{
  "title": "Report on serverless, pros and cons",
  "brief": "The user wants a technical report for engineers.",
  "steps": [
    { "type": "ParallelStep", "branches": [
      { "type": "AgentStep", "agent": "researcher", "task": "Research the pros." },
      { "type": "AgentStep", "agent": "researcher", "task": "Research the cons." } ] },
    { "type": "AgentStep", "agent": "writer", "task": "Write the report from both researches." },
    { "type": "AgentStep", "agent": "reviewer", "task": "Review the report." }
  ]
}
```

`steps` run in sequence; an `AgentStep` (`agent`, `task`) runs an agent, a `ParallelStep` (`branches`) runs its
branches at the same time and a `GroupStep` (`steps`) runs a sequence inside a branch. A step without `type` is a
group when it has `steps`, else a parallel block when it has `branches`, else an agent step when it has `agent`. Any other type
(`ExecStep`, `ScriptStep`...) or an unknown property refuses the whole plan with an error text that names it, and
nothing starts; so does an agent that does not exist, a plan deeper than 8 levels or longer than 60 steps, and a plan
whose agent steps would pass `MaxTotalAgents`. `brief` is what every step must know: each agent receives it before its
own task. `inputs` (process ids, as on a launch) are the input of the first steps.

**What runs.** The plan is a process of its own, `p-N`, that takes no worker slot. The coordinator runs it on the
framework's engine: a real `GroupStep` whose children are `GroupStep`s, `ParallelStep`s and agent steps, on a branch of
its context, with no timeout of its own. Each agent step launches a full process, `p-N.M` (M its place among the agent
steps), with the results of the step before as its `inputs` (verbatim, within `MaxInputCharacters`; after a parallel
block, the results of all its branches, in plan order). Those processes are like any other: they ask the user or the
principal, take messages, appear in `list_agents` and in the result store, and have their events; their end does not
wake the principal. The plan's end does, once, with the plan's result: that of its last step (several, each under a
header, when it ends with a parallel block). `read_agent_results` on the plan lists its steps with their process ids and
states, so the principal can present the deliverable of any step with `present_result` or integrate several.

**Failure and cancel.** The first step that does not complete (it fails, is cancelled or cannot start) stops the plan:
the steps still running or waiting are cancelled with that reason ("cancelled: plan p-N stopped because step 'x' did
not complete") and the plan fails naming the step and its process. Cancelling the plan (`cancel_agent`, `/cancel`,
`CancelProcess`) cancels its live steps; a step cannot be messaged once it has finished, and the plan takes no messages.

**Confirmation.** With `PlanConfirmation` = `MultiStep` (the default) a plan of more than one agent step, or every plan
with `Always`, is proposed to the user before it runs, through the principal's own `ask_user`: a question with one line
per agent step (`plan-confirm-question`, `plan-outline-item`) and the options `Run` and `Change…` (`plan-option-run`,
`plan-option-change`). The tool ends the principal's turn and `CoordinatorQuestionEvent.Plan` carries the plan. An answer
equal to the run option (ignoring case, spaces and the punctuation around it) starts the plan without waking the
principal: the principal reads a note of the approval the next time it is woken. Any other answer, `Change…` or free
text, goes to the principal as the answer to its question, with a note that the plan was not approved; it revises the
plan and proposes it again.

**Rest and resume.** A plan whose live steps all wait (for an answer, or in the queue while draining) does not keep the
coordinator from resting or closing: the plan is saved with the flow (state version 3) and, when the flow is restored,
it runs again on the engine; each step finds its process by its id, so a finished step returns its result at once, a
waiting one is awaited and only what had not started starts. While the engine moves from one step to the next, the
plan counts as working.

**Workflows.** `WorkflowsDirectory` holds plans written beforehand, one YAML file each (only the top level of the
folder):

```yaml
name: reviewed-note          # optional: the file name without its extension
description: Writes a short note on the topic and reviews it.
steps:
  - type: AgentStep
    agent: writer
    task: Write a short note for a general audience on the topic of the brief.
  - type: AgentStep
    agent: reviewer
    task: Review the note for clarity.
```

The same three step types and rules apply: a file with an `ExecStep` or any other type, an unknown key or a bad name is
left out with a warning that says why, and the others are offered. The principal sees them in the description of
`run_plan` and in `list_agents` (`workflows`), and runs one with `run_plan` and `workflow` (with an optional `brief` and
`inputs`) instead of `steps`. `AgentWorkflowLoader.Load` reads a folder the same way for a host that wants to list them.

## Results across flows: the result store

A flow numbers its processes `p-1`, `p-2`… and forgets them when it ends. With a **conversation key**
(`AgentConversation.SetKey(context, key)`) and an `IAgentResultStore` (`Options.ResultStore`, or the one of the
services), the processes belong to the conversation instead:

- The ids are unique in the conversation: a later flow goes on from the last number, also after a rest and resume.
- Each process is saved when it starts and when it ends: id, agent, task, inputs, messages sent, result or error, state,
  flow and dates (`AgentResultRecord`); no traces of its conversation.
- `list_agents` lists the finished processes of earlier flows under `earlierProcesses`; `read_agent_results`,
  `inputs` and `present_result` take their ids. They are **read-only**: `send_agent_message`, `answer_agent_question`,
  `cancel_agent` and `/cancel` refuse them with a text that says what can be done with them.
- Without a key nothing is stored and the flow numbers its processes as before.

`AddAgentCoordination()` registers an `InMemoryAgentResultStore`. `AddAgentResultStore(directory, configure)` replaces it
with a `FileAgentResultStore` (with no `directory`, with a new `InMemoryAgentResultStore`): one JSON per process in a folder per conversation, written to a temporary file and moved
into place, so a crash never leaves half a record; a file that does not parse is skipped with a warning, and the
counter is rebuilt from the records when its own file is missing. Writes go out of the session's lock, in order, and a
flow waits for them when it closes; a store that fails is logged (a warning the first time) and the flow goes on.

**Purge.** `AgentResultPurgeService` (a hosted service registered by both methods) removes the conversations whose
last activity is older than `AgentResultStoreOptions.ResultRetention` (24 hours by default), when it starts and then
every `SweepInterval` (1 hour). Activity is sliding: a flow touches its conversation when it starts, at each activation
of the principal and with each save. A host that ends conversations itself can call `RemoveConversationAsync`; a host
with sessions that expire should keep the retention at least as long as a session lives, or a later flow of a live
session finds its earlier results gone.

## Prompt templates

No instruction for a model is written in the package's code except the descriptions of the tools and the error texts
they return, which are part of each tool's contract. The rest are Markdown templates of the framework's template
system, served by `AgentPromptProvider` (an `ITemplateProvider`) and rendered by `TinyTemplateRendered`, with its
`{{ name }}` syntax. One file per text, embedded in the package under `Prompts/`: the creator's instructions
(`creator.md`) and its task for `/create-agent` (`creator-task-library.md`, `creator-task-conversation.md`), every
header and notice of the principal's wake-up message (`wake-*.md`, `no-answer-advice.md`), the input of an agent whose
question got no answer in time (`agent-no-answer.md`), the message of a skill the user called with no text
(`skill-called.md`), what
an agent launched with inputs receives (`inputs.md`, `inputs-item.md`), the blocks of messages to an agent
(`inbox-*.md`, `coordinator-message.md`), the notes about commands and plans (`note-*.md`), the texts that end a turn with a
question (`agent-question-stop.md`, `principal-question-asked.md`, `question-options.md`) and those of plans: the
confirmation question and its options (`plan-confirm-question.md`, `plan-outline-item.md`, `plan-outline-parallel.md`,
`plan-option-run.md`, `plan-option-change.md`, `plan-confirm-asked.md`), the brief before a step's task
(`plan-brief.md`) and the header of each result of a plan that ends with a parallel block (`plan-result-item.md`). `AgentPromptNames` lists the
names and, for each one, its model.

Each template is rendered with a typed model (`AgentPromptModels`: `FinishedProcess`, `Input`, `TaskWithInputs`,
`AgentQuestion`…), whose properties are its placeholders, case-insensitive (`{{ processId }}`). The engine has no loops
nor conditionals, so a list is rendered item by item with the item's template and handed to its section as
`{{ items }}`, and an optional part is a fragment template given as a value (`inputs-earlier-origin.md`,
`wake-question-still-unanswered.md`). A placeholder the model does not have throws `AgentPromptException` naming the
template, the placeholder and the properties the model has (the engine on its own would render it empty).

The values of a model are text from outside (results of agents, messages of the user, tasks): they are inserted after
the template is rendered, exactly as they are, so a `{{ ... }}` or an `@[path]` include inside an agent's result is
never interpreted. Includes written in a template itself work, relative to the override directory.

`Options.PromptsDirectory` replaces the templates **file by file**: the provider looks up `<name>.md` there first and
in the package after. The constructor loads it: a missing folder throws `DirectoryNotFoundException`, a file whose
name is not a template is ignored with a warning (logged by the step's first run, as the constructor has no logger yet), and each override is rendered once with a sample of its model, so a
wrong placeholder throws `AgentPromptException` there and not in the middle of a flow. A file is read as UTF-8, line
endings become `\n` and trailing line breaks are dropped. A file is only the body: no front matter is read.

Keep the headers of the wake-up message recognisable if you change them: the principal's prompt (yours) refers to them,
and a scripted model that parses them (as the demo's does) has to change with them.

## Requirements and limitations

**Context and prompts**
- The context must be an `LlmPipelineContext` (`RequiredContext`).
- The principal and the agents receive their input as `StepResult<string>` (the principal from activation 2 on): their
  prompts must render the input. For a `TemplateLlmStep`, use `{{ input }}`.
- That input is text of the user, of other agents and of whatever their tools read, and a prompt template runs its
  `@[path]` file include after the interpolation: an input that contains `@[path]` to an existing file gets that file
  into the prompt. Where the input is not trusted, build the user message from the input without the template
  renderer: `VerbatimInputLlmStep` of this package does it (it is the step of the creator and of every created agent), or
  override `BuildUserMessageAsync` yourself.
- Agent steps must use the context's conversation (the default of `BaseLlmStep`; not `StatelessTemplateLlmStep`):
  each process gets a conversation of its own, and that is what lets an answer continue the turn that asked it.
- A principal step belongs to one coordinator; the tools are added to the step's `Tools` in a new list, so a list the agent or
  another step holds is not changed.

**Timeouts.** The coordinator step lasts as long as the whole flow, so its own `Timeout` is infinite
(`Timeout.InfiniteTimeSpan`, set by the constructor): the default per-step timeout does not cut it, and the coordinator
bounds its own wait with `IdleTimeout`. The run is not infinite:
its timeout is the host's (`pipelineTimeout`, or `TimeoutOptions.DefaultPipelineTimeout`, 60 minutes by default), and it
cuts the flow whatever it is doing, without the controlled close. Give the run a timeout longer than the flow may last,
and an `IdleTimeout` shorter than it.
A host that wants the flow to survive the run's limit sets a **finite `Timeout` on the coordinator step**: when it
expires the coordinator drains the flow and closes it keeping its state, and the run ends suspended and resumable (see
[Rest, saved state and resuming](#rest-saved-state-and-resuming)). The drain takes as long as what is running, and the
run's limit still cuts it, so leave it room: **coordinator timeout = run timeout minus, at least, the longest step
timeout among the principal and the agents** (plus a margin for the save).
Each principal and worker activation is a step execution of its own and gets the
per-step timeout of its step (`TimeoutOptions.DefaultStepTimeout`, 10 minutes by default; raise it for long LLM turns with
tools). A question to the user waits as long as the flow is alive, unless `UserQuestionTimeout` is set; it and
`IdleTimeout` are independent, and whichever expires first acts.

**Tool-result retention.** The principal runs on the run's conversation, and the coordinator does not change how the
step compacts a turn. By default (`ToolResultRetention.Discard`) a turn's tool calls and results are not kept, so the
principal does not remember, in later activations, the process ids its launch tools returned. It still gets them,
because each completion notice names the process, its agent and its task, and `read_agent_results` can be called
again for the whole flow. With `ToolResultRetention.Summarize` the principal keeps the tool calls with a short
summary of each result, so it remembers the ids it launched. With `Summarize` on an agent, its own tools keep their
summaries (the inbox decorator forwards them).

**Concurrency.** At most `MaxConcurrentAgents` workers run at once; launches beyond it are refused, and
re-activations wait in a queue in arrival order. The processes of the user share those slots: the refusal says how many
of the running ones the user started. `MaxTotalAgents` (the principal's launches) and `MaxPrincipalActivations` bound the
flow. The session keeps the tasks it runs and the timers of the questions only while they are alive: those already
finished are dropped as the flow goes on.

**No native suspension in agents.** An agent cannot use the framework's native input requests (see
[Human in the loop](human-in-the-loop.md)). A `SuspendTool` on an agent step makes the constructor throw; the tag-based
request (`RequestUserInputTagHandler`) is not detected, and must not be used on an agent. Agents ask with `ask_user`
and `ask_coordinator`.

**The principal suspends natively.** If the principal returns a suspension and nothing is running or waiting, it is
returned as is. Otherwise a warning is logged, the principal is not activated again, waiting processes are cancelled,
the workers finish, and then the suspension is returned. Resuming the run resumes the principal's suspended turn
(the coordinator reuses the execution id and activation number of the suspended path), but the sub-agent processes of
the suspended execution are gone: a process id from before the suspension is unknown to the resumed coordinator.
An open question of the principal (`ask_user`) does not count as something waiting: the suspension is returned, and
the question is dropped.
A *pause* is not resumed: when a suspension request inside the coordinator is not taken by the principal and the run
pauses after the step, resuming the run re-runs the coordinator from scratch. Neither of the two saves the state of
the flow: that is done only by the controlled close and by the save of the principal's question.

**What outlives the run.** Sessions, processes, conversations of the agents and pending questions live in memory
while the coordinator runs. They are written to the context, and from there to the registered
`IPipelineContextStorage`, in three cases only: when the coordinator closes the flow at rest (`IdleTimeout`), when it
closes it because the step's own time limit expired (a finite `Timeout` of the coordinator step) and while a
question of the principal is open (see [Rest, saved state and resuming](#rest-saved-state-and-resuming)). A flow that
ends any other way with work in progress (the run's timeout, a cancellation, the process stopping) is not saved at
that moment. What is saved survives a restart only with a storage that does (`FilePipelineContextStorage`, or one of
your own); the default with DI, `InMemoryPipelineContextStorage`, lives as long as the process. Activations that were
waiting for a worker slot are saved only by the close with the step's time up; in the other saves they are not, and
their process is restored as interrupted.

**No YAML or designer support.** The package defines no YAML step type and nothing for the visual designer: build the
coordinator in C#.

**Failure of a worker.** A worker that fails or throws is a `Failed` process and a completion for the principal; it
does not fail the flow.

## See also

- [Human in the loop](human-in-the-loop.md): native suspension, which agents and the principal's `ask_user` do not use
- [Event System](event-system.md): subscribing by correlation id
- [LLM steps](llm-steps.md): `TemplateLlmStep` and prompts
- [Conversation](conversation.md): tool-result retention
