using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;

namespace AITaskAgent.LLM.Tools.Implementation;

/// <summary>
/// <c>request_user_input</c>: asks the user a question and suspends the run until the answer arrives,
/// which reaches the model as a new user message. The arguments are <see cref="UserInputRequest.Schema"/>;
/// the request carries the question as its message, the arguments as <c>DataToReview</c> and the marker
/// <see cref="UserInputRequest.Marker"/>. Not registered by default: add it to a step's tools (or to
/// <see cref="AvailableTools"/>) where asking makes sense. For providers that cannot run framework
/// tools, <see cref="Streaming.RequestUserInputTagHandler"/> takes the same body as a tag.
/// </summary>
public sealed class RequestUserInputTool : SuspendTool
{
    /// <inheritdoc/>
    public override string Name => UserInputRequest.Name;

    /// <inheritdoc/>
    public override string Description =>
        "Asks the user a question and pauses the execution: the answer arrives as a new user message. Use it only for a real " +
        "ambiguity that changes the result and that neither the request nor your tools can resolve, or before an action the user " +
        "has not explicitly asked for. Do not use it for minor details with a reasonable default (decide and say so), and do not " +
        "chain questions: group up to 4 in one call with 'questions'. Do not write the question in your text as well. After " +
        "calling it, write nothing else. kind: 'choice' (options; the default with options or questions), 'approval' " +
        "(approve/reject) or 'clarification' (free text).";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString(UserInputRequest.Schema);

    /// <inheritdoc/>
    protected override Task<(SuspensionRequest? Request, string? Error)> BuildRequestAsync(
        string argumentsJson, PipelineContext context, CancellationToken cancellationToken)
        => Task.FromResult(UserInputRequest.Parse(argumentsJson, UserInputRequest.Name));
}
