using Microsoft.Extensions.Logging;

namespace AITaskAgent.Observability;

/// <summary>
/// Configuration options for EventChannel.
/// </summary>
public sealed class EventChannelOptions
{
    /// <summary>
    /// Log level for automatic event logging.
    /// Set to None to disable automatic logging (events are still sent to subscribers).
    /// The class default is None, but the framework never relies on it: <c>new EventChannel()</c> logs at
    /// Information and the DI registration uses <c>ObservabilityOptions.EventLogLevel</c> (Debug).
    /// </summary>
    public LogLevel EventLogLevel { get; set; } = LogLevel.None;

    /// <summary>
    /// Capacity of the bounded channel of each handler subscribed with <c>Subscribe</c> (the oldest event is dropped when
    /// it is full); <c>CreateSubscription</c> takes its own. Must be at least 1. Default: 1000
    /// </summary>
    public int ChannelCapacity { get; set; } = 1000;
}


