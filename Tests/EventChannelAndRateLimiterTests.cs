using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Tests;

/// <summary>
/// 2026-11-15 audit rows on <see cref="EventChannel"/> (closed subscribers, warnings with a full buffer, background
/// loops) and <see cref="RateLimiter"/> (stale refill signals, dispose order).
/// </summary>
public sealed class EventChannelAndRateLimiterTests
{
    private sealed class RecordingLogger : ILogger<EventChannel>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private static StepStartedEvent Event(string correlationId = "c1") => new()
    {
        StepName = "s",
        CorrelationId = correlationId,
        SchemaVersion = "1.0"
    };

    // ── EventChannel ────────────────────────────────────────────────────

    [Fact]
    public async Task A_subscriber_whose_writer_is_closed_is_removed_on_the_next_send()
    {
        var logger = new RecordingLogger();
        await using var channel = new EventChannel(LogLevel.None, logger);
        _ = channel.CreateSubscription(capacity: 10);

        // A subscription disposed while a send holds its copy of the list: the writer is completed,
        // the entry is still there.
        channel.CompleteWritersKeepingSubscribers();
        await channel.SendAsync(Event());

        Assert.Equal(0, channel.SubscriberCount);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_full_buffer_warns_once_per_episode_not_once_per_event()
    {
        var logger = new RecordingLogger();
        await using var channel = new EventChannel(LogLevel.None, logger);
        var subscription = channel.CreateSubscription(capacity: 2);

        for (int i = 0; i < 10; i++)
        {
            await channel.SendAsync(Event());
        }

        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);

        // Drained: the next overflow is a new episode.
        while (subscription.Reader.TryRead(out _))
        {
        }

        for (int i = 0; i < 4; i++)
        {
            await channel.SendAsync(Event());
        }

        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task Finished_consumer_loops_are_not_kept_for_the_channel_lifetime()
    {
        await using var channel = new EventChannel(LogLevel.None);

        for (int i = 0; i < 20; i++)
        {
            var subscription = channel.Subscribe((_, _) => Task.CompletedTask);
            subscription.Dispose();
        }

        // Let the disposed subscriptions' loops finish, then one more subscription prunes them.
        await Task.Delay(200);
        using var last = channel.Subscribe((_, _) => Task.CompletedTask);

        Assert.True(channel.BackgroundLoopCount < 5, $"{channel.BackgroundLoopCount} loops tracked");
    }

    // ── RateLimiter ─────────────────────────────────────────────────────

    [Fact]
    public void Refills_with_nobody_waiting_do_not_pile_up_signals()
    {
        using var limiter = new RateLimiter(maxTokens: 1, refillInterval: TimeSpan.FromHours(1));

        for (int i = 0; i < 5; i++)
        {
            Assert.True(limiter.TryAcquire());
            limiter.AgeLastRefill(TimeSpan.FromHours(2));
            Assert.Equal(1, limiter.AvailableTokens); // refills
        }

        Assert.Equal(0, limiter.PendingSignals);
    }

    [Fact]
    public async Task A_waiter_is_woken_by_a_refill()
    {
        using var limiter = new RateLimiter(maxTokens: 1, refillInterval: TimeSpan.FromHours(1));
        Assert.True(limiter.TryAcquire());

        Task wait = limiter.WaitAsync();
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);

        limiter.AgeLastRefill(TimeSpan.FromHours(2));
        limiter.RunTimerCallback();

        Assert.Same(wait, await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(10))));
    }

    [Fact]
    public void A_timer_callback_running_after_dispose_does_not_throw()
    {
        var limiter = new RateLimiter(maxTokens: 1, refillInterval: TimeSpan.FromHours(1));
        Assert.True(limiter.TryAcquire());
        limiter.AgeLastRefill(TimeSpan.FromHours(2));

        limiter.Dispose();

        // Timer.Dispose does not wait for a callback already running; this is that callback.
        var error = Record.Exception(limiter.RunTimerCallback);
        Assert.Null(error);
    }
}
