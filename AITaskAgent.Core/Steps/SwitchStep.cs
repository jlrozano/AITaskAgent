using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Core.Steps;

/// <summary>
/// Generic routing step that selects the next step based on custom logic.
/// The selector function evaluates the input and returns the target step.
/// </summary>
/// <typeparam name="TIn">Input step result type.</typeparam>
/// <param name="name">Name of the step.</param>
/// <param name="selector">Function to select the next step based on input and context.</param>
public class SwitchStep<TIn>(
    string name,
    Func<TIn, PipelineContext, (IStep, IStepResult value)> selector)
    : IStep
    where TIn : IStepResult

{
    private readonly Func<TIn, PipelineContext, (IStep, IStepResult value)> _selector = selector ?? throw new ArgumentNullException(nameof(selector));
    /// <summary>Creates a switch whose target is chosen by an override of <c>SelectTargetStep</c>.</summary>
    /// <param name="name">Name of the step.</param>
    protected SwitchStep(string name) : this(name, (input, context) => (null!, null!))
    {
        _selector = SelectTargetStep;
    }

    /// <summary>Chooses the target step and the result that carries it. Subclasses that use the protected constructor must override it.</summary>
    /// <param name="input">Input of the step.</param>
    /// <param name="context">Pipeline context.</param>
    /// <returns>The target step and the result to route on.</returns>
    /// <exception cref="NotImplementedException">The base implementation, when not overridden.</exception>
    protected virtual (IStep, IStepResult value) SelectTargetStep(TIn input, PipelineContext context)
    {
        throw new NotImplementedException();
    }

    /// <summary>Name of the step, as given to the constructor.</summary>
    public string Name { get; } = name;

    Type IStep.InputType => typeof(TIn);

    // Always IStepResult: the result type depends on the route chosen at run time. It used to be overwritten with the
    // last result's type on every execution, which raced when the instance was shared and was never read after that.
    Type IStep.OutputType => typeof(IStepResult);

    /// <summary>Always null: a switch step does not support resumption.</summary>
    public IResume? Resume => null;

    async Task<IStepResult> IStep.ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
    {
        try
        {
            ILogger<SwitchStep<TIn>> logger = context.GetLogger<SwitchStep<TIn>>();

            // Execute selector to determine target step
            (IStep? targetStep, IStepResult? value) = _selector((TIn)input, context);

            // No route is an exception, not an error result: RetryMiddleware treats it as fatal (no retry).
            if (targetStep == null || value == null)
            {
                throw new InvalidOperationException("Selector returned null - no route selected");
            }

            value.NextSteps.Add(targetStep);

            // Send routing event
            await context.SendEventAsync(
                new StepRoutingEvent
                {
                    StepName = Name,
                    SelectedRoute = targetStep.Name,
                    RoutingReason = GetRoutingReason((TIn)input, targetStep),
                    CorrelationId = context.CorrelationId
                },
                cancellationToken);

            logger.LogInformation(
                "Routing to {StepName}",
                targetStep.Name);

            return value;
        }
        catch (Exception ex)
        {
            ILogger<SwitchStep<TIn>> logger = context.GetLogger<SwitchStep<TIn>>();
            logger.LogError(ex, "Selector failed in {StepName}", Name);
            throw;
        }
    }

    /// <summary>
    /// Gets the routing reason for the event.
    /// Override to provide custom reasoning.
    /// </summary>
    protected virtual string GetRoutingReason(TIn input, IStep targetStep)
    {
        return $"Selected {targetStep.Name} based on input evaluation";
    }
}
