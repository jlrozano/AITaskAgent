using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Core.Execution;

/// <summary>
/// What a piece of code asks for when it wants the run to stop and wait for an answer: the data of a
/// suspension, before any step has turned it into one. See <see cref="PipelineSuspension"/>.
/// </summary>
/// <remarks>
/// Plain data on purpose: a pending request (and the request a paused run waits on) lives in
/// <see cref="PipelineContext.Metadata"/>, so a context storage persists it with the run. Anything put
/// in <see cref="DataToReview"/> must therefore survive JSON, and after a restore it comes back as
/// JSON (<c>JToken</c>) rather than as the object that was stored.
/// </remarks>
public sealed class SuspensionRequest
{
    /// <summary>Marker used when <see cref="Marker"/> is not set; the same one <c>SuspendStep</c> uses.</summary>
    public const string DefaultMarker = "awaiting-input";

    /// <summary>Question or reason shown to whoever answers.</summary>
    public string? Message { get; init; }

    /// <summary>What to look at before answering (shown as <c>DataToReview</c> of the suspended result).</summary>
    public object? DataToReview { get; init; }

    /// <summary>The <c>SuspendInfo</c> of the suspended result: tells the host what kind of wait this is.</summary>
    public string Marker { get; init; } = DefaultMarker;

    /// <summary>
    /// Optional JSON Schema (as JSON text) the answer must match. Text rather than a schema object
    /// because it is persisted with the run. An answer that does not match does not fail the run: the
    /// run suspends again with the errors in <c>AwaitingInputResult.RejectionReason</c>.
    /// </summary>
    public string? ResponseSchema { get; init; }

    /// <summary>Who asked (a tool, a tag, a step name): informative, for logs and for the host.</summary>
    public string? RequestedBy { get; init; }
}

/// <summary>
/// Asking a running pipeline to suspend from any code that holds its <see cref="PipelineContext"/>:
/// a tool, a tag handler, a step, a hook. The request is not a suspension yet; the pipeline turns it
/// into one when the current step returns (see docs/guides/human-in-the-loop.md):
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A step that cooperates (<c>BaseLlmStep</c>) sees the request through <see cref="ShouldSuspend"/>,
/// takes it with <see cref="TryTakeRequest"/> and returns a suspended result itself; on resume that same
/// step runs again with the answer.</item>
/// <item>A step that knows nothing about it finishes normally: the pipeline caches its result as completed
/// and pauses before the next step. On resume the run continues with the next step, and the answer is
/// readable with <see cref="TryGetResponse"/> until the next suspension.</item>
/// </list>
/// Only one request can be pending per run: the first one wins. Every key is scoped by
/// <see cref="PipelineContext.CorrelationId"/>, like the rest of the resume state in <see cref="PipelineResume"/>.
/// Inside a <c>ParallelStep</c> branch nothing turns the request into a suspension (branches share the
/// metadata and a branch suspension is not propagated): it waits until the parallel step has finished,
/// and the run pauses after it.
/// </remarks>
public static class PipelineSuspension
{
    /// <summary>Key of the request waiting to become a suspension.</summary>
    internal static string RequestKey(PipelineContext context) =>
        $"__suspension_request_{context.CorrelationId}__";

    /// <summary>Key of the request a paused run (one that stopped between two steps) is waiting on.</summary>
    internal static string PausedRequestKey(PipelineContext context) =>
        $"__suspension_paused_{context.CorrelationId}__";

    /// <summary>Key of the answer to the last pause, readable until the next suspension.</summary>
    internal static string ResponseKey(PipelineContext context) =>
        $"__suspension_response_{context.CorrelationId}__";

