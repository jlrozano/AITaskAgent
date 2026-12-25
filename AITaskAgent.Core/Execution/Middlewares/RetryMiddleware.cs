using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Observability.Events;
using AITaskAgent.Support.Template;
using AITaskAgent.Support.JSON;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Core.Execution.Middlewares;

/// <summary>
/// Middleware that handles retry logic with structural and semantic validation.
/// Runs inside TimeoutMiddleware. It tracks the attempt number and the previous result itself and passes
/// them to <c>IStep.ExecuteAsync</c>; the step keeps no retry state.
/// </summary>
internal sealed class RetryMiddleware(ILogger<RetryMiddleware> logger) : IPipelineMiddleware
{
    private readonly ILogger<RetryMiddleware> _logger = logger;

    public async Task<IStepResult> InvokeAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next,
        CancellationToken cancellationToken)
    {
        // A requested cancellation can also arrive outside step.ExecuteAsync: during the wait between attempts,
        // while a validator runs, or while a retry or validation event is sent. Every one of those paths must
        // still finalize the step once (FinalizeAsync, onFinalize, the LLM clean-up), as the cancelled attempt does.
        int attempt = 1;
        bool finalizing = false;
        try
        {
            return await RunAttemptsAsync();
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && !finalizing)
        {
            return await FinalizeCancelledAsync(step, ex, attempt, context, cancellationToken);
        }

        async Task<IStepResult> FinishAsync(IStepResult final)
        {
            finalizing = true;
            await step.FinalizeAsync(final, context, cancellationToken);
            return final;
        }

        async Task<IStepResult> RunAttemptsAsync()
        {
            IStepResult? result = null;
            // MaxRetries is the total number of attempts (1 = no retries); values <= 0 count as 1 so the step always runs once.
            int maxAttempts = Math.Max(1, step.MaxRetries);
            while (attempt <= maxAttempts)
            {
                // Back off before a retry (attempt > 1 is only reached after a recoverable error or a
                // failed validation). A fallback switch resets attempt to 1, so it never waits, and
                // fatal exceptions return before getting here. The wait counts against the step
                // timeout, because TimeoutMiddleware wraps this middleware. A cancellation during the wait
                // finalizes the step with the cancellation as its error, like a cancelled attempt.
                if (attempt > 1 && step.MillisecondsBetweenRetries > 0)
                {
                    await Task.Delay(step.MillisecondsBetweenRetries, cancellationToken);
                }

                // Announce every retry. ObservabilityMiddleware emits the StepStartedEvent for the
                // first attempt, but it cannot see the later ones: this middleware calls
                // step.ExecuteAsync directly rather than next(), so the retry loop lives *inside*
                // Observability's single call and never surfaces through it.
                if (attempt > 1)
                {
                    await context.SendEventAsync(new StepStartedEvent
                    {
                        StepName = step.Name,
                        StepPath = context.CurrentStepPath,
                        CorrelationId = context.CorrelationId,
                        Timestamp = DateTimeOffset.UtcNow,
                        SchemaVersion = "1.0",
                        AttemptNumber = attempt,
                        Display = DisplayTextRenderer.StepStart(step, input, context, attempt, context.CurrentStepPath, null)
                    }, cancellationToken);
                }

                try
                {
                    result = await step.ExecuteAsync(input, context, attempt, result, cancellationToken);
                }
                catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                {
                    // A requested cancellation (the caller, the user, the step's time limit) is not a failure of the step:
                    // one informative line, no stack, and no fallback, since another engine would be cancelled the same way.
                    finalizing = true;
                    return await FinalizeCancelledAsync(step, ex, attempt, context, cancellationToken);
                }
                catch (Exception ex)
                {
                    // Exceptions are not retried - they are fatal errors
                    _logger.LogError(ex, "Step {StepName} threw exception on attempt {Attempt}", step.Name, attempt);

                    ErrorStepResult errResult = ErrorStepResult.FromException(step, ex);

                    if (step is IFallbackable fallbackable && fallbackable.SwitchToNextFallback(errResult, context, attempt))
                    {
                        attempt = 1;
                        result = null;
                        continue;
                    }

                    return await FinishAsync(errResult);
                }

                // CASE 1: Step returned explicit error
                if (result.HasError)
                {
                    // CRITICAL: If error contains an exception, it's likely a system failure / bug. DO NOT RETRY.
                    if (result.Error?.OriginalException != null)
                    {
                        if (step is IFallbackable fallbackable && fallbackable.SwitchToNextFallback(result, context, attempt))
                        {
                            attempt = 1;
                            result = null;
                            continue;
                        }
                        return await FinishAsync(result);
                    }
                    // If error has NO exception, it's likely a logic/parsing error (e.g. LLM invalid JSON).
                    // Retry to allow LLM to self-correct with the error message.
                    _logger.LogDebug("Step {StepName} returned recoverable error on attempt {Attempt}/{MaxRetries}: {@Error}",
                        step.Name, attempt, maxAttempts, result.Error);

                    if (Base.Metrics.Enabled)
                    {
                        Base.Metrics.StepRetries.Add(1,
                            new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.StepName, step.Name));
                    }
                    attempt++;
                    continue; // Retry with feedback (StepBase tracks the error)
                }

                // A suspension is not an answer to validate: the validators of an LLM step check its
                // output type and would turn the step's AwaitingInputResult into a retry.
                if (result.SuspendInfo != null)
                {
                    return await FinishAsync(result);
                }

                // CASE 2: Structural validation (IStepResult.ValidateAsync)
                // A validator that throws (bound from YAML or a registry, or any IStepValidator / IResultValidator /
                // ValidateAsync override) is a fatal error of the step (no retry), not an exception that escapes the
                // middleware without finalizing: FinalizeAsync, onFinalize and the LLM clean-up must still run once.
                // Cancellation is not a validator failure: it finalizes the step as cancelled (outer catch).
                bool structValid;
                string? structError;
                try
                {
                    (structValid, structError) = await result.ValidateAsync(context);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    finalizing = true;
                    return await FailOnValidatorAsync(step, ex, context, cancellationToken);
                }

                if (!structValid)
                {
                    _logger.LogDebug("Structural validation failed on attempt {Attempt}/{MaxRetries}: {Error}",
                            attempt, maxAttempts, structError);
                    await context.SendEventAsync(new StepValidationEvent
                    {
                        StepName = step.Name,
                        StepPath = context.CurrentStepPath,
                        CorrelationId = context.CorrelationId,
                        Timestamp = DateTimeOffset.UtcNow,
                        SchemaVersion = "1.0",
                        IsValid = false,
                        ValidationError = structError ?? "Structural validation failed",
                        ValidationType = AITaskAgentConstants.ValidationTypes.Structural,
                        AttemptNumber = attempt
                    }, cancellationToken);
                    result.Error = new StepError
                    {
                        Message = structError ?? "Structural validation failed",
                    };
                    if (Base.Metrics.Enabled)
                    {
                        Base.Metrics.StepRetries.Add(1,
                            new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.StepName, step.Name));
                    }
                    attempt++;
                    continue; // Retry
                }

                // CASE 3: Semantic validation (IStep.ValidateAsync)
                bool semValid;
                string? semError;
                try
                {
                    (semValid, semError) = await step.ValidateAsync(result, context, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    finalizing = true;
                    return await FailOnValidatorAsync(step, ex, context, cancellationToken);
                }

                if (!semValid)
                {
                    _logger.LogDebug("Semantic validation failed on attempt {Attempt}/{MaxRetries}: {Error}",
                        attempt, maxAttempts, semError);
                    await context.SendEventAsync(new StepValidationEvent
                    {
                        StepName = step.Name,
                        StepPath = context.CurrentStepPath,
                        CorrelationId = context.CorrelationId,
                        Timestamp = DateTimeOffset.UtcNow,
                        SchemaVersion = "1.0",
                        IsValid = false,
                        ValidationError = semError ?? "Semantic validation failed",
                        ValidationType = AITaskAgentConstants.ValidationTypes.Semantic,
                        AttemptNumber = attempt
                    }, cancellationToken);
                    result.Error = new StepError
                    {
                        Message = semError ?? "Semantic validation failed",
                    };
                    if (Base.Metrics.Enabled)
                    {
                        Base.Metrics.StepRetries.Add(1,
                            new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.StepName, step.Name));
                    }
                    attempt++;
                    continue; // Retry  
                }

                // SUCCESS            
                return await FinishAsync(result);
            }


            // CASE 4: All retries failed
            _logger.LogError(result?.Error?.OriginalException, "Validation failed after {MaxRetries} attempts. {@Error}",
                            maxAttempts, (result?.Error is StepError) ? new { result.Error.Message } : result?.Error?.WithoutExceptionProperties());

            var finalError = result ?? ErrorStepResult.FromMessage(
                step,
                $"Validation failed after {maxAttempts} attempts");

            return await FinishAsync(finalError);
        }
    }

    private async Task<IStepResult> FinalizeCancelledAsync(
        IStep step, OperationCanceledException ex, int attempt, PipelineContext context, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Step {StepName} was cancelled on attempt {Attempt}.", step.Name, attempt);
        ErrorStepResult cancelled = ErrorStepResult.FromException(step, ex);
        await step.FinalizeAsync(cancelled, context, cancellationToken);
        return cancelled;
    }

    private async Task<IStepResult> FailOnValidatorAsync(IStep step, Exception ex, PipelineContext context, CancellationToken cancellationToken)
    {
        _logger.LogError(ex, "Step {StepName}: a validator threw", step.Name);
        ErrorStepResult error = ErrorStepResult.FromException(step, ex);
        await step.FinalizeAsync(error, context, cancellationToken);
        return error;
    }
}
