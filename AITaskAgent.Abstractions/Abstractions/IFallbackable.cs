using AITaskAgent.Core.Models;

namespace AITaskAgent.Core.Abstractions;

/// <summary>A step that can switch to an alternative strategy (for instance another LLM engine) after a failed attempt. The retry middleware asks it before giving up on a step that failed with an exception.</summary>
public interface IFallbackable
{
    /// <summary>
    /// Moves the step to its next fallback after a failed attempt. When it does, the retry middleware restarts the step at attempt 1.
    /// </summary>
    /// <param name="error">The failed result.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="attempt">Number of the failed attempt.</param>
    /// <returns><c>true</c> when the step switched to a fallback and should run again; <c>false</c> when none is left.</returns>
    bool SwitchToNextFallback(IStepResult error, PipelineContext context, int attempt);
}