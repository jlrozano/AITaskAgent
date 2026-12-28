# AITaskAgent.Extensions.Agents

Agent coordination for AITaskAgent. `AgentCoordinatorStep` wraps a principal LLM step and a catalog of sub-agents (also
LLM steps). The principal launches sub-agents as background workers inside one pipeline run; each launch returns at once,
and the coordinator wakes the principal again as the workers finish. While they work, the user can post messages to the
principal, and a sub-agent can stop to ask the user or the principal a question.

## Install

```shell
dotnet add package AITaskAgent.Extensions.Agents --prerelease
```

It depends on `AITaskAgent.Extensions.Llm`.

## Minimal example

<!-- snippet: context
LlmAgent agent = null!;
IPipeline pipeline = null!;
IEventChannel eventChannel = null!;
IServiceProvider serviceProvider = null!;
-->
```csharp
using AITaskAgent.Agents;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;

// From the host: agent (an LlmAgent, ILlmAgentResolver.GetAgent), pipeline (IPipeline), eventChannel, serviceProvider.
// Prompts must render the input: tasks and notices arrive as the step input.
TemplateLlmStep<StepResult<string>, LlmStringStepResult> LlmStep(string name, string system) =>
    new(name, agent, promptTemplateString: "{{ input }}", systemTemplateString: system);

var coordinator = new AgentCoordinatorStep(
    "Coordinator",
    LlmStep("Principal", "Launch the agents the request needs, then end your turn. " +
                         "When they finish, read their results with read_agent_results and answer the user."),
    [
        new AgentCatalogEntry("researcher", "Finds and summarises sources on a topic.", LlmStep("Researcher", "You research topics.")),
        new AgentCatalogEntry("writer", "Drafts text from notes it is given.", LlmStep("Writer", "You write drafts."))
    ],
    new AgentCoordinatorOptions { WakePolicy = AgentWakePolicy.AllCompleted });

var context = new LlmPipelineContext(eventChannel, serviceProvider);   // an LlmPipelineContext is required
var result = await pipeline.ExecuteAsync("flow", [coordinator],
    new StepResult<string>(new EmptyStep(), "Compare topic A and topic B"), context,
    pipelineTimeout: TimeSpan.FromMinutes(30));
```

Run the coordinator through `IPipeline.ExecuteAsync`; called directly it returns an error result. The optional
`services.AddAgentCoordination()` registers `AgentFlowRegistry`, for agent creation an in-memory
`IConversationAgentRegistry`, and an in-memory `IAgentResultStore` with its purge hosted service.

Agents can also be Markdown files (a frontmatter with `name`, `description`, `mode`, profile, tools and skills, the
`user-invocable` and `disable-model-invocation` flags, and the system prompt as the body):
`services.AddAgentsFromDirectory("agents")` registers their `AgentCatalog`, and
`AgentCoordinatorStep.FromCatalog` builds the coordinator from it ([agent files and catalogs](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/agent-coordinator.md#agent-files-and-catalogs)).

When steps depend on each other, the principal plans them: `run_plan` takes agent steps in sequence and in parallel
(`AgentStep`, `GroupStep`, `ParallelStep`, the shape of a YAML workflow) and the coordinator runs them on the
framework's engine, each step with the results of the step before; `AgentCoordinatorOptions.PlanConfirmation` decides
whether the user confirms a plan first, and `WorkflowsDirectory` offers plans written beforehand
([plans and workflows](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/agent-coordinator.md#plans-and-workflows)).

What the user writes is read before the principal sees it: `/name args` runs a command (`/help`, `/agents`,
`/create-agent`, `/cancel`, ... or one of the host), `/name text` of a skill activates it for the principal's next turn,
`/name task` of an agent (of the catalog, created in the conversation or kept in the library) launches it directly with
that task, and its end wakes the principal like any other. A name that is several things is a command first, then a skill,
then an agent; an unknown one is answered with the nearest name. What the user may not call (`user-invocable: false`, or
a command of `AgentCoordinatorOptions.DisabledCommands`) is out of the `/` menu and refused with
`command.notUserInvocable`; an agent with `disable-model-invocation: true` is launched only by the user. An agent with
`user-invocable: false` alone is for internal use (only the principal, and `run_plan`, launch it); with both flags closed
nobody can launch it
([what the user types](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/agent-coordinator.md#what-the-user-types-commands-skills-and-agents)).

## Documentation

- [Agent coordinator](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/agent-coordinator.md)
- [LLM steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md), [Commands and skills](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/commands-and-skills.md)

License: MIT.
