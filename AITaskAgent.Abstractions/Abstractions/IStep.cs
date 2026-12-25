using AITaskAgent.Core.Models;

namespace AITaskAgent.Core.Abstractions;

/// <summary>
/// Represents a step in the pipeline execution.
/// </summary>
public interface IStep
{
    /// <summary>Gets the step name for observability.</summary>
    string Name { get; }

    /// <summary>
    /// Gets the resume capability for this step, or null. A step whose result carries <c>SuspendInfo</c> while this is
    /// null makes the pipeline throw <see cref="InvalidOperationException"/>.
    /// </summary>
    IResume? Resume { get; }
    /// <summary>
    /// Gets the total number of attempts allowed for the step (1 = a single attempt, no retries).
    /// Values of 0 or less count as 1: the step always runs at least once.
    /// </summary>
    int MaxRetries => 1;
    /// <summary>
    /// Gets the number of milliseconds to wait between retry attempts.
    /// </summary>
    /// <remarks>
    /// Applied by the retry middleware before each retry (never before the first attempt nor
    /// after a fallback switch). A value of 0 or less disables the wait. The wait counts against
    /// the step timeout.
    /// The name has a typo ("Miilliseconds"); it is kept to avoid breaking implementers and will
    /// be renamed to <c>MillisecondsBetweenRetries</c> in a release with breaking changes.
    /// </remarks>
    int MiillisecondsBetweenRetries => 100;
    /// <summary>
    /// Optional timeout for this step's execution.
    /// If null, uses Pipeline.DefaultStepTimeout.
    /// </summary>
    TimeSpan? Timeout => null;
    /// <summary>
    /// Context type this step needs (a <see cref="PipelineContext"/> subtype), or null when the
    /// base context is enough.
    /// </summary>
    /// <remarks>
    /// The pipeline checks it before running anything, through the composite steps whose children
    /// it can enumerate, and again right before each step runs (which covers steps added at run
    /// time through <c>NextSteps</c>), so a mismatch fails with the step's name instead of an
    /// invalid cast halfway through the run.
    /// </remarks>
    Type? RequiredContext => null;
    /// <summary>Executes the step with the given input and execution context.</summary>
    Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken);
    /// <summary>
    /// Performs finalization logic once the step is done with all its attempts (success or final failure).
    /// </summary>
    /// <param name="input">This step's final result: its output, or the last error. Despite the name, not the
    /// previous step's result. Cannot be null.</param>
    /// <param name="context">The pipeline context that provides information and services for the current operation. Cannot be null.</param>
    /// <param name="cancellationToken">A token that can be used to request cancellation of the asynchronous operation.</param>
    /// <returns>A task that represents the asynchronous finalization operation.</returns>
    Task FinalizeAsync(IStepResult input, PipelineContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    /// <summary>
    /// Asynchronously validates the specified step result within the given pipeline context.
    /// </summary>
    /// <param name="result">The step result to validate. Cannot be null.</param>
    /// <param name="context">The pipeline context in which the validation is performed. Cannot be null.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the validation operation.</param>
    /// <returns>A task that represents the asynchronous validation operation. The result contains a boolean indicating whether
    /// the step result is valid, and a string describing the error if validation fails; otherwise, null.</returns>
    Task<(bool IsValid, string? Error)> ValidateAsync(IStepResult result, PipelineContext context, CancellationToken cancellationToken) => Task.FromResult((true, (string?)null));
    /// <summary>Gets the expected input type for this step.</summary>
    Type InputType { get; }

    /// <summary>Gets the expected output type for this step.</summary>
    Type OutputType { get; }
}

/// <summary>
/// A step whose input and output result types are fixed. The untyped <c>ExecuteAsync</c> checks the runtime types of the input and
/// of the previous result against <typeparamref name="TIn"/> and <typeparamref name="TOut"/> and then calls the typed one.
/// </summary>
/// <typeparam name="TIn">Type of the result the step receives.</typeparam>
/// <typeparam name="TOut">Type of the result the step produces.</typeparam>
public interface IStep<TIn, TOut> : IStep
    where TIn : IStepResult
    where TOut : IStepResult
{

    async Task<IStepResult> IStep.ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
    {
        // Two checks, two messages: a previous result of the wrong type used to be reported as a wrong input.
        return !input.GetType().IsAssignableTo(typeof(TIn))
            ? throw new InvalidOperationException(
                $"Step '{Name}' expected input type '{typeof(TIn).Name}' " +
                $"but received '{input.GetType().Name}'.")
            : !(lastStepResult?.GetType().IsAssignableTo(typeof(TOut)) ?? true)
                ? throw new InvalidOperationException(
                    $"Step '{Name}' received a previous result of type '{lastStepResult!.GetType().Name}'" +
                    $"that is not the expected output type '{typeof(TOut).Name}' (the input is not the problem).")
                : await ExecuteAsync((TIn)input, context, attempt, (TOut?)lastStepResult, cancellationToken);

    }
    /// <summary>Executes the step with the given typed input and execution context.</summary>
    Task<TOut> ExecuteAsync(TIn input, PipelineContext context, int Attempt, TOut? lastStepResult, CancellationToken cancellationToken);

    /// <summary>The input type of the step, <typeparamref name="TIn"/>.</summary>
    new Type InputType => typeof(TIn);
    /// <summary>The output type of the step, <typeparamref name="TOut"/>.</summary>
    new Type OutputType => typeof(TOut);
}



