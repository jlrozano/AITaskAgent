using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Agents.Tools;

/// <summary>
/// <c>launch_agent</c>: the principal's launch tool for the agents beyond the catalog (of the conversation, of the
/// library), by name. Added only with agent creation on (<see cref="AgentCoordinatorOptions.Creation"/>).
/// </summary>
public sealed class LaunchNamedAgentTool : AgentCoordinatorToolBase
{
    private const string Schema = $$"""
        {
          "type": "object",
          "properties": {
            "agent": { "type": "string", "description": "The name of the agent, as list_agents shows it." },
            "task": { "type": "string", "description": "The task for the agent, complete and self-contained: it does not see your conversation." },
            {{InputsProperty}}
          },
          "required": ["agent", "task"]
        }
        """;

    internal LaunchNamedAgentTool()
    {
    }

    /// <inheritdoc/>
    public override string Name => AgentToolNames.LaunchAgent;

    /// <inheritdoc/>
    public override string Description =>
        "Launches, in the background, an agent created in this conversation or kept in the library, by its name (see " +
        AgentToolNames.ListAgents + ", which lists them with their origin, tools and skills). Returns at once with a processId, like the agent_<name> tools: " +
        "end your turn and you are told when it finishes. 'inputs' works as in those tools.";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString(Schema);

    private protected override Task<string> RunAsync(AgentSession session, JObject args) =>
        Text(args, "agent") is { } agent && Text(args, "task") is { } task
            ? session.LaunchByNameAsync(agent.Trim(), task, Ids(args["inputs"]))
            : Task.FromResult("Error: 'agent' and 'task' are required.");
}

/// <summary>Base of the agent creator's tools: they find the session and the creator's process from the worker context.</summary>
public abstract class AgentCreatorToolBase : LlmTool
{
    private protected AgentCreatorToolBase()
    {
    }

    /// <inheritdoc/>
    protected sealed override async Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
    {
        if (!AgentContextBinding.TryGetWorker(context, out AgentSession? session, out AgentProcess? process))
        {
            return $"Error: {Name} is only available to the agent creator of an agent coordinator.";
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

        return await RunAsync(session, process, args, cancellationToken);
    }

    private protected abstract Task<string> RunAsync(AgentSession session, AgentProcess process, JObject args, CancellationToken cancellationToken);
}

/// <summary><c>list_models</c>: the models, tools and skills the host lets a new agent have.</summary>
public sealed class ListModelsTool : AgentCreatorToolBase
{
    internal ListModelsTool()
    {
    }

    /// <inheritdoc/>
    public override string Name => AgentToolNames.ListModels;

    /// <inheritdoc/>
    public override string Description =>
        "Lists what a new agent may have: the profiles (a named model, the usual choice), the models (provider and model, to fix one), " +
        "the tools and the skills, each with its description. A new agent can only get what this lists.";

    /// <inheritdoc/>
    public override bool IsReadOnly => true;

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString("""{ "type": "object", "properties": {} }""");

    private protected override Task<string> RunAsync(AgentSession session, AgentProcess process, JObject args, CancellationToken cancellationToken) =>
        Task.FromResult(session.DescribeAllowed());
}

/// <summary>
/// <c>define_agent</c>: checks a new agent against what the host allows and creates it. When the user asked for it
/// with <c>/create-agent</c> it goes to the library (or, without a library, to the conversation); when the principal
/// launched the creator, it lasts the conversation.
/// </summary>
public sealed class DefineAgentTool : AgentCreatorToolBase
{
    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "description": "Lowercase letters, digits and single hyphens, for example 'contract-reviewer'." },
            "description": { "type": "string", "description": "What the agent does and when to use it, in one or two sentences." },
            "systemPrompt": { "type": "string", "description": "The agent's instructions." },
            "profile": { "type": "string", "description": "A profile of list_models: the usual way to give the agent its model. Leave provider and model out when you give one." },
            "provider": { "type": "string", "description": "Only to fix a model instead of a profile: a provider of list_models (with model)." },
            "model": { "type": "string", "description": "Only with provider: a model of that provider in list_models." },
            "tools": { "type": "array", "items": { "type": "string" }, "description": "Names of tools of list_models; empty for none." },
            "skills": { "type": "array", "items": { "type": "string" }, "description": "Names of skills of list_models; empty for none." }
          },
          "required": ["name", "description", "systemPrompt"]
        }
        """;

    internal DefineAgentTool()
    {
    }

    /// <inheritdoc/>
    public override string Name => AgentToolNames.DefineAgent;

    /// <inheritdoc/>
    public override string Description =>
        "Creates the agent you designed, after checking it against what list_models allows. On an error, fix what it says and call it again.";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString(Schema);

    private protected override Task<string> RunAsync(AgentSession session, AgentProcess process, JObject args, CancellationToken cancellationToken)
    {
        static string Field(JObject args, string name) => args[name] is JValue { Type: JTokenType.String } value ? value.ToString().Trim() : string.Empty;

        static List<string> Names(JToken? token) => token switch
        {
            JArray array => [.. array.Select(t => t.ToString().Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal)],
            JValue { Type: JTokenType.String } single when !string.IsNullOrWhiteSpace(single.ToString()) => [single.ToString().Trim()],
            _ => []
        };

        static string? Optional(JObject args, string name) => Field(args, name) is { Length: > 0 } text ? text : null;

        AgentSpecification draft = new(
            Field(args, "name"), Field(args, "description"), Field(args, "systemPrompt"), Optional(args, "provider"), Optional(args, "model"),
            Names(args["tools"]), Names(args["skills"]), AgentOrigin.Conversation, DateTimeOffset.UtcNow)
        {
            Profile = Optional(args, "profile")
        };
        return session.DefineAgentAsync(process, draft, cancellationToken);
    }
}
