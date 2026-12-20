namespace AITaskAgent.LLM.Models;

/// <summary>
/// The step reached <c>BaseLlmStep.MaxToolIterations</c> while the model was still asking for tools. It is not a
/// provider failure, so the default fallback does not switch engines on it; a derived step can recognise it by type
/// in its own <c>SwitchToNextFallback</c> and choose another strategy. The conversation still holds every tool result
/// gathered so far when this error reaches the fallback.
/// </summary>
public sealed class ToolIterationLimitExceededException : InvalidOperationException
{
    /// <summary>
    /// Name of the step that reached the limit.
    /// </summary>
    public string StepName { get; }
    /// <summary>
    /// The tool-iteration limit that was reached.
    /// </summary>
    public int MaxToolIterations { get; }

    /// <summary>
    /// Creates the exception for a step that reached its tool-iteration limit.
    /// </summary>
    /// <param name="stepName">Name of the step.</param>
    /// <param name="maxToolIterations">The limit that was reached.</param>
    public ToolIterationLimitExceededException(string stepName, int maxToolIterations)
        : base($"Maximum tool iterations ({maxToolIterations}) exceeded without a final answer")
    {
        StepName = stepName;
        MaxToolIterations = maxToolIterations;
    }
}
