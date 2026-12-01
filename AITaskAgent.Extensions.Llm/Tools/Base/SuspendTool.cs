using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.LLM.Tools.Base;

/// <summary>
/// Base for a tool whose call suspends the run to ask for input (a person or another system answers).
/// The subclass turns the arguments into a <see cref="SuspensionRequest"/>, or into an error text the
/// model can correct; this base hands the request to the pipeline (<see cref="PipelineSuspension.Request"/>)
/// and tells the model the request is sent and the run pauses.
/// </summary>
/// <remarks>
/// The tool does not stop anything itself: the LLM step that ran it sees the request after the batch of
/// tool calls, saves its turn and suspends; on resume the answer reaches the model as a user message
/// after this call's result. Under a step that does not cooperate, the pipeline pauses once the step
/// has finished (see docs/guides/human-in-the-loop.md). Not registered anywhere by default.
/// </remarks>
public abstract class SuspendTool : LlmTool
{
    /// <summary>The call's result when the request was accepted: what the model reads before the pause.</summary>
    public const string RequestSentMessage =
        "Request sent. The execution is paused until the answer arrives; it will reach you as a new user message. " +
        "Do not write anything else now.";

    /// <summary>The call's result when another request of the same run is already waiting.</summary>
    public const string AlreadyPendingMessage =
        "Error: a request for input is already pending in this run, so this one was not sent. " +
        "Do not ask again: wait for the answer to the first one.";

    /// <summary>
    /// The request for this call, or an error text for the model (bad arguments) and no request.
    /// </summary>
    protected abstract Task<(SuspensionRequest? Request, string? Error)> BuildRequestAsync(
        string argumentsJson, PipelineContext context, CancellationToken cancellationToken);

    /// <inheritdoc/>
    protected sealed override async Task<string> InternalExecuteAsync(
        string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
    {
        var (request, error) = await BuildRequestAsync(argumentsJson, context, cancellationToken);
        if (request is null)
        {
            return error ?? $"Error: the arguments of '{Name}' are not valid.";
        }

        return PipelineSuspension.Request(context, request) ? RequestSentMessage : AlreadyPendingMessage;
    }
}
