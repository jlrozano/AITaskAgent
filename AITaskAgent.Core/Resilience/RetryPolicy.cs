using Microsoft.Extensions.Logging;

namespace AITaskAgent.Resilience;

/// <summary>
/// Retry policy configuration and execution.
/// </summary>
public sealed class RetryPolicy
{
    /// <summary>Total number of attempts. Values of 0 or less count as 1: the action always runs once.</summary>
    public int MaxAttempts { get; init; } = 3;
    /// <summary>Delay before the first retry. Each later delay is multiplied by <see cref="BackoffMultiplier"/> and capped at <see cref="MaxDelay"/>.</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Upper bound for a retry delay, applied before jitter.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Factor applied to the delay after each retry.</summary>
    public double BackoffMultiplier { get; init; } = 2.0;
    /// <summary>Whether each delay after the first is scaled by a random factor between 85% and 115% (applied to the running delay, so it compounds).</summary>
    public bool UseJitter { get; init; } = true;

    /// <summary>
    /// Predicate to determine if an exception should trigger a retry. Null retries <see cref="HttpRequestException"/>,
    /// <see cref="TimeoutException"/> and <see cref="TaskCanceledException"/>.
    /// </summary>
    public Func<Exception, bool>? ShouldRetry { get; init; }

    /// <summary>Three attempts, starting at 1 s with a 2.0 multiplier, capped at 30 s, with jitter.</summary>
    public static RetryPolicy Default => new();

    /// <summary>Five attempts, starting at 500 ms with a 1.5 multiplier.</summary>
    public static RetryPolicy Aggressive => new()
    {
        MaxAttempts = 5,
        InitialDelay = TimeSpan.FromMilliseconds(500),
        BackoffMultiplier = 1.5
    };

    /// <summary>Two attempts, starting at 2 s with a 3.0 multiplier.</summary>
    public static RetryPolicy Conservative => new()
    {
        MaxAttempts = 2,
        InitialDelay = TimeSpan.FromSeconds(2),
        BackoffMultiplier = 3.0
    };

    /// <summary>
    /// Executes an action with retry logic. The action receives the attempt number (from 1). An exception that
    /// <see cref="ShouldRetry"/> rejects, or the one of the last attempt, propagates as is.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled during a wait between attempts.</exception>
    public async Task<T> ExecuteAsync<T>(
        Func<int, Task<T>> action,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        int attempt = 0;
        TimeSpan delay = InitialDelay;

        // With MaxAttempts <= 0 the loop used to run nothing and throw "failed after 0 attempts"
        // without ever calling the action (the only way to reach the throw after the loop).
        int maxAttempts = MaxAttempts;
        if (maxAttempts < 1)
        {
            logger?.LogWarning("RetryPolicy.MaxAttempts is {MaxAttempts}; running the action once", MaxAttempts);
            maxAttempts = 1;
        }

        while (true)
        {
            attempt++;

            try
            {
                return await action(attempt);
            }
            catch (Exception ex) when (attempt < maxAttempts && ShouldRetryException(ex))
            {
                logger?.LogWarning(ex,
                    "Attempt {Attempt}/{MaxAttempts} failed, retrying in {Delay}ms",
                    attempt, maxAttempts, delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken);

                // Calculate next delay with exponential backoff
                delay = TimeSpan.FromMilliseconds(
                    Math.Min(delay.TotalMilliseconds * BackoffMultiplier, MaxDelay.TotalMilliseconds));

                // Add jitter to prevent thundering herd
                if (UseJitter)
                {
                    double jitter = (Random.Shared.NextDouble() * 0.3) + 0.85; // 85-115%
                    delay = TimeSpan.FromMilliseconds(delay.TotalMilliseconds * jitter);
                }
            }
        }
    }

    private bool ShouldRetryException(Exception ex)
    {
        if (ShouldRetry != null)
        {
            return ShouldRetry(ex);
        }

        // Default: retry on transient errors
        return ex is HttpRequestException
            or TimeoutException
            or TaskCanceledException;
    }
}

