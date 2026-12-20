using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Agents.Tools;

/// <summary>
/// <c>ask_user</c> of the principal: it asks the user a question and ends the principal's turn, with the question as the
/// answer of that turn. Nothing is suspended: the session keeps the question open and the coordinator's loop waits, so
/// the flow does not end while it is open, even with no process running, queued or waiting. The answer is the next user
/// message (<see cref="AgentSession.PostUserMessage"/>), which wakes the principal as any <c>[User message]</c>.
/// </summary>
/// <remarks>
/// <para>
/// It ends the turn as the question tools of the sub-agents do (<see cref="AgentAskToolBase"/>): by throwing
/// <see cref="ToolLoopStopRequestedException"/>, whose message (<see cref="Render(AgentPromptProvider, string, string, IReadOnlyList{string})"/>) becomes the turn's final answer
/// with no further call to the model, so the question stays in the principal's conversation and the answer that follows
/// makes sense. It implements <see cref="ITool"/> directly, not <c>LlmTool</c>, for the same reason: ending the turn is
/// its normal outcome, and <c>LlmTool</c> would log it as a tool failure. So it sends no tool events: only the question.
/// </para>
/// <para>
/// It has the name of the sub-agents' tool (<see cref="AgentToolNames.AskUser"/>); each is offered to a different step.
/// Like theirs, it is added only to a principal whose step answers with plain text: a typed output would fail to parse
/// the question the turn ends with.
/// </para>
/// </remarks>
public sealed class CoordinatorAskUserTool : ITool
{
    private const string Schema = $$"""
        {
          "type": "object",
          "properties": {
            "question": { "type": "string", "description": "The question, complete and self-contained, in the language of the user." },
            {{AskUserOptions.SchemaProperty}}
          },
          "required": ["question"]
        }
        """;

    internal CoordinatorAskUserTool()
    {
    }

    /// <inheritdoc/>
    public string Name => AgentToolNames.AskUser;

    /// <inheritdoc/>
    public string Description =>
        "Asks the user a question. Use it only for something the user alone can decide, and give options when the choice is " +
        "between discrete alternatives. Your turn ends when you call it, whether agents are working or not: the question is your " +
        "answer of this turn, so write nothing else after calling it. One question per turn. The answer arrives later as a " +
        "[User message]. If you are woken for something else before it arrives (an agent finished, an agent asks you), keep " +
        "managing the agents: do not take the question as answered and do not ask it again.";

    /// <inheritdoc/>
    public bool IsReadOnly => false;

    /// <inheritdoc/>
    public ToolDefinition GetDefinition() => new()
    {
        Name = Name,
        Description = Description,
        ParametersJsonSchema = Schema
    };

    /// <summary>
    /// The question as the principal's conversation keeps it (the answer of the turn the tool ended): a line that says
    /// it was asked with the tool, the question and its options.
    /// </summary>
    public static string Render(string questionId, string question, IReadOnlyList<string> options) =>
        Render(AgentPromptProvider.Embedded, questionId, question, options);

    /// <summary>
    /// The question as <see cref="Render(string, string, IReadOnlyList{string})"/> renders it, with the given templates
    /// (<see cref="AgentPromptNames.PrincipalQuestionAsked"/>).
    /// </summary>
    public static string Render(AgentPromptProvider templates, string questionId, string question, IReadOnlyList<string> options)
    {
        ArgumentNullException.ThrowIfNull(templates);
        ArgumentNullException.ThrowIfNull(options);
        return templates.Render(AgentPromptNames.PrincipalQuestionAsked,
            new AgentPromptModels.PrincipalQuestion(questionId, AgentToolNames.AskUser, question, AskUserOptions.Render(templates, options)));
    }

    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken = default)
    {
        if (!AgentContextBinding.TryGetCoordinator(context, out AgentSession? session))
        {
            return $"Error: {Name} is only available to the principal of an agent coordinator while it runs.";
        }

        string? question;
        JToken? rawOptions;
        try
        {
            JObject arguments = JObject.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            question = arguments["question"] is JValue { Type: JTokenType.String } text ? text.ToString().Trim() : null;
            rawOptions = arguments["options"];
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException)
        {
            return $"Error: the arguments are not valid JSON ({ex.Message}).";
        }

        if (string.IsNullOrWhiteSpace(question))
        {
            return "Error: 'question' is required.";
        }

        // No options, null or an empty array: an open question.
        if (!AskUserOptions.TryRead(rawOptions, out List<string> options, out string? invalid))
        {
            return invalid;
        }

        (bool asked, string text) result = await session.AskUserAsync(question, options);
        return result.asked ? throw new ToolLoopStopRequestedException(result.text) { IsExpected = true } : result.text;
    }
}
