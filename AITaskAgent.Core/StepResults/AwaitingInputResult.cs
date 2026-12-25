using AITaskAgent.Core.Abstractions;

namespace AITaskAgent.Core.StepResults;

/// <summary>
/// The result a pipeline suspends with when it asks for input: what it asks for
/// (<see cref="Message"/>, also the result's value), what to look at (<c>DataToReview</c>) and,
/// when a previous response was rejected, why (<see cref="RejectionReason"/>).
/// <c>SuspendInfo</c> holds the marker. Returned by <see cref="Steps.SuspendStep"/>, by a step that
/// suspends on a <see cref="Execution.SuspensionRequest"/> (an LLM step) and by the pipeline itself
/// when it pauses between two steps on one.
/// </summary>
public sealed class AwaitingInputResult(IStep step, string? message = null) : SuspendStepResult(step, message)
{
    /// <summary>
    /// The question or reason shown to whoever answers: rendered from a <c>SuspendStep</c>'s <c>message</c>, or the
    /// <see cref="Execution.SuspensionRequest"/>'s message.
    /// </summary>
    public string? Message { get; init; } = message;

    /// <summary>
    /// Null on the first suspension. When a response did not match the schema (a <c>SuspendStep</c>'s
    /// <c>outputSchema</c>, or <see cref="ResponseSchema"/>), the run suspends again and this holds the
    /// validation errors, so the caller can ask again.
    /// </summary>
    public string? RejectionReason { get; init; }

    /// <summary>
    /// JSON Schema (as JSON text) the response must match, when the suspension came from a
    /// <see cref="Execution.SuspensionRequest"/> that set one; null otherwise (a <c>SuspendStep</c>
    /// keeps its schema on the step).
    /// </summary>
    public string? ResponseSchema { get; init; }

    /// <summary>Who asked for the input (<see cref="Execution.SuspensionRequest.RequestedBy"/>), when known.</summary>
    public string? RequestedBy { get; init; }

    /// <summary>
    /// The suspended result for <paramref name="request"/>, owned by <paramref name="step"/>, with
    /// <paramref name="rejectionReason"/> when a previous response did not match its schema.
    /// </summary>
    public static AwaitingInputResult FromRequest(IStep step, Execution.SuspensionRequest request, string? rejectionReason = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new AwaitingInputResult(step, request.Message)
        {
            SuspendInfo = request.Marker,
            DataToReview = request.DataToReview,
            ResponseSchema = request.ResponseSchema,
            RequestedBy = request.RequestedBy,
            RejectionReason = rejectionReason
        };
    }
}
