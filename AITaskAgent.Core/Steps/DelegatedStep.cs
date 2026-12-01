using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;

namespace AITaskAgent.Core.Steps;

/// <summary>
/// A step that delegates its execution to a provided function.
/// Useful for simple inline transformations.
/// </summary>
/// <typeparam name="TIn">Input step result type.</typeparam>
/// <typeparam name="TOut">Output step result type.</typeparam>
/// <remarks>
/// Give the function a <see cref="CancellationToken"/> (the constructor that takes one) when it can
/// block: it is the step's token, cancelled by the step timeout and by the pipeline's. A function
/// without a token cannot be cut by the timeout.
/// </remarks>
public class DelegatedStep<TIn, TOut>(
    string name,
    Func<DelegatedStep<TIn, TOut>, TIn, PipelineContext, int, TOut?, CancellationToken, Task<TOut>> action)
    : TypedStep<TIn, TOut>(name) where TIn : IStepResult where TOut : IStepResult
{
    /// <summary>Function without a cancellation token (it cannot be cut by the step timeout).</summary>
    public DelegatedStep(
        string name,
        Func<DelegatedStep<TIn, TOut>, TIn, PipelineContext, int, TOut?, Task<TOut>> action)
        : this(name, Adapt(action))
    {
    }

    private static Func<DelegatedStep<TIn, TOut>, TIn, PipelineContext, int, TOut?, CancellationToken, Task<TOut>> Adapt(
        Func<DelegatedStep<TIn, TOut>, TIn, PipelineContext, int, TOut?, Task<TOut>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return (step, input, context, attempt, last, _) => action(step, input, context, attempt, last);
    }

    protected override async Task<TOut> ExecuteAsync(
        TIn input,
        PipelineContext context,
        int attempt,
        TOut? lastStepResult,
        CancellationToken cancellationToken)
    {
        try
        {
            return await action(this, input, context, attempt, lastStepResult, cancellationToken);
        }
        catch (Exception ex)
        {
            return CreateErrorResult($"DelegatedStep {Name} failed with error: {ex.Message}", ex);
        }
    }
}
