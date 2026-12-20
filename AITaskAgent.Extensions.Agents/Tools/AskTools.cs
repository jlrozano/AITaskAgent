using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Diagnostics.CodeAnalysis;

namespace AITaskAgent.Agents.Tools;

/// <summary>
/// The <c>options</c> argument of the two <c>ask_user</c> tools (the principal's and the sub-agents'): 2 to 4
/// alternatives to choose from, or none for an open question. One reading and one text form, so both tools accept and
/// show the same.
/// </summary>
internal static class AskUserOptions
{
    public const int Min = 2;
    public const int Max = 4;

    /// <summary>The property of the tool's JSON schema.</summary>
    public const string SchemaProperty = """
        "options": {
              "type": "array",
              "items": { "type": "string" },
              "minItems": 2,
              "maxItems": 4,
              "description": "Optional. 2 to 4 short alternatives to choose from, when the decision is between discrete alternatives. Leave it out for an open question. The user can always answer in free text."
            }
        """;

    /// <summary>
    /// Reads the argument: left out, null or an empty array is an open question (no options). Any other shape is
    /// refused with an error text for the model.
    /// </summary>
    public static bool TryRead(JToken? raw, out List<string> options, [NotNullWhen(false)] out string? error)
    {
        options = [];
        error = null;
        if (raw is null || raw.Type == JTokenType.Null || raw is JArray { Count: 0 })
        {
            return true;
        }

        if (raw is not JArray items || items.Any(i => i.Type != JTokenType.String || string.IsNullOrWhiteSpace(i.ToString())))
        {
            error = "Error: 'options' must be an array of non-empty strings, or be left out.";
            return false;
        }

        options = [.. items.Select(i => i.ToString().Trim())];
        if (options.Count is < Min or > Max)
        {
            error = $"Error: 'options' takes {Min} to {Max} alternatives ({options.Count} given). Leave it out for an open question.";
            options = [];
            return false;
        }

        return true;
    }

    /// <summary>
    /// The options as the text that ends the asking turn lists them, after the question; empty with none. Uses the
    /// built-in template <see cref="AgentPromptNames.QuestionOptions"/>.
    /// </summary>
    public static string Render(IReadOnlyList<string> options) => Render(AgentPromptProvider.Embedded, options);

    /// <summary>The options as <see cref="Render(IReadOnlyList{string})"/> lists them, with the given templates.</summary>
    public static string Render(AgentPromptProvider templates, IReadOnlyList<string> options)
    {
        ArgumentNullException.ThrowIfNull(templates);
        ArgumentNullException.ThrowIfNull(options);
        return options.Count == 0
            ? string.Empty
            : "\n" + templates.Render(AgentPromptNames.QuestionOptions, new AgentPromptModels.ItemList(string.Join("\n", options.Select(o => "- " + o))));
    }
}

