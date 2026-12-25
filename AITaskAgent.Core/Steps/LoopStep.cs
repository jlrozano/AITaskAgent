using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Attributes;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;

namespace AITaskAgent.Core.Steps;

/// <summary>
/// Executes a collection of steps in sequence repeatedly up to a maximum number of iterations.
/// Evaluates <see cref="BreakStepResult"/> to exit early.
/// </summary>
[StepTag("LoopStep")]
public class LoopStep : StepBase
{
    private readonly List<IStep> _steps = [];

    /// <summary>Parameterless constructor for YAML deserialization.</summary>
    public LoopStep() : base("LoopStep", typeof(IStepResult), typeof(IStepResult))
    {
        MaxRetries = 1;
    }

    /// <summary>Creates a loop that runs the steps on each iteration, up to <paramref name="maxIterations"/> times.</summary>
    /// <param name="name">Name of the step.</param>
    /// <param name="steps">Steps run on each iteration.</param>
    /// <param name="maxIterations">Maximum number of iterations. Defaults to 50.</param>
    public LoopStep(string name, IReadOnlyList<IStep> steps, int maxIterations = 50)
        : base(name, typeof(IStepResult), typeof(IStepResult))
    {
        ArgumentNullException.ThrowIfNull(steps);
        _steps.AddRange(steps);
        MaxIterations = maxIterations;
        MaxRetries = 1;
    }

    /// <summary>
    /// Steps to execute in each iteration.
    /// </summary>
    public List<IStep> Steps
    {
        get => _steps;
        init => _steps = value ?? [];
    }

    /// <summary>
    /// Maximum number of iterations before ending the loop naturally. Default is 50.
    /// </summary>
    public int MaxIterations { get; init; } = 50;

    /// <summary>
    /// Optional key to store the current 1-based iteration number in PipelineContext.Metadata.
    /// Useful for injecting the loop counter into LLM prompts via templates.
    /// </summary>
    public string? OutputIterationToMetadata { get; init; }

    /// <summary>
    /// Runs the steps on each iteration until one of them breaks the loop or the maximum is reached. A failed or
    /// suspended child result is returned at once.
    /// </summary>
    /// <param name="input">Input of the step.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="attempt">Attempt number.</param>
    /// <param name="lastStepResult">Result of the previous attempt, or null.</param>
    /// <param name="cancellationToken">Token of the step.</param>
    /// <returns>The value of the break, or the last iteration result when the loop is exhausted.</returns>
    protected override async Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
    {
        IStepResult currentResult = input;

        for (int i = 1; i <= MaxIterations; i++)
        {
            if (!string.IsNullOrWhiteSpace(OutputIterationToMetadata))
            {
                context.Metadata[OutputIterationToMetadata] = i;
            }

            // Path uniqueness for caching per iteration: "LoopName/Iter_1", "LoopName/Iter_2"
            context.AddPathPart($"{Name}/Iter_{i}");

            // Execute the inner steps recursively using the Pipeline's core iterator. Inside the loop a
            // BreakStepResult stops the iteration's remaining steps (see PipelineContext.LoopDepth).
            context.LoopDepth++;
            try
            {
                currentResult = await context.ExecuteStepsWithNextStepsAsync(_steps, currentResult, Name, cancellationToken);
            }
            finally
            {
                context.LoopDepth--;
            }

            context.RemovePathPart();

            // CRITICAL: If a child returned an error or HITL (IAwaitingInput),
            // bubble it up IMMEDIATELY without caching the loop. This enables "fast-forward" rehydration later.
            if (currentResult.HasError || currentResult.SuspendInfo != null)
            {
                return currentResult;
            }

            // We unwrap the BreakStepResult locally returning a standard result holding its value
            // so we don't accidentally break higher-level nested loops.
            if (currentResult is BreakStepResult)
            {
                return new StepResult<object>(this, currentResult.Value);
            }
        }

        // Loop exhausted without breaking
        await context.SendEventAsync(new AITaskAgent.Observability.Events.LoopExhaustedEvent
        {
            StepName = Name,
            LoopName = Name,
            IterationsCompleted = MaxIterations,
            MaxIterations = MaxIterations,
            CorrelationId = context.CorrelationId
        }, cancellationToken);

        return currentResult; // Max iterations reached
    }
}
