using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Core.Steps;

/// <summary>
/// A deterministic step that executes a side effect.
/// </summary>
/// <typeparam name="TIn">The type of the input and output.</typeparam>
/// <remarks>
/// Give the action a <see cref="CancellationToken"/> (the constructor that takes one) when it can
/// block: it is the step's token, cancelled by the step timeout and by the pipeline's. An action
/// without a token cannot be cut by the timeout. A fire-and-forget action gets
/// <see cref="CancellationToken.None"/>: it outlives the step by design.
/// </remarks>
public sealed class ActionStep<TIn>(string name,
    Func<TIn, PipelineContext, int, ActionResult?, CancellationToken, Task> action,
    bool fireAndForget = false)
    : TypedStep<TIn, ActionResult>(name) where TIn : IStepResult
{
    /// <summary>Action without a cancellation token (it cannot be cut by the step timeout).</summary>
    public ActionStep(string name,
        Func<TIn, PipelineContext, int, ActionResult?, Task> action,
        bool fireAndForget = false)
        : this(name, Adapt(action), fireAndForget)
    {
    }

    private static Func<TIn, PipelineContext, int, ActionResult?, CancellationToken, Task> Adapt(
        Func<TIn, PipelineContext, int, ActionResult?, Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return (input, context, attempt, last, _) => action(input, context, attempt, last);
    }

    /// <summary>
    /// Runs the action, or starts it in the background when fire-and-forget, and returns a success result.
    /// </summary>
    /// <param name="input">Input of the step.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="Attempt">Attempt number.</param>
    /// <param name="LastStepResult">Result of the previous attempt, or null.</param>
    /// <param name="cancellationToken">Token of the step.</param>
    protected override async Task<ActionResult> ExecuteAsync(TIn input, PipelineContext context, int Attempt, ActionResult? LastStepResult, CancellationToken cancellationToken)
    {
        if (fireAndForget)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await action(input, context, 1, null, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Error executing Fire-and-Forget ActionStep {StepName}", Name);
                }
            }, cancellationToken);
            return ActionResult.FromSuccessMessage(this, $"Fire-and-Forget ActionStep {Name} success.");
        }
        else
        {
            try
            {
                await action(input, context, Attempt, LastStepResult, cancellationToken);
                return ActionResult.FromSuccessMessage(this, $"The action {Name} was executed successfully");
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error executing ActionStep {StepName}", Name);
                return ActionResult.FromExceptionAction(this, ex, $"The action {Name} failed with error: {ex.Message}");
            }
        }
    }
}