/// <summary>
/// Base of the sub-agent's two question tools. Calling one ends the sub-agent's turn: the tool records the question
/// and throws <see cref="ToolLoopStopRequestedException"/>, so the step closes its tool loop without another LLM call
/// and the worker Task ends instead of blocking while it waits. The coordinator keeps the process's conversation and
/// re-activates the same step on it with the answer as the next input message.
/// </summary>
/// <remarks>
/// Implements <see cref="ITool"/> directly rather than deriving from <c>LlmTool</c>: ending the turn is this tool's
/// normal outcome, and <c>LlmTool</c> would log it as a tool failure. The native suspension (<c>SuspendTool</c>) is not
/// used: it is per run and is refused inside branches, which is what a worker is.
/// </remarks>
public abstract class AgentAskToolBase : ITool
{
    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "question": { "type": "string", "description": "The question, complete and self-contained." }
          },
          "required": ["question"]
        }
        """;

    private const string SchemaWithOptions = $$"""
        {
          "type": "object",
          "properties": {
            "question": { "type": "string", "description": "The question, complete and self-contained." },
            {{AskUserOptions.SchemaProperty}}
          },
          "required": ["question"]
        }
        """;

    private protected AgentAskToolBase()
    {
    }

    /// <summary>Who the question goes to.</summary>
    public abstract AgentQuestionTarget Target { get; }

    /// <inheritdoc/>
    public abstract string Name { get; }

    /// <inheritdoc/>
    public abstract string Description { get; }

    /// <summary>
    /// Whether the tool takes <c>options</c> (alternatives to choose from). Only a question to the user does: the
    /// coordinator is a model, and a question to it carries its alternatives in its text.
    /// </summary>
    private protected virtual bool AcceptsOptions => false;

    /// <inheritdoc/>
    public bool IsReadOnly => false;

    /// <inheritdoc/>
    public ToolDefinition GetDefinition() => new()
    {
        Name = Name,
        Description = Description,
        ParametersJsonSchema = AcceptsOptions ? SchemaWithOptions : Schema
    };

    /// <inheritdoc/>
    public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken = default)
    {
        if (!AgentContextBinding.TryGetWorker(context, out AgentSession? session, out AgentProcess? process))
        {
            return Task.FromResult($"Error: {Name} is only available to an agent run by an agent coordinator.");
        }

        string? question;
        JToken? rawOptions;
        try
        {
            JObject arguments = JObject.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            question = arguments["question"]?.ToString();
            rawOptions = AcceptsOptions ? arguments["options"] : null;
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException)
        {
            return Task.FromResult($"Error: the arguments are not valid JSON ({ex.Message}).");
        }

        if (string.IsNullOrWhiteSpace(question))
        {
            return Task.FromResult("Error: 'question' is required.");
        }

        // A process a command of the user launched answers the user: the coordinator does not follow its work.
        if (Target == AgentQuestionTarget.Coordinator && process.CommandId != null)
        {
            return Task.FromResult($"Error: this task comes from the user, not from the coordinator; ask the user with {AgentToolNames.AskUser} if you need to.");
        }

        if (!AskUserOptions.TryRead(rawOptions, out List<string> options, out string? invalid))
        {
            return Task.FromResult(invalid);
        }

        string? stop = session.RecordQuestion(process, Target, question, options);
        return stop == null
            ? Task.FromResult("Error: this turn already asked a question; only one question per turn. Wait for its answer.")
            : throw new ToolLoopStopRequestedException(stop) { IsExpected = true };
    }
}

/// <summary>
/// <c>ask_user</c>: the sub-agent asks the user, with <c>options</c> to choose from when the alternatives are discrete;
/// its turn ends and it resumes with the user's answer, which is free text whatever was offered.
/// </summary>
public sealed class AgentAskUserTool : AgentAskToolBase
{
    /// <inheritdoc/>
    public override AgentQuestionTarget Target => AgentQuestionTarget.User;

    /// <inheritdoc/>
    public override string Name => AgentToolNames.AskUser;

    /// <inheritdoc/>
    public override string Description =>
        "Asks the user a question. Your turn ends when you call it; the answer arrives as your next message. Use it only for " +
        "something the user alone can decide and that changes your result; use options when there are discrete alternatives. " +
        "Write nothing else after calling it.";

    private protected override bool AcceptsOptions => true;
}

/// <summary><c>ask_coordinator</c>: the sub-agent asks the coordinator; its turn ends and it resumes with the answer.</summary>
public sealed class AgentAskCoordinatorTool : AgentAskToolBase
{
    /// <inheritdoc/>
    public override AgentQuestionTarget Target => AgentQuestionTarget.Coordinator;

    /// <inheritdoc/>
    public override string Name => AgentToolNames.AskCoordinator;

    /// <inheritdoc/>
    public override string Description =>
        "Asks the coordinator that gave you this task (scope, priorities, missing context). Your turn ends when you call it; " +
        "the answer arrives as your next message. Write nothing else after calling it.";
}
