using System.Collections.Concurrent;

namespace OpenAILLmService;

/// <summary>
/// Shared throttle for the calls to one endpoint+deployment: limits how many are in flight at once and, when the
/// provider answers 429/503 with a wait hint, makes every other call wait until that instant instead of each one
/// retrying on its own.
/// </summary>
/// <remarks>
/// <para>
/// Without it, per-request retry (each response's <c>Retry-After</c>) leaves N concurrent calls sleeping the same time
/// and going out together again: the burst repeats and gets 429 again. With the shared pause only the first call pays
/// the 429; the others do not even go out until the provider said it could take them again.
/// </para>
/// <para>
/// The pause is staggered with a deterministic jitter (a counter, not randomness) so that the waiting calls do not all
/// leave in the same millisecond. Clock and delay are injectable so it can be tested without really sleeping.
/// </para>
/// </remarks>
internal sealed class LlmCallGate
{
    /// <summary>Upper bound of a shared pause: an absurd <c>Retry-After</c> does not block the whole run.</summary>
    public static readonly TimeSpan MaxPause = TimeSpan.FromSeconds(120);

    private readonly SemaphoreSlim? _slots;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _pauseLock = new();
    private DateTimeOffset _notBefore = DateTimeOffset.MinValue;
    private int _ticket;

    /// <param name="limit">Maximum concurrent calls; 0 or less = no limit (the shared pause still applies).</param>
    /// <param name="now">Clock; injectable in tests.</param>
    /// <param name="delay">Cancellable delay; injectable in tests.</param>
    public LlmCallGate(int limit, Func<DateTimeOffset>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        Limit = Math.Max(0, limit);
        _slots = Limit > 0 ? new SemaphoreSlim(Limit, Limit) : null;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? ((span, ct) => Task.Delay(span, ct));
    }

    public int Limit { get; }

    /// <summary>Jitter step after a pause: the n-th wait adds <c>(n mod 8) × JitterStep</c>.</summary>
    public TimeSpan JitterStep { get; init; } = TimeSpan.FromMilliseconds(150);

    /// <summary>Instant before which no call goes out (<see cref="DateTimeOffset.MinValue"/> when there is no pause).</summary>
    public DateTimeOffset NotBefore { get { lock (_pauseLock) return _notBefore; } }

    /// <summary>
    /// Waits for a slot and, if a pause is in force, for it to end. The slot is released when the returned object is
    /// disposed; if the wait is cancelled, the slot is not leaked.
    /// </summary>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        if (_slots != null)
            await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await WaitForPauseAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _slots?.Release();
            throw;
        }

        return new Slot(_slots);
    }

    /// <summary>
    /// Records that the provider asked to wait <paramref name="retryAfter"/>. The latest end of all pauses seen is kept
    /// (each capped at <see cref="MaxPause"/>); a zero or negative hint pauses nothing.
    /// </summary>
    public void ReportThrottle(TimeSpan retryAfter)
    {
        if (retryAfter <= TimeSpan.Zero) return;
        var until = _now() + (retryAfter < MaxPause ? retryAfter : MaxPause);
        lock (_pauseLock)
        {
            if (until > _notBefore) _notBefore = until;
        }
    }

    private async Task WaitForPauseAsync(CancellationToken cancellationToken)
    {
        var waited = false;
        while (true)
        {
            var remaining = NotBefore - _now();
            if (remaining <= TimeSpan.Zero) break;
            waited = true;
            await _delay(remaining, cancellationToken).ConfigureAwait(false);
        }

        if (waited && JitterStep > TimeSpan.Zero)
        {
            var n = (uint)Interlocked.Increment(ref _ticket) % 8;
            if (n > 0) await _delay(TimeSpan.FromTicks(JitterStep.Ticks * n), cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class Slot(SemaphoreSlim? slots) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;

        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}

/// <summary>
/// Registry of gates by key (<c>BaseUrl|deployment</c>). It is static in practice (<see cref="Shared"/>) because the
/// framework creates one service instance per role and they all point at the same deployments: the provider limit is
/// shared by all of them, not held by each one, and an instance field would leave N roles with N independent gates.
/// </summary>
internal sealed class LlmCallGateRegistry(
    Func<DateTimeOffset>? now = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    TimeSpan? jitterStep = null)
{
    public static LlmCallGateRegistry Shared { get; } = new();

    private readonly ConcurrentDictionary<string, LlmCallGate> _gates = new();

    /// <summary>Same URL (trailing slash ignored, case-insensitive) and same deployment/model (case-sensitive) = same key.</summary>
    public static string KeyOf(string? baseUrl, string? model) =>
        $"{(baseUrl ?? "").TrimEnd('/').ToLowerInvariant()}|{model ?? ""}";

    /// <summary>
    /// The gate of the key. The limit of whoever creates it first wins: different roles on the same deployment share
    /// the provider limit, and two different values for it make no sense.
    /// </summary>
    public LlmCallGate For(string key, int limit) =>
        _gates.GetOrAdd(key, _ => jitterStep is { } step
            ? new LlmCallGate(limit, now, delay) { JitterStep = step }
            : new LlmCallGate(limit, now, delay));
}
