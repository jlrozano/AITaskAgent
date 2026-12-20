using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Agents.Tools;

/// <summary>
/// <c>run_plan</c> of the principal: runs a plan of agent steps (or a workflow of
/// <see cref="AgentCoordinatorOptions.WorkflowsDirectory"/> by name) as one process whose steps are processes of their
/// own, on the framework's <c>GroupStep</c> and <c>ParallelStep</c>. The plan has the shape of a YAML workflow: its
/// <c>steps</c> run in sequence; a step is an <c>AgentStep</c> (<c>agent</c>, <c>task</c>), a <c>GroupStep</c>
/// (<c>steps</c>) or a <c>ParallelStep</c> (<c>branches</c>); any other type is refused with an error text.
/// </summary>
/// <remarks>
/// When the user has to confirm the plan first (<see cref="AgentCoordinatorOptions.PlanConfirmation"/>), the tool asks
/// with the principal's own question and ends the turn as <see cref="CoordinatorAskUserTool"/> does, by throwing
/// <see cref="ToolLoopStopRequestedException"/>; otherwise it starts the plan and returns at once. It implements
/// <see cref="ITool"/> directly for that reason.
/// </remarks>
public sealed class RunPlanTool : ITool
{
    private const string StepProperties = """
        "type": { "type": "string", "enum": ["AgentStep", "GroupStep", "ParallelStep"] },
                  "id": { "type": "string", "description": "Optional short id of the step (letters, digits, '-', '_')." },
                  "agent": { "type": "string", "description": "AgentStep: the name of the agent." },
                  "task": { "type": "string", "description": "AgentStep: the task, complete and self-contained." },
                  "steps": { "type": "array", "items": { "type": "object" }, "description": "GroupStep: its steps, in sequence (each an object of this same shape)." },
                  "branches": { "type": "array", "items": { "type": "object" }, "description": "ParallelStep: its branches, at the same time (each an object of this same shape)." }
        """;

    private const string Schema = $$"""
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "description": "What the plan produces, in one line, in the language of the user." },
            "steps": {
              "type": "array",
              "description": "The steps, in sequence. Leave it out to run a workflow by name.",
              "items": {
                "type": "object",
                "properties": {
                  {{StepProperties}}
                },
                "required": ["type"]
              }
            },
            "workflow": { "type": "string", "description": "The name of a workflow to run instead of 'steps'." },
            "brief": { "type": "string", "description": "Optional. What every step must know (topic, audience, tone, criteria): each agent receives it before its own task." },
            "inputs": { "type": "array", "items": { "type": "string" }, "description": "Optional. Ids of finished processes whose results the first steps receive." }
          },
          "required": ["title"]
        }
        """;

    private readonly AgentCoordinatorStep _coordinator;

    internal RunPlanTool(AgentCoordinatorStep coordinator)
    {
        _coordinator = coordinator;
    }

    /// <inheritdoc/>
    public string Name => AgentToolNames.RunPlan;

    /// <inheritdoc/>
    public string Description
    {
        get
        {
            string description =
                "Runs a plan of agent steps in the background and returns its processId (p-N). The coordinator runs the steps itself, " +
                "in order: each step receives as inputs the results of the step before it (of every branch of a parallel block), the " +
                "first steps receive 'inputs', and the plan's result is that of its last step. You are told once, when the whole plan " +
                "has finished; read or present its result as any process's. Shape: 'steps' run in sequence; a step is " +
                "{\"type\":\"AgentStep\",\"agent\":\"<name>\",\"task\":\"...\"}, {\"type\":\"ParallelStep\",\"branches\":[steps]} " +
                "(at the same time) or {\"type\":\"GroupStep\",\"steps\":[steps]} (in sequence, inside a branch); no other type. " +
                "Each agent step is a process of its own (p-N.1, p-N.2...) that may ask the user or you; " +
                AgentToolNames.Cancel + " on the plan stops all of it, and a step that fails stops the rest.";
            description += _coordinator.PlanConfirmation switch
            {
                PlanConfirmation.Always => " The user confirms every plan before it runs: your turn ends when you call it.",
                PlanConfirmation.MultiStep => " The user confirms a plan of more than one agent step before it runs: then your turn ends when you call it.",
                _ => string.Empty
            };

            IReadOnlyList<AgentWorkflow> workflows = _coordinator.GetWorkflows(_coordinator.WorkflowLogger);
            if (workflows.Count > 0)
            {
                description += " Workflows you can run by name ('workflow'): " +
                    string.Join("; ", workflows.Select(w => w.Description.Length > 0 ? $"{w.Name} ({w.Description})" : w.Name)) + ".";
            }

            return description;
        }
    }

    /// <inheritdoc/>
    public bool IsReadOnly => false;

    /// <inheritdoc/>
    public ToolDefinition GetDefinition() => new()
    {
        Name = Name,
        Description = Description,
        ParametersJsonSchema = Schema
    };

    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken = default)
    {
        if (!AgentContextBinding.TryGetCoordinator(context, out AgentSession? session))
        {
            return $"Error: {Name} is only available to the principal of an agent coordinator while it runs.";
        }

        JObject arguments;
        try
        {
            arguments = string.IsNullOrWhiteSpace(argumentsJson) ? [] : JObject.Parse(argumentsJson);
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException)
        {
            return $"Error: the arguments are not valid JSON ({ex.Message}).";
        }

        (bool endsTurn, string text) = await session.RunPlanFromToolAsync(arguments);
        return endsTurn ? throw new ToolLoopStopRequestedException(text) { IsExpected = true } : text;
    }
}
