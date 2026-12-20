using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Agents.Tools;

/// <summary>
/// <c>present_result</c> of the principal: its answer of this turn is the result of a finished process, verbatim,
/// optionally after a short <c>intro</c>, without the model writing it again. The process may be of this flow or of an
/// earlier one of the conversation (<see cref="IAgentResultStore"/>).
/// </summary>
/// <remarks>
/// <para>
/// It ends the turn as <see cref="CoordinatorAskUserTool"/> does: by throwing <see cref="ToolLoopStopRequestedException"/>,
/// whose message (the intro and the result) becomes the turn's final answer with no further call to the model. So the
/// answer is in the principal's conversation like any other, and it is the step's result when the flow ends with it.
/// The session sends <see cref="Events.AgentResultPresentedEvent"/> first, with the same text: no text of the model
/// carries it, so a client shows that event as the answer of the activation.
/// </para>
/// <para>
/// One presentation per turn, and not in a turn that asked the user (both end the turn with their text). A process that
/// has not finished, that ended without a result (failed, cancelled) or that does not exist is an error text the model
/// can act on. It is added only to a principal whose step answers with plain text, as its <c>ask_user</c>. It implements
/// <see cref="ITool"/> directly, not <c>LlmTool</c>: ending the turn is its normal outcome.
/// </para>
/// </remarks>
public sealed class PresentResultTool : ITool
{
    /// <summary>The tool's name.</summary>
    public const string ToolName = AgentToolNames.PresentResult;

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "processId": { "type": "string", "description": "The finished process whose result is your answer (of this flow or of an earlier one)." },
            "intro": { "type": "string", "description": "Optional. One or two sentences shown before the result, in the language of the user." }
          },
          "required": ["processId"]
        }
        """;

    internal PresentResultTool()
    {
    }

    /// <inheritdoc/>
    public string Name => ToolName;

    /// <inheritdoc/>
    public string Description =>
        "Delivers the result of a finished agent process to the user as your answer, verbatim and complete, optionally after a short intro. " +
        "Use it when that result is the deliverable the user asked for (a report, a draft, a document): it is shown whole, with its tables, " +
        "code and diagrams, without you copying it. Your turn ends when you call it, so write nothing else; one per turn. " +
        "It also takes a process of an earlier flow of this conversation.";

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

        string? processId;
        string? intro;
        try
        {
            JObject arguments = JObject.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            processId = arguments["processId"] is JValue { Type: JTokenType.String } id ? id.ToString().Trim() : null;
            intro = arguments["intro"] is JValue { Type: JTokenType.String } text && !string.IsNullOrWhiteSpace(text.ToString()) ? text.ToString().Trim() : null;
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException)
        {
            return $"Error: the arguments are not valid JSON ({ex.Message}).";
        }

        if (string.IsNullOrWhiteSpace(processId))
        {
            return "Error: 'processId' is required.";
        }

        (bool presented, string answer) = await session.PresentResultAsync(processId, intro);
        return presented ? throw new ToolLoopStopRequestedException(answer) { IsExpected = true } : answer;
    }
}
