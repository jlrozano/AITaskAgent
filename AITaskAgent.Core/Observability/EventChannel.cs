using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Threading.Channels;

namespace AITaskAgent.Observability;

/// <summary>
/// Default implementation of IEventChannel using System.Threading.Channels.
/// Observers subscribe and receive events asynchronously through a Channel.
/// </summary>
public sealed class EventChannel : IEventChannel, IAsyncDisposable
{
    private readonly ILogger<EventChannel> _logger;
    private readonly EventChannelOptions _options;

    // Null correlationId = global subscriber (receives all events). Capacity is tracked alongside
    // the channel because BoundedChannelFullMode.DropOldest never reports a drop through TryWrite -
    // it silently evicts the oldest buffered event and still returns true - so detecting a drop
    // requires checking Reader.Count against capacity before writing.
    private readonly List<Subscriber> _subscribers = [];

    // Background consumer tasks created by Subscribe(Func<>). Awaited in DisposeAsync to
    // ensure all buffered events have been delivered before the channel is torn down. Loops that
    // already finished are pruned on every new subscription, so the list does not grow with every
    // subscription a long-lived channel ever had.
    private readonly List<Task> _backgroundLoops = [];
    private readonly Lock _subscribersLock = new();

    /// <summary>
    /// Creates a new EventChannel with simplified parameters, independent of DI.
    /// </summary>
    public EventChannel(
        LogLevel eventLogLevel = LogLevel.Information,
        ILogger<EventChannel>? logger = null)
    {
        _logger = logger ?? NullLogger<EventChannel>.Instance;
        _options = new EventChannelOptions
        {
            EventLogLevel = eventLogLevel
        };
    }