    /// <summary>
    /// Asks the run to suspend. Returns false, and logs a warning, when another request is already
    /// pending: the first one wins, so two tools of the same batch cannot ask two different questions
    /// with only one answer to come.
    /// </summary>
    public static bool Request(PipelineContext context, SuspensionRequest request)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);

        if (context.Metadata.TryAdd(RequestKey(context), request))
        {
            return true;
        }

        context.GetLogger(typeof(PipelineSuspension)).LogWarning(
            "Suspension request from {RequestedBy} ignored: another request is already pending (CorrelationId: {CorrelationId})",
            request.RequestedBy ?? "(unknown)", context.CorrelationId);
        return false;
    }

    /// <summary>The pending request, if any, without taking it.</summary>
    public static bool TryGetPendingRequest(PipelineContext context, out SuspensionRequest? request)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Metadata.TryGetValue(RequestKey(context), out object? value) && value is SuspensionRequest pending)
        {
            request = pending;
            return true;
        }

        request = null;
        return false;
    }

    /// <summary>
    /// True when a request is pending and the step running under <paramref name="context"/> may answer
    /// it by suspending. False inside a <c>ParallelStep</c> branch: there the request waits for the
    /// parallel step to finish, because a branch suspension would be lost.
    /// </summary>
    public static bool ShouldSuspend(PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.BranchName is null && context.Metadata.ContainsKey(RequestKey(context));
    }

    /// <summary>
    /// Takes the pending request, for a step about to suspend because of it. Same conditions as
    /// <see cref="ShouldSuspend"/>; atomic, so two callers never both get it.
    /// </summary>
    public static bool TryTakeRequest(PipelineContext context, out SuspensionRequest? request)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.BranchName is null
            && context.Metadata.TryRemove(RequestKey(context), out object? value)
            && value is SuspensionRequest taken)
        {
            request = taken;
            return true;
        }

        request = null;
        return false;
    }

    /// <summary>
    /// After a run that paused between two steps is resumed: the input it was resumed with (the
    /// answer). Visible from the resume on, to every later step, until the run suspends again; false
    /// otherwise. A step that suspended itself gets its answer through
    /// <see cref="PipelineResume.TryGetResumeResponse"/> instead.
    /// </summary>
    public static bool TryGetResponse(PipelineContext context, out IStepResult? response)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Metadata.TryGetValue(ResponseKey(context), out object? value) && value is IStepResult result)
        {
            response = result;
            return true;
        }

        response = null;
        return false;
    }

    /// <summary>The request a paused run is waiting on, or null when the run is not paused between steps.</summary>
    public static SuspensionRequest? GetPausedRequest(PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Metadata.TryGetValue(PausedRequestKey(context), out object? value) ? value as SuspensionRequest : null;
    }

    /// <summary>
    /// Checks <paramref name="response"/> against the request's <see cref="SuspensionRequest.ResponseSchema"/>
    /// the way <c>SuspendStep</c> checks its own: a <c>JToken</c> is taken as is, a string is a JSON
    /// string, any other object is converted to JSON. Returns null when it matches (or there is no
    /// schema), or the validation errors. A schema that is not valid JSON Schema accepts any response,
    /// with a warning: the person answering cannot fix it.
    /// </summary>
    public static async Task<string?> GetRejectionReasonAsync(SuspensionRequest request, object? response, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ResponseSchema))
        {
            return null;
        }

        NJsonSchema.JsonSchema schema;
        try
        {
            schema = await NJsonSchema.JsonSchema.FromJsonAsync(request.ResponseSchema);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "The response schema of the suspension request from {RequestedBy} is not valid; the response is accepted unchecked",
                request.RequestedBy ?? "(unknown)");
            return null;
        }

        Newtonsoft.Json.Linq.JToken value = response switch
        {
            null => Newtonsoft.Json.Linq.JValue.CreateNull(),
            Newtonsoft.Json.Linq.JToken token => token,
            _ => Newtonsoft.Json.Linq.JToken.FromObject(response)
        };
        (bool isValid, string? error) = StepResults.JsonStepResult.Validate(value, schema);
        return isValid ? null : error ?? "The response does not match the requested schema.";
    }

    /// <summary>
    /// Called by the pipeline whenever the run becomes suspended, whichever way: the request (if any)
    /// has been turned into that suspension, and the answer to the previous pause stops being visible.
    /// A branch leaves the pending request alone: it belongs to the run, not to the branch.
    /// </summary>
    internal static void ClearOnSuspension(PipelineContext context)
    {
        context.Metadata.TryRemove(ResponseKey(context), out _);
        if (context.BranchName is null)
        {
            context.Metadata.TryRemove(RequestKey(context), out _);
        }
    }

    /// <summary>Drops a request nobody turned into a suspension (the step that was running failed).</summary>
    internal static void DiscardPendingRequest(PipelineContext context, ILogger logger)
    {
        if (context.BranchName is null
            && context.Metadata.TryRemove(RequestKey(context), out object? value)
            && value is SuspensionRequest request)
        {
            logger.LogWarning(
                "Suspension request from {RequestedBy} discarded: the step that was running failed (CorrelationId: {CorrelationId})",
                request.RequestedBy ?? "(unknown)", context.CorrelationId);
        }
    }
}
