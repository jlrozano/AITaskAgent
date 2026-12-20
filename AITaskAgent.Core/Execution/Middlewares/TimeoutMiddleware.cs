using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Core.Execution.Middlewares;

/// <summary>
/// Middleware that enforces timeout for step execution.
/// Execution order in the chain: Observability → Timeout → Retry → Step.
/// Because Timeout wraps Retry, the timeout is GLOBAL across ALL retry attempts —
/// not per-attempt. With MaxRetries=N and Timeout=T, the maximum possible execution
/// time is T (not N×T).
/// A step that implements <see cref="ITimeoutAware"/> is told when its limit expires, with its token still alive, and
/// is cancelled only afterwards, unless it answers that it ends by itself (see <see cref="ExpireAsync"/>).
/// </summary>
internal sealed class TimeoutMiddleware(
    ILogger<TimeoutMiddleware> logger,
    TimeSpan? defaultTimeout = null) : IPipelineMiddleware
{
    private readonly ILogger<TimeoutMiddleware> _logger = logger;
    private readonly TimeSpan? _defaultTimeout = defaultTimeout;

    public async Task<IStepResult> InvokeAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next,
        CancellationToken cancellationToken)
    {
        TimeSpan? timeout = step.Timeout ?? _defaultTimeout;

        // If no timeout configured, execute without timeout
        if (!timeout.HasValue)
        {
            return await next(cancellationToken);
        }

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // A step that can be told (ITimeoutAware) gets a timer that calls it first and cancels afterwards (ExpireAsync), started
        // before the step so it does not depend on the step yielding. Any other step, and an infinite limit, keep the timer that
        // cancels directly. The watch is cancelled when the step is over (or the caller cancels): it stops the timer.
        using CancellationTokenSource? watch = step is ITimeoutAware && timeout.Value != Timeout.InfiniteTimeSpan
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        Task expiry = Task.CompletedTask;
        if (watch != null)
        {
            expiry = ExpireAsync(step, (ITimeoutAware)step, context, timeout.Value, Task.Delay(timeout.Value, watch.Token), cts, watch.Token, cancellationToken);
        }
        else
        {
            cts.CancelAfter(timeout.Value);
        }

        try
        {
            IStepResult result;
            try
            {
                result = await next(cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return await TimedOutAsync(step, context, timeout.Value, cancellationToken);
            }

            // The step can answer the expiry with an error result instead of an exception: RetryMiddleware, inside this one, turns the
            // OperationCanceledException into one, and a step that catches the cancellation itself (ScriptStep) returns a plain
            // message. With the timer fired and the caller not cancelled, whatever error comes back is the timeout.
            if (result.HasError && cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return await TimedOutAsync(step, context, timeout.Value, cancellationToken);
            }

            return result;
        }
        finally
        {
            // The step is over: the timer is stopped, and a hook that is still running is waited for, so it never outlives the
            // execution it was called for.
            if (watch != null)
            {
                watch.Cancel();
                await expiry;
            }
        }
    }

    /// <summary>
    /// The expiry of a step that can be told: when <paramref name="delay"/> (its limit) ends, the step's hook is called once, with the
    /// step still running and its token alive, and the step is cancelled only when the hook returns. A hook that answers <c>true</c>
    /// (the step ends by itself) leaves the token alone: the step is then bounded by the caller's token only, and its result is
    /// returned as it comes. <c>false</c>, or a hook that throws, cancels the step, which is reported as timed out as always.
    /// </summary>
    /// <remarks>
    /// The hook gets the caller's token, not the step's: when the caller cancels while it runs, the step's linked token is cancelled
    /// with it and nothing here turns that into a timeout. If the step ended while the hook ran, nothing is cancelled.
    /// </remarks>
    private async Task ExpireAsync(
        IStep step, ITimeoutAware aware, PipelineContext context, TimeSpan timeout, Task delay,
        CancellationTokenSource cts, CancellationToken watch, CancellationToken cancellationToken)
    {
        // Without throwing: the usual end of this wait is its cancellation (the step ended first, or the caller cancelled), once
        // per step executed, and then nothing expired.
        await delay.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!delay.IsCompletedSuccessfully)
        {
            return;
        }

        bool endsByItself = false;
        try
        {
            endsByItself = await aware.OnTimeoutAsync(context, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller cancelled while the hook ran: the step's token went with it.
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The timeout hook of step {StepName} failed; the step is cancelled as if it had none", step.Name);
        }

        if (endsByItself)
        {
            _logger.LogInformation("Step {StepName} reached its limit of {Timeout}; its timeout hook answered that it ends by itself, so it is not cancelled",
                step.Name, timeout);
            return;
        }

        // A step that ended while the hook ran keeps its result: nothing is cancelled.
        if (!watch.IsCancellationRequested)
        {
            cts.Cancel();
        }
    }

    private async Task<IStepResult> TimedOutAsync(IStep step, PipelineContext context, TimeSpan timeout, CancellationToken cancellationToken)
    {
        _logger.LogWarning("Step {StepName} timed out after {Timeout}", step.Name, timeout);

        // Emit step timeout event
        await context.SendEventAsync(new StepTimeoutEvent
        {
            StepName = step.Name,
            StepPath = context.CurrentStepPath,
            ConfiguredTimeout = timeout,
            CorrelationId = context.CorrelationId,
            SchemaVersion = "1.0"
        }, cancellationToken);

        // A TimeoutException (not just a message) so that whoever reads the error can tell a timeout from other failures.
        return ErrorStepResult.FromException(
            step,
            new TimeoutException($"Step {step.Name} exceeded its limit of {Math.Round(timeout.TotalSeconds):0} s"));
    }
}
