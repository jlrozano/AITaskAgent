using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Agents.Tools;

/// <summary>
/// Base of the tools the coordinator adds to its principal. Each one finds the session from the context it receives
/// (the coordinator's own), so one principal step can serve concurrent flows; outside a coordinator it answers with
/// an error text instead of failing. Arguments that do not parse are an error text too: the model can correct them.
/// </summary>
public abstract class AgentCoordinatorToolBase : LlmTool
{
    private protected AgentCoordinatorToolBase()
    {
    }

    /// <inheritdoc/>
    protected sealed override async Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
    {
        if (!AgentContextBinding.TryGetCoordinator(context, out AgentSession? session))
        {
            return $"Error: {Name} is only available to the principal of an agent coordinator while it runs.";
        }

        JObject args;
        try
        {
            args = string.IsNullOrWhiteSpace(argumentsJson) ? [] : JObject.Parse(argumentsJson);
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException)
        {
            return $"Error: the arguments are not valid JSON ({ex.Message}).";
        }

        return await RunAsync(session, args);
    }

    private protected abstract Task<string> RunAsync(AgentSession session, JObject args);

    private protected static string? Text(JObject args, string name) =>
        args[name] is { Type: not JTokenType.Null } token && !string.IsNullOrWhiteSpace(token.ToString()) ? token.ToString() : null;

    /// <summary>A list of process ids: an array of texts, or a single text; empty ones are left out.</summary>
    private protected static List<string> Ids(JToken? token) => token switch
    {
        JArray array => [.. array.Select(t => t.ToString().Trim()).Where(s => s.Length > 0)],
        JValue single when !string.IsNullOrWhiteSpace(single.ToString()) => [single.ToString().Trim()],
        _ => []
    };

    /// <summary>The schema property of <c>inputs</c>, shared by the launch tools.</summary>
    internal const string InputsProperty = """
        "inputs": { "type": "array", "items": { "type": "string" }, "description": "Optional. Ids of finished processes (of this flow or of earlier ones of the conversation) whose results the agent needs: the coordinator hands them to it verbatim after the task, so do not copy them into the task." }
        """;
}

/// <summary>
/// Launches one catalog agent; one instance per agent, named <see cref="AgentCatalogEntry.ToolName"/>. Its description
/// names the agent's own tools and skills; <c>inputs</c> hands it the results of finished processes, verbatim.
/// </summary>
public sealed class LaunchAgentTool : AgentCoordinatorToolBase
{
    private const string Schema = $$"""
        {
          "type": "object",
          "properties": {
            "task": { "type": "string", "description": "The task for the agent, complete and self-contained: it does not see your conversation." },
            {{InputsProperty}}
          },
          "required": ["task"]
        }
        """;

    private readonly AgentCoordinatorStep _coordinator;

    internal LaunchAgentTool(AgentCatalogEntry agent, AgentCoordinatorStep coordinator)
    {
        Agent = agent;
        _coordinator = coordinator;
    }

    /// <summary>The agent this tool launches.</summary>
    public AgentCatalogEntry Agent { get; }

    /// <inheritdoc/>
    public override string Name => Agent.ToolName;

    /// <inheritdoc/>
    public override string Description
    {
        get
        {
            (IReadOnlyList<string> tools, IReadOnlyList<string> skills) = _coordinator.CapabilitiesOf(Agent.Step);
            return $"Launches the agent '{Agent.Name}' in the background: {Agent.Description} {_coordinator.CapabilitiesText(tools, skills)} " +
                "Returns at once with a processId; it never waits for the agent. You may launch several agents, then end your turn: " +
                "you are told when each one finishes and read its result with " + AgentToolNames.ReadResults + ".";
        }
    }

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString(Schema);

    private protected override Task<string> RunAsync(AgentSession session, JObject args) =>
        Text(args, "task") is { } task ? session.LaunchAsync(Agent, task, Ids(args["inputs"])) : Task.FromResult("Error: 'task' is required.");
}

