using AITaskAgent.Core.Models;

namespace AITaskAgent.Core.Abstractions;

/// <summary>
/// Optional capability of a step: to be told that its time limit has expired <i>before</i> it is cancelled, while its
/// cancellation token is still alive. The timeout middleware calls it for the steps that implement it
/// (<c>StepBase</c> does); a step that does not is cancelled when its limit expires, with no call.
/// </summary>
public interface ITimeoutAware
{
    /// <summary>
    /// Called once when the step's own time limit expires (never for the pipeline's), whatever attempt the step is in.
    /// The step is still running and its token is not cancelled: it is cancelled when this method returns
    /// <c>false</c>. The limit is put off for as long as this method runs, but the caller's token (the run's) is not:
    /// when it is cancelled the step is cancelled with it, as always.
    /// </summary>
    /// <param name="context">The context the step is running on.</param>
    /// <param name="timeout">The limit that expired.</param>
    /// <param name="cancellationToken">
    /// The caller's token (the run's), not the step's: cancelled when the pipeline times out or is cancelled.
    /// </param>
    /// <returns>
    /// <c>true</c> when the step is going to end by itself: it is not cancelled, and whatever it returns (a result, a
    /// suspension, an error) is its result, not a timeout. <c>false</c> to be cancelled and reported as timed out. An
    /// exception is logged and counts as <c>false</c>.
    /// </returns>
    Task<bool> OnTimeoutAsync(PipelineContext context, TimeSpan timeout, CancellationToken cancellationToken);
}
