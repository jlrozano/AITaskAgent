using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace AITaskAgent.Observability.Events;

/// <summary>
/// Base record for all progress events.
/// Provides common properties for event identification, timing, correlation, and versioning.
/// Supports backward compatibility through schema versioning.
/// </summary>
public abstract record ProgressEventBase : IProgressEvent
{
    /// <inheritdoc />
    public string StepName { get; init; } = string.Empty;

    /// <inheritdoc />
    public abstract string EventType { get; }

    /// <inheritdoc />
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    /// <inheritdoc />
    public string? CorrelationId { get; init; }

    /// <inheritdoc />
    public bool SuppressFromUser { get; init; }

    /// <inheritdoc />
    public string SchemaVersion { get; init; } = "1.0";

    /// <summary>
    /// The span current when the event was created (null when there was none). Captured by the initializer, so a
    /// <c>with</c> copy keeps the span of the original. Not part of the event's wire format: ignored by Newtonsoft.Json
    /// and System.Text.Json.
    /// </summary>
    [Newtonsoft.Json.JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public ActivityContext? TraceContext { get; init; } = Activity.Current?.Context;

    /// <inheritdoc />
    /// <remarks>Override to log the fields specific to an event type.</remarks>
    public virtual void WriteLog(ILogger logger, LogLevel level) =>
        logger.Log(level, IProgressEvent.CommonLogFormat, EventType, StepName, CorrelationId);
}
