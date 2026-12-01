using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Abstractions;
using System.Runtime.CompilerServices;

namespace OddAgent;

/// <summary>
/// A run went over its cost cap. It travels as the <c>OriginalException</c> of the error result the guard returns, so a host maps it
/// by type: <c>result.Error?.OriginalException is CostLimitExceededException</c> (<see cref="OddRuntime.RunAsync"/> puts it back when a composite step dropped it).
/// </summary>
public sealed class CostLimitExceededException(decimal spentUsd, decimal limitUsd, string stepName)
    : Exception(string.Format(
        System.Globalization.CultureInfo.InvariantCulture,
        "Cost cap exceeded: {0:0.####} USD spent of {1:0.####} USD allowed (stopped at step '{2}').", spentUsd, limitUsd, stepName))
{
    /// <summary>Cost accumulated by the run when it was stopped (USD).</summary>
    public decimal SpentUsd { get; } = spentUsd;

    /// <summary>The cap (USD).</summary>
    public decimal LimitUsd { get; } = limitUsd;

    /// <summary>Step at which the run was stopped.</summary>
    public string StepName { get; } = stepName;
}

/// <summary>
/// Adds up the <c>CostUsd</c> of the LLM steps of a run and stops the run when the sum goes over the cap.
/// </summary>
/// <remarks>
/// <para><b>Why a middleware is enough.</b> The framework prices every LLM call in <c>BaseLlmStep</c> and leaves the total of the step in
/// <see cref="ILlmStepResult.CostUsd"/> of its result, which a middleware sees right after <c>next()</c> (tool-loop calls of one step are
/// already summed there). An event subscriber would see each call (<c>LlmResponseEvent.CostUsd</c>) but events are delivered asynchronously
/// through a channel, so the check could miss the last call and the cut would not be deterministic.</para>
/// <para><b>Per run, not per process.</b> <c>PipelineMiddlewareRegistry</c> is process-wide, so one instance (<see cref="Instance"/>) serves
/// every run and keeps no state: the cap and the total live in the run's <see cref="PipelineContext.Metadata"/> (<see cref="OddContextKeys.MaxCostUsd"/>,
/// <see cref="OddContextKeys.CostUsd"/>, both plain numbers so a persisted context keeps them). A context with no cap (or 0) is not touched.
/// Metadata is shared by the branches of a <c>ParallelStep</c>, so the total includes them.</para>
/// <para><b>Behaviour.</b> After a step ends the guard adds its cost; when the total goes over the cap it replaces the step's result with an
/// error carrying <see cref="CostLimitExceededException"/> (an error with an exception is not retried and ends the run). A step that starts
/// when the total is already over the cap does not run. Composite steps return the result of their last child: each result object is counted once.</para>
/// <para><b>Per-call meter.</b> <see cref="MeteringLlmService"/> wraps every <c>ILlmService</c> and adds the cost of each call as soon as it returns
/// (<see cref="OddContextKeys.MeteredCostUsd"/>), through the ambient context that <see cref="OddRuntime.RunAsync"/> sets. That covers what the
/// post-step sum cannot see (steps that fail or are cancelled, validation retries, earlier iterations of a tool loop), and a call that starts while
/// the run is already over the cap is refused, so the cap also acts between the iterations of a tool loop. The exceeding is at most the cost of ONE model call
/// (the one that crosses the cap); the largest single call is bounded by the role's <c>MaxTokens</c> and the model's price.</para>
/// <para><b>Limits.</b> A call cancelled in flight returns nothing to count (the provider may still bill it); steps whose model has no price report
/// no cost and count as zero (<see cref="OddSettings.Prices"/>, and the start-up check that refuses a cap without prices); streaming calls are not metered
/// (the workflow does not use them).</para>
/// </remarks>
public sealed class CostGuardMiddleware : IPipelineMiddleware
{
    private static readonly ConditionalWeakTable<IStepResult, object> Counted = [];
    private static readonly object Mark = new();