    /// <summary>
    /// Creates a new EventChannel from explicit options (log level and per-subscriber capacity),
    /// independent of DI. A copy is taken, so later changes to <paramref name="options"/> have no effect.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="EventChannelOptions.ChannelCapacity"/> is less than 1.</exception>
    public EventChannel(EventChannelOptions options, ILogger<EventChannel>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ChannelCapacity, 1, nameof(options));
        _logger = logger ?? NullLogger<EventChannel>.Instance;
        _options = new EventChannelOptions
        {
            EventLogLevel = options.EventLogLevel,
            ChannelCapacity = options.ChannelCapacity
        };
    }

    /// <summary>
    /// Logs the event, then delivers it to the subscribers that match its correlation ID, unless the event is
    /// suppressed from users.
    /// </summary>
    /// <typeparam name="TEvent">Event type.</typeparam>
    /// <param name="progressEvent">Event to publish.</param>
    /// <param name="cancellationToken">Not used: the send never waits (a full subscriber buffer drops its oldest event).</param>
    public Task SendAsync<TEvent>(TEvent progressEvent, CancellationToken cancellationToken = default)
        where TEvent : IProgressEvent
    {
        ArgumentNullException.ThrowIfNull(progressEvent);

        // 1. Automatic structured logging (configurable level) - always log, even suppressed
        LogEvent(progressEvent);

        // 2. Skip sending to user-facing subscribers if suppressed
        if (progressEvent.SuppressFromUser)
        {
            _logger.LogDebug("Event {EventType} suppressed from user subscribers", progressEvent.EventType);
            return Task.CompletedTask;
        }

        // 3. Route event to matching subscribers:
        //    - Global subscribers (correlationId == null) receive all events
        //    - Filtered subscribers only receive events matching their correlationId
        List<Subscriber> subscribersCopy;
        lock (_subscribersLock)
        {
            subscribersCopy = [.. _subscribers];
        }

        var eventCorrelationId = progressEvent.CorrelationId;

        foreach (Subscriber subscriber in subscribersCopy)
        {
            // Skip if subscriber has a filter that doesn't match this event
            if (subscriber.CorrelationId != null && subscriber.CorrelationId != eventCorrelationId)
                continue;

            Channel<IProgressEvent> channel = subscriber.Channel;

            // BoundedChannelFullMode.DropOldest silently evicts the oldest buffered event to make
            // room and still reports success from TryWrite below - check fullness up front so the
            // drop is at least observable instead of vanishing without a trace. One warning per
            // episode (a slow consumer used to get one per event): the flag clears once the buffer
            // has drained to half its capacity.
            if (channel.Reader.CanCount)
            {
                int buffered = channel.Reader.Count;
                if (buffered >= subscriber.Capacity)
                {
                    if (!subscriber.Dropping)
                    {
                        subscriber.Dropping = true;
                        _logger.LogWarning(
                            "Subscriber channel full (capacity {Capacity}), dropping oldest buffered events from {EventType} on; further drops are logged at debug level until it drains",
                            subscriber.Capacity, progressEvent.EventType);
                    }
                    else
                    {
                        _logger.LogDebug(
                            "Subscriber channel still full (capacity {Capacity}), dropping oldest buffered event for {EventType}",
                            subscriber.Capacity, progressEvent.EventType);
                    }
                }
                else if (buffered <= subscriber.Capacity / 2)
                {
                    subscriber.Dropping = false;
                }
            }

            // With DropOldest a bounded channel never refuses an event for being full, and TryWrite
            // never throws: it returns false only once the writer is completed (a subscription
            // disposed while this send held its copy of the list). A completed writer never reopens,
            // so the subscriber is removed here; the catch of ChannelClosedException that used to do
            // it was never reached, and the dead subscriber was reported as "full" on every event.
            if (!channel.Writer.TryWrite(progressEvent))
            {
                _logger.LogDebug("Subscriber channel closed, removing");
                lock (_subscribersLock)
                {
                    _subscribers.Remove(subscriber);
                }
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Subscribes a Func handler. Uses an internal bounded channel of <see cref="EventChannelOptions.ChannelCapacity"/>
    /// events that drops the oldest when full. Events are written instantly in SendAsync (non-blocking), and processed
    /// sequentially in a background loop; a handler that throws is logged and the loop goes on. With a
    /// <paramref name="correlationId"/> only the events of that correlation ID are delivered. Dispose the returned
    /// IDisposable to unsubscribe and complete.
    /// </summary>
    public IDisposable Subscribe(
        Func<IProgressEvent, CancellationToken, Task> handler,
        string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(handler);

        // 1. Create a bounded channel for this subscription. Capacity comes from
        //    EventChannelOptions.ChannelCapacity instead of a hardcoded value, so the option is
        //    actually connected to the channel it documents itself as controlling.
        var capacity = _options.ChannelCapacity;
        var subscriberChannel = Channel.CreateBounded<IProgressEvent>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                // Several writers by design: SendAsync runs on any thread (parallel branches share the channel).
                SingleWriter = false
            });

        // 2. Background consumer: drains the channel calling the handler.
        //    Tracked in _backgroundLoops so DisposeAsync can await it (otherwise
        //    late-stage events buffered just before disposal would be dropped).
        var consumerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (IProgressEvent evt in subscriberChannel.Reader.ReadAllAsync())
                {
                    try
                    {
                        await handler(evt, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error executing subscription handler for event {EventType}", evt.EventType);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in event subscription processing loop");
            }
        });

        // 3. Register BEFORE returning to avoid race condition with SendAsync.
        lock (_subscribersLock)
        {
            _subscribers.Add(new Subscriber(correlationId, subscriberChannel, capacity));
            _backgroundLoops.RemoveAll(t => t.IsCompleted);
            _backgroundLoops.Add(consumerTask);
        }

        // 4. Dispose: remove from list and TryComplete — loop drains buffer and exits cleanly.
        //    The consumer task deliberately stays in _backgroundLoops: completing the writer only
        //    *starts* the drain, and DisposeAsync is what awaits it. Removing the task here broke
        //    that guarantee - a subscriber that disposed its subscription and then the channel
        //    could observe the channel fully disposed while its last events were still buffered.
        return new HandlerSubscription(() =>
        {
            lock (_subscribersLock)
            {
                _subscribers.RemoveAll(s => s.Channel == subscriberChannel);
            }
            subscriberChannel.Writer.TryComplete();
        });
    }

    /// <summary>
    /// Creates a Channel-based subscription for use cases requiring buffering or async enumeration
    /// (e.g. SSE, WebSockets). Caller is responsible for consuming the Reader. The channel holds
    /// <paramref name="capacity"/> events (not <see cref="EventChannelOptions.ChannelCapacity"/>) and drops the oldest when
    /// full. Dispose to unsubscribe and complete the underlying channel.
    /// </summary>
    public IEventSubscription CreateSubscription(int capacity = 100, string? correlationId = null)
    {
        Channel<IProgressEvent> subscriberChannel = Channel.CreateBounded<IProgressEvent>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                // Several writers by design: SendAsync runs on any thread (parallel branches share the channel).
                SingleWriter = false
            });

        lock (_subscribersLock)
        {
            _subscribers.Add(new Subscriber(correlationId, subscriberChannel, capacity));
        }

        return new EventSubscription(subscriberChannel.Reader, () =>
        {
            lock (_subscribersLock)
            {
                _subscribers.RemoveAll(s => s.Channel == subscriberChannel);
            }
            subscriberChannel.Writer.TryComplete();
        });
    }

    /// <summary>Number of registered subscribers (tests).</summary>
    internal int SubscriberCount
    {
        get
        {
            lock (_subscribersLock)
            {
                return _subscribers.Count;
            }
        }
    }

    /// <summary>Number of tracked background consumer loops (tests).</summary>
    internal int BackgroundLoopCount
    {
        get
        {
            lock (_subscribersLock)
            {
                return _backgroundLoops.Count;
            }
        }
    }

    /// <summary>
    /// Completes the subscribers' writers without removing them: what a send sees when a subscription
    /// is disposed while it holds its copy of the list (tests).
    /// </summary>
    internal void CompleteWritersKeepingSubscribers()
    {
        lock (_subscribersLock)
        {
            foreach (Subscriber subscriber in _subscribers)
            {
                subscriber.Channel.Writer.TryComplete();
            }
        }
    }

    /// <summary>A registered subscriber: its filter, its channel and whether it is dropping events.</summary>
    private sealed class Subscriber(string? correlationId, Channel<IProgressEvent> channel, int capacity)
    {
        public string? CorrelationId { get; } = correlationId;
        public Channel<IProgressEvent> Channel { get; } = channel;
        public int Capacity { get; } = capacity;

        /// <summary>True from the first drop until the buffer drains to half its capacity.</summary>
        public bool Dropping { get; set; }
    }

    private void LogEvent(IProgressEvent evt)
    {
        if (_options.EventLogLevel != LogLevel.None)
        {
            evt.WriteLog(_logger, _options.EventLogLevel);
        }
    }

    /// <summary>
    /// Disposes the event channel: completes all buffered active subscription channels
    /// and AWAITS the background consumer loops to drain so late-stage events
    /// (step_completed, pipeline_completed) are delivered before the channel is torn down.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        List<Task> loopsToAwait;
        lock (_subscribersLock)
        {
            foreach (Subscriber subscriber in _subscribers)
            {
                subscriber.Channel.Writer.TryComplete();
            }
            _subscribers.Clear();
            loopsToAwait = [.. _backgroundLoops];
            _backgroundLoops.Clear();
        }

        if (loopsToAwait.Count > 0)
        {
            try
            {
                await Task.WhenAll(loopsToAwait).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error awaiting subscription consumer loops during dispose");
            }
        }
    }
}

/// <summary>
/// Minimal IDisposable returned by EventChannel.Subscribe(Func&lt;&gt;).
/// Calling Dispose removes the handler from the EventChannel.
/// </summary>
file sealed class HandlerSubscription(Action unsubscribe) : IDisposable
{
    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            unsubscribe();
        }
    }
}


