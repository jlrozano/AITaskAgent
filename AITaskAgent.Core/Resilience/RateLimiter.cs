using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AITaskAgent.Resilience;

/// <summary>
/// Token bucket rate limiter for API calls.
/// S-07: Uses SemaphoreSlim signaling instead of spin-wait with Task.Delay(50ms).
/// </summary>
public sealed class RateLimiter : IDisposable
{
    private readonly int _maxTokens;
    private readonly TimeSpan _refillInterval;
    private readonly int _tokensPerRefill;
    private readonly ILogger<RateLimiter> _logger;

    private int _availableTokens;
    private DateTime _lastRefill;
    private readonly Lock _lock = new();
    private readonly Timer? _refillTimer;

    // S-07: Signal released on each refill so waiters wake up immediately instead of spinning.
    // Released only for callers actually waiting (_waiters, under _lock): releasing on every refill
    // made its count grow without bound while nobody waited, and a later waiter then spun through
    // all those stale releases instead of sleeping.
    private readonly SemaphoreSlim _refillSignal = new(0, int.MaxValue);
    private int _waiters;
    private bool _disposed;

    /// <summary>Creates a limiter with a full bucket.</summary>
    /// <param name="maxTokens">Bucket capacity, and the default number of tokens added per refill.</param>
    /// <param name="refillInterval">Time between refills. Defaults to one second.</param>
    /// <param name="tokensPerRefill">Tokens added per refill. Defaults to <paramref name="maxTokens"/>.</param>
    /// <param name="logger">Logger of the limiter, or null.</param>
    public RateLimiter(
        int maxTokens = 10,
        TimeSpan? refillInterval = null,
        int? tokensPerRefill = null,
        ILogger<RateLimiter>? logger = null)
    {
        _maxTokens = maxTokens;
        _refillInterval = refillInterval ?? TimeSpan.FromSeconds(1);
        _tokensPerRefill = tokensPerRefill ?? maxTokens;
        _logger = logger ?? NullLogger<RateLimiter>.Instance;
        _availableTokens = maxTokens;
        _lastRefill = DateTime.UtcNow;

        _refillTimer = new Timer(RefillTimerCallback, null, _refillInterval, _refillInterval);
    }

    private void RefillTimerCallback(object? state)
    {
        lock (_lock)
        {
            // Timer.Dispose does not wait for a callback already running: one can get here after
            // Dispose, and releasing the disposed semaphore would throw on a timer thread.
            if (_disposed)
            {
                return;
            }

            RefillTokens();
        }
    }

    /// <summary>
    /// Waits until a token is available, then consumes it.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled while waiting.</exception>
    public async Task WaitAsync(CancellationToken cancellationToken = default)
    {
        bool waitStarted = false;

        while (true)
        {
            lock (_lock)
            {
                RefillTokens();

                if (_availableTokens > 0)
                {
                    _availableTokens--;

                    if (waitStarted)
                    {
                        _logger.LogDebug("Rate limiter token acquired after waiting, {Available} remaining",
                            _availableTokens);
                    }
                    else
                    {
                        _logger.LogTrace("Rate limiter token acquired immediately, {Available} remaining",
                            _availableTokens);
                    }

                    return;
                }

                // Counted under the same lock as the refill, so a refill between here and the wait
                // below still releases for this caller (the semaphore keeps the count).
                _waiters++;
            }

            if (!waitStarted)
            {
                waitStarted = true;
                _logger.LogDebug("Rate limiter exhausted, waiting for token (max: {MaxTokens})", _maxTokens);
            }

            try
            {
                // S-07: Wait for refill signal instead of spinning every 50ms
                await _refillSignal.WaitAsync(cancellationToken);
            }
            finally
            {
                lock (_lock)
                {
                    _waiters--;
                }
            }
        }
    }

    /// <summary>
    /// Tries to acquire a token without waiting.
    /// </summary>
    public bool TryAcquire()
    {
        lock (_lock)
        {
            RefillTokens();

            if (_availableTokens > 0)
            {
                _availableTokens--;
                _logger.LogTrace("Rate limiter token acquired (TryAcquire), {Available} remaining",
                    _availableTokens);
                return true;
            }

            _logger.LogDebug("Rate limiter token rejected (TryAcquire), bucket exhausted");
            return false;
        }
    }

    private void RefillTokens()
    {
        DateTime now = DateTime.UtcNow;
        TimeSpan elapsed = now - _lastRefill;

        if (elapsed >= _refillInterval)
        {
            int refills = (int)(elapsed / _refillInterval);
            int tokensToAdd = refills * _tokensPerRefill;
            int oldTokens = _availableTokens;

            _availableTokens = Math.Min(_availableTokens + tokensToAdd, _maxTokens);
            _lastRefill = now;

            if (tokensToAdd > 0 && _availableTokens > oldTokens)
            {
                _logger.LogTrace("Rate limiter refilled: {OldTokens} -> {NewTokens} (+{Added})",
                    oldTokens, _availableTokens, _availableTokens - oldTokens);

                // S-07: Signal the waiting callers that tokens are available - only those not
                // already signalled, so the semaphore's count never exceeds the number of waiters.
                int toRelease = Math.Min(_availableTokens - oldTokens, _waiters - _refillSignal.CurrentCount);
                if (toRelease > 0)
                {
                    _refillSignal.Release(toRelease);
                }
            }
        }
    }

    /// <summary>Count of the refill signal (tests).</summary>
    internal int PendingSignals => _refillSignal.CurrentCount;

    /// <summary>Moves the last refill back by <paramref name="by"/>, as if that time had passed (tests).</summary>
    internal void AgeLastRefill(TimeSpan by)
    {
        lock (_lock)
        {
            _lastRefill -= by;
        }
    }

    /// <summary>Runs the timer callback now, as the timer thread would (tests).</summary>
    internal void RunTimerCallback() => RefillTimerCallback(null);

    /// <summary>Tokens available now, after the refill for the elapsed time has been applied.</summary>
    public int AvailableTokens
    {
        get
        {
            lock (_lock)
            {
                RefillTokens();
                return _availableTokens;
            }
        }
    }

    /// <summary>Stops the refill timer and disposes the wait signal.</summary>
    public void Dispose()
    {
        // The timer first, and the flag under the lock the callback takes: a callback already
        // running finishes before the semaphore goes, and a later one returns without touching it.
        _refillTimer?.Dispose();
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _refillSignal.Dispose();
    }
}
