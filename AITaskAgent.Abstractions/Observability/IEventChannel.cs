using System.Threading.Channels;

namespace AITaskAgent.Observability;

/// <summary>
/// Channel for sending real-time progress events to observers: a singleton in DI, plus a dedicated one for a run
/// started with its own subscribers.
/// Supports concurrent pipeline executions via CorrelationId-based routing:
/// each subscription can filter to a specific pipeline execution.
/// </summary>
public interface IEventChannel
{
    /// <summary>
    /// Sends a progress event. Routes to subscribers matching the event's CorrelationId
    /// and to global subscribers (correlationId = null). An event with <see cref="IProgressEvent.SuppressFromUser"/>
    /// set is only logged, not delivered to subscribers.
    /// </summary>
    Task SendAsync<TEvent>(TEvent progressEvent, CancellationToken cancellationToken = default)
        where TEvent : IProgressEvent;

    /// <summary>
    /// Subscribes a handler backed by an internal buffered Channel.
    /// Events are written non-blocking in SendAsync; the handler runs in a background loop.
    /// </summary>
    /// <param name="handler">Async handler invoked per event.</param>
    /// <param name="correlationId">
    /// If set, only events whose CorrelationId matches are delivered.
    /// If null, all events are delivered (global subscription).
    /// </param>
    /// <returns>Disposable that unsubscribes when disposed; events already buffered are still handed to the handler in the
    /// background (disposing does not wait for them).</returns>
    IDisposable Subscribe(
        Func<IProgressEvent, CancellationToken, Task> handler,
        string? correlationId = null);

    /// <summary>
    /// Creates a Channel-based subscription exposing a ChannelReader directly.
    /// For SSE/WebSocket use cases needing async enumeration.
    /// Dispose to unsubscribe and complete the underlying channel.
    /// </summary>
    /// <param name="capacity">Bounded channel capacity; once a slow consumer fills it, the oldest buffered events are dropped.</param>
    /// <param name="correlationId">Optional filter. See Subscribe for semantics.</param>
    /// <returns>A subscription that unsubscribes and completes the channel on dispose.</returns>
    IEventSubscription CreateSubscription(int capacity = 100, string? correlationId = null);
}