/// <summary><c>read_agent_results</c>: the results of one or several processes, available for the whole flow.</summary>
public sealed class ReadAgentResultsTool : AgentCoordinatorToolBase
{
    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "processIds": { "type": "array", "items": { "type": "string" }, "description": "Ids of the processes to read." }
          },
          "required": ["processIds"]
        }
        """;

    internal ReadAgentResultsTool()
    {
    }

    /// <inheritdoc/>
    public override string Name => AgentToolNames.ReadResults;

    /// <inheritdoc/>
    public override string Description =>
        "Reads the results (or errors, or current state) of one or several agent processes by id, with each one's task and, under messagesSent, " +
        "what you sent it afterwards with " + AgentToolNames.SendMessage + ". It also reads the finished processes of earlier flows of this " +
        "conversation (" + AgentToolNames.ListAgents + " lists them), marked as such and read-only.";

    /// <inheritdoc/>
    public override bool IsReadOnly => true;

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString(Schema);

    private protected override Task<string> RunAsync(AgentSession session, JObject args)
    {
        List<string> ids = Ids(args["processIds"]);
        return ids.Count == 0 ? Task.FromResult("Error: 'processIds' must list at least one process id.") : session.ReadResultsAsync(ids);
    }
}

/// <summary><c>list_agents</c>: the catalog and every process of the flow with its state.</summary>
public sealed class ListAgentsTool : AgentCoordinatorToolBase
{
    internal ListAgentsTool()
    {
    }

    /// <inheritdoc/>
    public override string Name => AgentToolNames.ListAgents;

    /// <inheritdoc/>
    public override string Description =>
        "Lists the agents you can launch, with the tools and skills of each one and those every agent has (with agent creation on, also those created " +
        "in this conversation and those of the library, with their origin); every agent process of this flow with its state and pending question, if any; " +
        "and, under earlierProcesses, the finished processes of earlier flows of this conversation, whose results you can still read, present or pass as inputs.";

    /// <inheritdoc/>
    public override bool IsReadOnly => true;

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString("""{ "type": "object", "properties": {} }""");

    private protected override Task<string> RunAsync(AgentSession session, JObject args) => session.ListAgentsAsync();
}

/// <summary><c>send_agent_message</c>: queues a message for a running process.</summary>
public sealed class SendAgentMessageTool : AgentCoordinatorToolBase
{
    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "processId": { "type": "string" },
            "message": { "type": "string", "description": "What the agent should know or change." }
          },
          "required": ["processId", "message"]
        }
        """;

    internal SendAgentMessageTool()
    {
    }

    /// <inheritdoc/>
    public override string Name => AgentToolNames.SendMessage;

    /// <inheritdoc/>
    public override string Description =>
        "Sends a message to an agent process. A running one receives it with its next tool result, or as its next input if its turn " +
        "ends first; a completed one continues on its own conversation with the message, and you are told when it finishes again.";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString(Schema);

    private protected override Task<string> RunAsync(AgentSession session, JObject args) =>
        Text(args, "processId") is { } id && Text(args, "message") is { } message
            ? session.SendMessageAsync(id.Trim(), message)
            : Task.FromResult("Error: 'processId' and 'message' are required.");
}

/// <summary>
/// <c>cancel_agent</c>: stops a process of this flow the principal launched, by its id or by the name of its agent (when
/// that agent has a single live process), with an optional reason. It is the cancel of <c>/cancel</c>: what the process
/// did is kept and its interrupted turn leaves nothing in its conversation. The answer says whether it was stopped, did
/// not exist, had already finished, or the name was ambiguous (with the candidates, to choose by id).
/// </summary>
public sealed class CancelAgentTool : AgentCoordinatorToolBase
{
    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "processId": { "type": "string", "description": "The process to stop (p-N). Takes precedence over 'agent'." },
            "agent": { "type": "string", "description": "The name of the agent whose live process to stop, when it has only one." },
            "reason": { "type": "string", "description": "Why it is stopped (optional); kept as the error the process ends with." }
          }
        }
        """;

    internal CancelAgentTool()
    {
    }

    /// <inheritdoc/>
    public override string Name => AgentToolNames.Cancel;

    /// <inheritdoc/>
    public override string Description =>
        "Stops an agent process of this flow that is running, queued or waiting for an answer: by processId, or by agent name when that " +
        "agent has a single live process (several: you get the candidates and choose by id). Use it when the user asks you to stop, " +
        "cancel or halt an agent or its work. What it already did is kept; you are not woken when it stops.";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString(Schema);

    private protected override Task<string> RunAsync(AgentSession session, JObject args) =>
        Text(args, "processId") is null && Text(args, "agent") is null
            ? Task.FromResult("Error: 'processId' or 'agent' is required.")
            : session.CancelAsync(Text(args, "processId")?.Trim(), Text(args, "agent"), Text(args, "reason"));
}

/// <summary><c>answer_agent_question</c>: answers a question a process addressed to the coordinator.</summary>
public sealed class AnswerAgentQuestionTool : AgentCoordinatorToolBase
{
    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "processId": { "type": "string" },
            "questionId": { "type": "string" },
            "answer": { "type": "string" }
          },
          "required": ["processId", "questionId", "answer"]
        }
        """;

    internal AnswerAgentQuestionTool()
    {
    }

    /// <inheritdoc/>
    public override string Name => AgentToolNames.AnswerQuestion;

    /// <inheritdoc/>
    public override string Description =>
        "Answers the question an agent process asked you (" + AgentToolNames.AskCoordinator + "); the process continues with your answer. " +
        "Questions addressed to the user are answered by the user, not here.";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString(Schema);

    private protected override Task<string> RunAsync(AgentSession session, JObject args) =>
        Text(args, "processId") is { } id && Text(args, "questionId") is { } questionId && args["answer"] is { } answer
            ? session.AnswerFromCoordinatorAsync(id.Trim(), questionId, answer.ToString())
            : Task.FromResult("Error: 'processId', 'questionId' and 'answer' are required.");
}