    /// <summary>The instance to register in <c>PipelineMiddlewareRegistry</c> (<see cref="OddRuntime"/> does it).</summary>
    public static CostGuardMiddleware Instance { get; } = new();

    /// <summary>Puts the cap on a run's context (0 or negative: no cap).</summary>
    public static void SetLimit(PipelineContext context, decimal maxCostUsd)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Metadata[OddContextKeys.MaxCostUsd] = maxCostUsd;
    }

    /// <summary>What the run has spent so far (USD), as the guard counted it.</summary>
    /// <remarks>
    /// Two counters measure the same spending from different places: the sum of the step results (<see cref="OddContextKeys.CostUsd"/>, only steps that
    /// ended well) and the per-call meter (<see cref="OddContextKeys.MeteredCostUsd"/>, <see cref="MeteringLlmService"/>: every call that returned, also those of
    /// steps that failed, were cancelled or are still in their tool loop). The meter is never lower when both can price, so the larger one is the spending.
    /// </remarks>
    public static decimal Spent(PipelineContext context)
        => Math.Max(Read(context, OddContextKeys.CostUsd), Read(context, OddContextKeys.MeteredCostUsd));

    private static decimal Read(PipelineContext context, string key)
        => context.Metadata.TryGetValue(key, out object? v) && v != null ? Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture) : 0m;

    /// <summary>The cut a call of the model gets when the run is already over its cap (<see cref="MeteringLlmService"/>); null when it may go on.</summary>
    internal static CostLimitExceededException? CheckBeforeCall(PipelineContext context)
    {
        decimal limit = Limit(context);
        decimal spent = Spent(context);
        if (limit <= 0 || spent <= limit)
        {
            return null;
        }

        context.Metadata.TryAdd(OddContextKeys.CostLimitStep, "llm-call");
        return new CostLimitExceededException(spent, limit, "llm-call");
    }

    /// <summary>
    /// The cut, when this run was stopped by the guard; null otherwise. Composite steps (<c>ParallelStep</c>) rebuild their error from the
    /// branches' messages and lose the exception, so the guard also leaves the step name in the context (a plain string, persistable) and this
    /// rebuilds the typed exception from it. <see cref="OddRuntime.RunAsync"/> uses it to return the typed error whatever the nesting.
    /// </summary>
    public static CostLimitExceededException? Exceeded(PipelineContext context)
        => context.Metadata.TryGetValue(OddContextKeys.CostLimitStep, out object? step) && step is string name
            ? new CostLimitExceededException(Spent(context), Limit(context), name)
            : null;

    private static ErrorStepResult Cut(IStep step, PipelineContext context, decimal spent, decimal limit)
    {
        context.Metadata.TryAdd(OddContextKeys.CostLimitStep, step.Name);
        return ErrorStepResult.FromException(step, new CostLimitExceededException(spent, limit, step.Name));
    }

    private static decimal Limit(PipelineContext context)
        => context.Metadata.TryGetValue(OddContextKeys.MaxCostUsd, out object? v) && v != null ? Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture) : 0m;

    /// <inheritdoc/>
    public async Task<IStepResult> InvokeAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next,
        CancellationToken cancellationToken)
    {
        decimal limit = Limit(context);
        if (limit <= 0)
        {
            return await next(cancellationToken);
        }

        decimal spent = Spent(context);
        if (spent > limit)
        {
            return Cut(step, context, spent, limit);
        }

        IStepResult result = await next(cancellationToken);
        if (result is ILlmStepResult { CostUsd: > 0 and { } cost } && Counted.TryAdd(result, Mark))
        {
            context.Metadata.AddOrUpdate(
                OddContextKeys.CostUsd,
                _ => cost,
                (_, old) => Convert.ToDecimal(old, System.Globalization.CultureInfo.InvariantCulture) + cost);
            spent = Spent(context);
            if (!result.HasError && spent > limit)
            {
                return Cut(step, context, spent, limit);
            }
        }

        return result;
    }
}
