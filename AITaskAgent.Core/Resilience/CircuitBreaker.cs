using Microsoft.Extensions.Logging;

namespace AITaskAgent.Resilience;

/// <summary>
/// Circuit breaker to prevent cascading failures.
/// </summary>
/// <remarks>
/// After <see cref="FailureThreshold"/> consecutive failures the circuit opens and refuses calls for
/// <see cref="OpenDuration"/>. Once that time has passed it is half-open: calls go through again, a success
/// closes it and a counted failure opens it again. The half-open state does not limit itself to a single
/// probe: every call that arrives before the first result is let through.
/// </remarks>
public sealed class CircuitBreaker
{
    private readonly int _failureThreshold;
    private readonly TimeSpan _openDuration;
    private readonly ILogger? _logger;
    private readonly TimeProvider _timeProvider;

    private int _consecutiveFailures;
    private DateTime? _openedAt;
    private CircuitState _state = CircuitState.Closed;
    private readonly Lock _lock = new();

    /// <summary>Creates a breaker on the system clock.</summary>
    public CircuitBreaker(
        int failureThreshold = 5,
        TimeSpan? openDuration = null,
        ILogger? logger = null)
        : this(failureThreshold, openDuration, logger, TimeProvider.System)
    {
    }

    /// <summary>Creates a breaker that reads the time from <paramref name="timeProvider"/> (tests use a fake clock).</summary>
    public CircuitBreaker(
        int failureThreshold,
        TimeSpan? openDuration,
        ILogger? logger,
        TimeProvider timeProvider)
    {
        _failureThreshold = failureThreshold;
        _openDuration = openDuration ?? TimeSpan.FromMinutes(1);
        _logger = logger;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>Consecutive failures that open the circuit.</summary>
    public int FailureThreshold => _failureThreshold;

    /// <summary>How long the circuit stays open before it lets calls through again.</summary>
    public TimeSpan OpenDuration => _openDuration;

    /// <summary>Current state of the circuit.</summary>
    public CircuitState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// Executes an action through the circuit breaker. Any exception the action throws is counted as a failure and
    /// rethrown, except a cancellation (<see cref="OperationCanceledException"/>), which is rethrown without counting:
    /// the caller giving up says nothing about the health of what is called. A cancellation caused by a timeout
    /// (its inner exception is a <see cref="TimeoutException"/>, as <c>HttpClient</c> throws) still counts.
    /// </summary>
    /// <exception cref="CircuitBreakerOpenException">The circuit is open and <see cref="OpenDuration"/> has not passed yet.</exception>
    public async Task<T> ExecuteAsync<T>(Func<Task<T>> action)
    {
        EnsureCircuitClosed();

        try
        {
            T? result = await action();
            OnSuccess();
            return result;
        }
        catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException)
        {
            throw;
        }
        catch (Exception ex)
        {
            OnFailure(ex);
            throw;
        }
    }

    /// <summary>
    /// Whether a call may go through now: false while the circuit is open; once <see cref="OpenDuration"/> has
    /// passed it moves to half-open and answers true. For callers that decide themselves what counts as a failure
    /// and report it with <see cref="RecordSuccess"/> and <see cref="RecordFailure"/>.
    /// </summary>
    public bool AllowRequest()
    {
        lock (_lock)
        {
            if (_state != CircuitState.Open)
            {
                return true;
            }

            if (_timeProvider.GetUtcNow().UtcDateTime - _openedAt >= _openDuration)
            {
                _logger?.LogInformation("Circuit breaker entering half-open state");
                _state = CircuitState.HalfOpen;
                return true;
            }

            return false;
        }
    }

    /// <summary>Reports a successful call: closes a half-open circuit and resets the failure count.</summary>
    public void RecordSuccess() => OnSuccess();

    /// <summary>Reports a failed call: counts it and opens the circuit when the threshold is reached.</summary>
    public void RecordFailure(Exception? exception = null) => OnFailure(exception);

    private void EnsureCircuitClosed()
    {
        if (!AllowRequest())
        {
            DateTime? openedAt;
            lock (_lock)
            {
                openedAt = _openedAt;
            }

            throw new CircuitBreakerOpenException(
                $"Circuit breaker is open. Opened at {openedAt}");
        }
    }

    private void OnSuccess()
    {
        lock (_lock)
        {
            if (_state == CircuitState.HalfOpen)
            {
                _logger?.LogInformation("Circuit breaker closing after successful attempt");
                _state = CircuitState.Closed;
            }

            _consecutiveFailures = 0;
        }
    }

    private void OnFailure(Exception? ex)
    {
        lock (_lock)
        {
            _consecutiveFailures++;

            if (_consecutiveFailures >= _failureThreshold)
            {
                _state = CircuitState.Open;
                _openedAt = _timeProvider.GetUtcNow().UtcDateTime;

                _logger?.LogWarning(ex,
                    "Circuit breaker opened after {Failures} consecutive failures",
                    _consecutiveFailures);
            }
        }
    }

    /// <summary>Closes the circuit and clears the failure count, whatever the current state.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _state = CircuitState.Closed;
            _consecutiveFailures = 0;
            _openedAt = null;
            _logger?.LogInformation("Circuit breaker manually reset");
        }
    }
}
